using System.Windows;
using SlotifyBantay.Core.Hosting;
using SlotifyBantay.Core.Outbox;
using WinForms = System.Windows.Forms;

namespace SlotifyBantay;

/// <summary>Notification-area icon: Settings, test message, Exit, and a one-line status tooltip.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly BantayService _service;
    private readonly WinForms.NotifyIcon _icon;
    private readonly System.Windows.Threading.DispatcherTimer _refresh;
    private SettingsWindow? _settings;

    public TrayIcon(BantayService service, Action exit)
    {
        _service = service;

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Settings", null, (_, _) => ShowSettings());
        menu.Items.Add("Mag-send ng test message", null, async (_, _) =>
            _icon!.ShowBalloonTip(4000, "Slotify Bantay", await _service.SendTestMessageAsync(), WinForms.ToolTipIcon.Info));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());

        using var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/Slotify.ico")).Stream;
        _icon = new WinForms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(iconStream),
            Text = "Slotify Bantay",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowSettings();

        _refresh = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _refresh.Tick += async (_, _) => await RefreshTooltipAsync();
        _refresh.Start();
        _ = RefreshTooltipAsync();
    }

    public void ShowSettings()
    {
        if (_settings is { IsLoaded: true })
        {
            _settings.Activate();
            return;
        }

        _settings = new SettingsWindow(_service);
        _settings.Closed += (_, _) => _settings = null;
        _settings.Show();
        _settings.Activate();
    }

    private async Task RefreshTooltipAsync()
    {
        var pending = await _service.PendingCountAsync();
        var text = "Bantay: " + HealthText(_service.Health, _service.HasToken);
        if (pending > 0) text += $" · {pending} naka-queue";
        if (_service.MqttEnabled && !_service.MqttConnected) text += " · MQTT ✗";
        _icon.Text = text.Length > 127 ? text[..127] : text; // NotifyIcon limit
    }

    public static string HealthText(TelegramHealth health, bool hasToken) => (health, hasToken) switch
    {
        (_, false) => "Walang bot token pa",
        (TelegramHealth.Online, _) => "✓ Connected sa Telegram",
        (TelegramHealth.NoInternet, _) => "⚠ Walang internet / hindi maabot ang Telegram",
        (TelegramHealth.BadToken, _) => "✗ Mali ang bot token",
        _ => "Kumokonekta…",
    };

    public void Dispose()
    {
        _refresh.Stop();
        _icon.Visible = false;
        _icon.Dispose();
    }
}
