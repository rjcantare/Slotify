using SlotifyBantay.Core.Logging;
using SlotifyBantay.Core.Outbox;
using SlotifyBantay.Core.Pairing;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Telegram;

namespace SlotifyBantay.Core.Commands;

public interface IStatusProvider
{
    Task<string> BuildStatusAsync(CancellationToken ct = default);
}

public sealed class DelegateStatusProvider(Func<CancellationToken, Task<string>> build) : IStatusProvider
{
    public Task<string> BuildStatusAsync(CancellationToken ct = default) => build(ct);
}

/// <summary>
/// Handles incoming Telegram messages: /pair for unpaired chats, read-only commands for
/// paired ones. Replies go through the outbox like everything else. All commands are
/// read-only (spec §4.3): nothing here can change Slotify.
/// </summary>
public sealed class UpdateProcessor(
    ChatRepository chats,
    PairingService pairing,
    IStatusProvider status,
    MessageOutbox outbox,
    StateRepository state,
    IBantayLog log)
{
    public const string HelpText =
        "🤖 Slotify Bantay — mga command\n" +
        "/status — sino ang gumagamit, coin box, server app, at kita ngayong araw\n" +
        "/help — itong listahan\n\n" +
        "Read-only lang ang Bantay: nakikita nito ang shop pero hindi nito kayang magdagdag ng oras o mag-restart ng PC.";

    /// <summary>In groups Telegram only delivers commands addressed to the bot (privacy mode), so show that form.</summary>
    public static string Help(string? botUsername) => botUsername is null
        ? HelpText
        : HelpText + $"\n\nSa group, idagdag ang pangalan ng bot: /status@{botUsername}";

    public const string UnknownCommandReply = "Hindi ko kilala ang command na 'yan. I-type ang /help.";
    public const string StatusErrorReply = "⚠️ Nagka-error sa pagkuha ng status. Subukan ulit mamaya.";

    public async Task ProcessAsync(IReadOnlyList<TelegramUpdate> updates, string? botUsername, CancellationToken ct = default)
    {
        foreach (var update in updates.OrderBy(u => u.UpdateId))
        {
            if (update is { ChatId: { } oldId, MigrateToChatId: { } newId } && await chats.MigrateAsync(oldId, newId, ct))
            {
                log.Info($"Paired group {oldId} became supergroup {newId}; pairing moved.");
            }

            if (update.ChatId is { } chatId && update.Text is { } text)
            {
                await HandleAsync(chatId, update, text, botUsername, ct);
            }

            // Confirm per update: a crash mid-batch re-runs at most one command.
            await state.SetTelegramOffsetAsync(update.UpdateId + 1, ct);
        }
    }

    private async Task HandleAsync(long chatId, TelegramUpdate update, string text, string? botUsername, CancellationToken ct)
    {
        if (!TryParseCommand(text, botUsername, out var command, out var args))
        {
            return; // plain chat text (e.g. in a group) is not for us
        }

        var paired = await chats.IsPairedAsync(chatId, ct);

        if (command == "pair")
        {
            var result = await pairing.TryPairAsync(chatId, update.ChatType, update.ChatLabel, args, ct);
            log.Info($"Pair attempt from chat {chatId}: {result.Outcome}");
            await ReplyAsync(chatId, result.Reply, ct);
            return;
        }

        if (!paired)
        {
            if (command == "start" && pairing.Current is not null)
            {
                await ReplyAsync(chatId, PairingService.HowToPairReply, ct);
                return;
            }

            log.Info($"Ignored /{command} from unpaired chat {chatId}.");
            return;
        }

        switch (command)
        {
            case "status":
                await ReplyAsync(chatId, await SafeStatusAsync(ct), ct);
                break;
            case "help":
            case "start":
                await ReplyAsync(chatId, Help(botUsername), ct);
                break;
            default:
                await ReplyAsync(chatId, UnknownCommandReply, ct);
                break;
        }
    }

    private async Task<string> SafeStatusAsync(CancellationToken ct)
    {
        try
        {
            return await status.BuildStatusAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Error("Building /status failed", ex);
            return StatusErrorReply;
        }
    }

    private Task ReplyAsync(long chatId, string? text, CancellationToken ct) =>
        text is null ? Task.CompletedTask : outbox.EnqueueAsync(OutboxKind.Reply, text, [chatId], ct: ct);

    /// <summary>"/Status@MyBot arg" → ("status", "arg"). Commands addressed to another bot are not ours.</summary>
    internal static bool TryParseCommand(string text, string? botUsername, out string command, out string args)
    {
        command = args = "";
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('/') || trimmed.Length < 2) return false;

        var space = trimmed.IndexOfAny([' ', '\n', '\t']);
        var head = space < 0 ? trimmed[1..] : trimmed[1..space];
        args = space < 0 ? "" : trimmed[(space + 1)..].Trim();

        var at = head.IndexOf('@');
        if (at >= 0)
        {
            var target = head[(at + 1)..];
            if (botUsername is not null && !target.Equals(botUsername, StringComparison.OrdinalIgnoreCase)) return false;
            head = head[..at];
        }

        command = head.ToLowerInvariant();
        return command.Length > 0;
    }
}
