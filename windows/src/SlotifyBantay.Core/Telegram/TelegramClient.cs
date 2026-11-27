using System.Net.Http.Json;
using System.Text.Json;

namespace SlotifyBantay.Core.Telegram;

public sealed record BotInfo(long Id, string Username);

/// <param name="ChatId">Null for update kinds Bantay ignores (edited messages, etc.).</param>
/// <param name="ChatLabel">Group title or the person's first name; used only as a label in settings.</param>
/// <param name="MigrateToChatId">Service message: this group became a supergroup with this new id.</param>
public sealed record TelegramUpdate(
    long UpdateId, long? ChatId, string? ChatType, string? ChatLabel, string? Text, long? MigrateToChatId = null);

public interface ITelegramClient
{
    Task<BotInfo> GetMeAsync(CancellationToken ct = default);

    Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSec, CancellationToken ct = default);

    Task SendMessageAsync(long chatId, string text, CancellationToken ct = default);
}

/// <summary>Telegram answered with ok:false.</summary>
public sealed class TelegramApiException(int errorCode, string description, TimeSpan? retryAfter, long? migrateToChatId = null)
    : Exception($"Telegram error {errorCode}: {description}")
{
    /// <summary>The group was upgraded to a supergroup; send to this id instead (ResponseParameters.migrate_to_chat_id).</summary>
    public long? MigrateToChatId { get; } = migrateToChatId;

    public int ErrorCode { get; } = errorCode;
    public string Description { get; } = description;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>
    /// Retrying won't help this chat: bot blocked, chat gone, kicked from group, or the group
    /// was upgraded to a supergroup (new chat id; the owner re-pairs the group).
    /// </summary>
    public bool IsPermanentForChat => ErrorCode == 403 ||
        (ErrorCode == 400 &&
         (Description.Contains("chat not found", StringComparison.OrdinalIgnoreCase) ||
          Description.Contains("upgraded to a supergroup", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The token itself is wrong or revoked.</summary>
    public bool IsUnauthorized => ErrorCode == 401;
}

/// <summary>Couldn't get a Telegram answer at all (no internet, DNS, timeout, proxy page).</summary>
public sealed class TelegramNetworkException(string message) : Exception(message);

/// <summary>
/// Minimal Bot API client: getMe, getUpdates (long poll), sendMessage. Outbound HTTPS only,
/// so it works behind CGNAT. Messages go as plain text (no parse_mode) so station names
/// with _ or * can never break a send.
/// </summary>
public sealed class TelegramClient : ITelegramClient
{
    private const string BaseUrl = "https://api.telegram.org";
    private static readonly TimeSpan ShortCallTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;
    private readonly string _token;

    public TelegramClient(HttpClient http, string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        // Shared HttpClient: never mutate it (properties lock after the first request).
        // Each call has its own timeout below, always shorter than HttpClient's 100 s default.
        _http = http;
        _token = token.Trim();
    }

    public async Task<BotInfo> GetMeAsync(CancellationToken ct = default)
    {
        var result = await CallAsync("getMe", null, ShortCallTimeout, ct);
        return new BotInfo(result.GetProperty("id").GetInt64(), result.GetProperty("username").GetString() ?? "");
    }

    public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSec, CancellationToken ct = default)
    {
        var body = new { offset, timeout = timeoutSec, allowed_updates = new[] { "message" } };
        var result = await CallAsync("getUpdates", body, TimeSpan.FromSeconds(timeoutSec + 15), ct);

        var list = new List<TelegramUpdate>();
        foreach (var u in result.EnumerateArray())
        {
            var id = u.GetProperty("update_id").GetInt64();
            if (!u.TryGetProperty("message", out var msg))
            {
                list.Add(new TelegramUpdate(id, null, null, null, null));
                continue;
            }

            var chat = msg.GetProperty("chat");
            list.Add(new TelegramUpdate(
                id,
                chat.GetProperty("id").GetInt64(),
                Str(chat, "type"),
                Str(chat, "title") ?? Str(chat, "first_name") ?? Str(chat, "username"),
                Str(msg, "text"),
                msg.TryGetProperty("migrate_to_chat_id", out var mig) && mig.ValueKind == JsonValueKind.Number ? mig.GetInt64() : null));
        }

        return list;
    }

    public async Task SendMessageAsync(long chatId, string text, CancellationToken ct = default)
    {
        await CallAsync("sendMessage", new { chat_id = chatId, text }, ShortCallTimeout, ct);
    }

    private async Task<JsonElement> CallAsync(string method, object? body, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var url = $"{BaseUrl}/bot{_token}/{method}";

        HttpResponseMessage response;
        try
        {
            response = body is null
                ? await _http.GetAsync(url, cts.Token)
                : await _http.PostAsJsonAsync(url, body, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TelegramNetworkException($"Telegram {method}: timeout after {timeout.TotalSeconds:0}s");
        }
        catch (HttpRequestException ex)
        {
            throw new TelegramNetworkException($"Telegram {method}: {Redact(ex.Message)}");
        }

        using (response)
        {
            JsonDocument doc;
            try
            {
                var raw = await response.Content.ReadAsStringAsync(cts.Token);
                doc = JsonDocument.Parse(raw);
            }
            catch (JsonException)
            {
                // A captive portal, proxy or Telegram outage page instead of the Bot API.
                throw new TelegramNetworkException($"Telegram {method}: HTTP {(int)response.StatusCode} (not a Bot API reply)");
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                {
                    return root.GetProperty("result").Clone();
                }

                var code = root.TryGetProperty("error_code", out var ec) ? ec.GetInt32() : (int)response.StatusCode;
                var description = Str(root, "description") ?? "unknown error";
                TimeSpan? retryAfter = root.TryGetProperty("parameters", out var p) && p.TryGetProperty("retry_after", out var ra)
                    ? TimeSpan.FromSeconds(ra.GetInt32())
                    : null;
                long? migrateTo = root.TryGetProperty("parameters", out var p2) && p2.TryGetProperty("migrate_to_chat_id", out var m)
                    && m.ValueKind == JsonValueKind.Number ? m.GetInt64() : null;
                throw new TelegramApiException(code, Redact(description), retryAfter, migrateTo);
            }
        }
    }

    /// <summary>Never let the token reach a log line or exception text.</summary>
    private string Redact(string text) => text.Replace(_token, "***", StringComparison.Ordinal);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
