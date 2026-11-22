using System.Globalization;

namespace SlotifyBantay.Core.Logging;

public interface IBantayLog
{
    void Info(string message);

    void Warn(string message);

    void Error(string message, Exception? ex = null);
}

/// <summary>
/// One file per day in %ProgramData%\Slotify\Bantay\logs, kept 14 days. Callers must never
/// pass the bot token or message bodies; Telegram exceptions are already redacted.
/// </summary>
public sealed class FileLog : IBantayLog
{
    private readonly string _folder;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public FileLog(string folder, TimeProvider clock)
    {
        _folder = folder;
        _clock = clock;
        Directory.CreateDirectory(folder);
        Prune();
    }

    public void Info(string message) => Write("INFO ", message);

    public void Warn(string message) => Write("WARN ", message);

    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string message)
    {
        var now = TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone);
        var line = $"{now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} {level} {message}{Environment.NewLine}";
        var file = Path.Combine(_folder, $"bantay-{now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
        lock (_gate)
        {
            try { File.AppendAllText(file, line); } catch (IOException) { /* logging must never crash Bantay */ }
        }
    }

    private void Prune()
    {
        try
        {
            var cutoff = _clock.GetUtcNow().UtcDateTime.AddDays(-14);
            foreach (var f in Directory.EnumerateFiles(_folder, "bantay-*.log"))
            {
                if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
