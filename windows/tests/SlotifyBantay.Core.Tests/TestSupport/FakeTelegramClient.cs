using SlotifyBantay.Core.Telegram;

namespace SlotifyBantay.Core.Tests.TestSupport;

/// <summary>In-memory Telegram. Tests push incoming messages and inspect what was sent.</summary>
public sealed class FakeTelegramClient : ITelegramClient
{
    private readonly object _gate = new();
    private readonly List<TelegramUpdate> _incoming = [];
    private long _nextUpdateId = 1000;

    public List<(long ChatId, string Text)> Sent { get; } = [];

    /// <summary>Return an exception to make a send fail; null to succeed.</summary>
    public Func<long, string, Exception?> SendBehavior { get; set; } = (_, _) => null;

    public List<long> OffsetsRequested { get; } = [];

    public BotInfo Me { get; set; } = new(1, "TestShopBot");

    public void PushMessage(long chatId, string text, string chatType = "private", string? label = "Rain")
    {
        lock (_gate) _incoming.Add(new TelegramUpdate(++_nextUpdateId, chatId, chatType, label, text));
    }

    public Task<BotInfo> GetMeAsync(CancellationToken ct = default) => Task.FromResult(Me);

    public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(long offset, int timeoutSec, CancellationToken ct = default)
    {
        lock (_gate) OffsetsRequested.Add(offset);
        // A short "long poll" so host tests don't spin.
        for (var i = 0; i < 10; i++)
        {
            lock (_gate)
            {
                var due = _incoming.Where(u => u.UpdateId >= offset).ToList();
                if (due.Count > 0) return due;
            }

            await Task.Delay(10, ct);
        }

        return [];
    }

    public Task SendMessageAsync(long chatId, string text, CancellationToken ct = default)
    {
        var error = SendBehavior(chatId, text);
        if (error is not null) throw error;
        lock (_gate) Sent.Add((chatId, text));
        return Task.CompletedTask;
    }

    public List<(long ChatId, string Text)> SentSnapshot()
    {
        lock (_gate) return [.. Sent];
    }
}

public sealed class ListLog : SlotifyBantay.Core.Logging.IBantayLog
{
    public List<string> Lines { get; } = [];

    public void Info(string message) { lock (Lines) Lines.Add("INFO " + message); }

    public void Warn(string message) { lock (Lines) Lines.Add("WARN " + message); }

    public void Error(string message, Exception? ex = null) { lock (Lines) Lines.Add("ERROR " + message + " " + ex?.Message); }
}
