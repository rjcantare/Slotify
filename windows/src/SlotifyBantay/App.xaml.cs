using System.Net.Http;
using System.Windows;
using SlotifyBantay.Core.Hosting;
using SlotifyBantay.Core.Logging;
using SlotifyBantay.Core.Mqtt;
using SlotifyBantay.Core.Security;
using SlotifyBantay.Core.Slotify;
using SlotifyBantay.Core.Storage;
using SlotifyBantay.Core.Telegram;

namespace SlotifyBantay;

/// <summary>
/// Tray-only app. Startup: single instance → bantay.db → BantayService → tray icon.
/// Command line (for testing): --rental-db "path\to\rental.db"
/// </summary>
public partial class App : Application
{
    private const string MutexName = @"Global\SlotifyBantay";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), // pick up DNS changes after an ISP switch
    });

    private Mutex? _singleInstance;
    private BantayService? _service;
    private TrayIcon? _tray;
    private FileLog? _log;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(initiallyOwned: false, MutexName);
        bool acquired;
        try { acquired = _singleInstance.WaitOne(TimeSpan.Zero, exitContext: false); }
        catch (AbandonedMutexException) { acquired = true; }

        if (!acquired)
        {
            MessageBox.Show("Tumatakbo na ang Slotify Bantay. Tingnan ang icon sa tabi ng orasan.",
                "Slotify Bantay", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // --data-dir: a separate bantay.db + logs (testing a copy without touching the real setup).
        var dataDir = ArgValue(e.Args, "--data-dir") ?? BantayPaths.DataFolder;
        var bantayDb = System.IO.Path.Combine(dataDir, "bantay.db");
        _log = new FileLog(System.IO.Path.Combine(dataDir, "logs"), TimeProvider.System);
        DispatcherUnhandledException += (_, args) =>
        {
            _log.Error("Unhandled UI exception", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            _log.Error("Unhandled exception", args.ExceptionObject as Exception);

        var rentalDb = ArgValue(e.Args, "--rental-db") ?? RentalDbReader.DefaultPath;
        var mqtt = ParseMqtt(ArgValue(e.Args, "--mqtt"));
        var version = typeof(App).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?";
        _log.Info($"Starting Slotify Bantay {version}. bantay.db={bantayDb} rental.db={rentalDb} mqtt={mqtt.Host}:{mqtt.Port}");

        try
        {
            _service = await BantayService.CreateAsync(new BantayOptions(
                BantayDbPath: bantayDb,
                RentalDbPath: rentalDb,
                Clock: TimeProvider.System,
                Log: _log,
                Protector: new DpapiSecretProtector(),
                ClientFactory: token => new TelegramClient(Http, token),
                ServerProbe: new ServerProcessProbe(),
                Timings: HostTimings.Production,
                Mqtt: mqtt));
        }
        catch (Exception ex)
        {
            _log.Error("Startup failed", ex);
            MessageBox.Show($"Hindi makapagsimula ang Slotify Bantay:\n{ex.Message}", "Slotify Bantay",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        _service.Start();
        _tray = new TrayIcon(_service, ExitApp);

        if (!_service.HasToken || (await _service.Chats.ListAsync()).Count == 0)
        {
            _tray.ShowSettings(); // first run: go straight to setup
        }
    }

    private async void ExitApp()
    {
        _tray?.Dispose();
        if (_service is not null) await _service.DisposeAsync();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        try { _singleInstance?.ReleaseMutex(); } catch (ApplicationException) { }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static MqttWatcherOptions ParseMqtt(string? value)
    {
        var defaults = MqttWatcherOptions.Default;
        if (string.IsNullOrWhiteSpace(value)) return defaults;
        var parts = value.Split(':', 2);
        return defaults with
        {
            Host = parts[0],
            Port = parts.Length == 2 && int.TryParse(parts[1], out var port) ? port : defaults.Port,
        };
    }

    private static string? ArgValue(string[] args, string name)
    {
        var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
