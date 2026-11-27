using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using SlotifyBantay.Core.Hosting;
using SlotifyBantay.Core.Pairing;

namespace SlotifyBantay;

public partial class SettingsWindow : Window
{
    private readonly BantayService _service;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _tick;

    public SettingsWindow(BantayService service)
    {
        InitializeComponent();
        _service = service;
        _service.Pairing.Paired += OnPaired;
        _timer.Tick += async (_, _) => await OnTickAsync();
        Loaded += async (_, _) =>
        {
            ShowTokenState();
            await RefreshChatsAsync();
            await RefreshStatusAsync();
            UpdatePairingCountdown();
            _timer.Start();
        };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _service.Pairing.Paired -= OnPaired;
        };
    }

    private void ShowTokenState()
    {
        TokenStatus.Text = _service.HasToken
            ? (_service.BotUsername is { } name ? $"Bot: @{name} ✓" : "May naka-save na token ✓")
            : "Wala pang token.";
        ClearTokenButton.IsEnabled = _service.HasToken;
        PairButton.IsEnabled = _service.HasToken;
    }

    private async void SaveToken_Click(object sender, RoutedEventArgs e)
    {
        SaveTokenButton.IsEnabled = false;
        TokenStatus.Text = "Sinusubukan ang token…";
        try
        {
            var result = await _service.SaveTokenAsync(TokenBox.Password);
            TokenStatus.Text = result.Message;
            if (result.Ok)
            {
                TokenBox.Clear();
                ClearTokenButton.IsEnabled = PairButton.IsEnabled = true;
            }
        }
        finally
        {
            SaveTokenButton.IsEnabled = true;
        }
    }

    private async void ClearToken_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Alisin ang bot token? Hindi na makakapagpadala ang Bantay hangga't walang bagong token.",
                "Slotify Bantay", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        await _service.ClearTokenAsync();
        ShowTokenState();
    }

    private void Pair_Click(object sender, RoutedEventArgs e)
    {
        _service.StartPairing();
        UpdatePairingCountdown();
    }

    private void UpdatePairingCountdown()
    {
        if (_service.CurrentPairingCode is not { } code)
        {
            PairCode.Text = "";
            PairHint.Text = "";
            return;
        }

        var left = code.ExpiresAt - DateTimeOffset.UtcNow;
        var bot = _service.BotUsername is { } name ? $"@{name}" : "bot";
        PairCode.Text = code.Code;
        PairHint.Text = string.Create(CultureInfo.InvariantCulture,
            $"I-send sa {bot}:  /pair {code.Code}    (mag-e-expire sa {(int)left.TotalMinutes}:{left.Seconds:00})\n" +
            $"Sa Telegram group:  /pair@{_service.BotUsername ?? "PangalanNgBot"} {code.Code}");
    }

    private void OnPaired(object? sender, PairedChat chat) => Dispatcher.InvokeAsync(async () =>
    {
        PairCode.Text = "";
        PairHint.Text = $"✓ Na-pair: {chat.Label ?? chat.ChatId.ToString(CultureInfo.InvariantCulture)}";
        await RefreshChatsAsync();
    });

    private async void RemoveChat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: long chatId }) return;
        if (MessageBox.Show(this, "Alisin ang chat na ito? Hindi na ito makakatanggap ng alerts.",
                "Slotify Bantay", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        await _service.Chats.RemoveAsync(chatId);
        await RefreshChatsAsync();
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        TestResult.Text = await _service.SendTestMessageAsync();
    }

    private async Task RefreshChatsAsync()
    {
        var chats = await _service.Chats.ListAsync();
        ChatList.ItemsSource = chats.Select(c => new
        {
            c.ChatId,
            Display = $"{c.Label ?? "(walang pangalan)"} — {RoleText(c.Role)} — paired {c.PairedAt.ToLocalTime():MMM d, h:mm tt}",
        }).ToList();
        NoChats.Visibility = chats.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string RoleText(string role) => role switch
    {
        "owner" => "owner",
        "co-owner" => "co-owner",
        "group" => "group",
        _ => role,
    };

    private async Task OnTickAsync()
    {
        UpdatePairingCountdown();
        if (++_tick % 3 == 0) await RefreshStatusAsync();
    }

    private async Task RefreshStatusAsync()
    {
        TelegramStatus.Text = TrayIcon.HealthText(_service.Health, _service.HasToken);
        if (_service.HasToken && _service.BotUsername is { } name && !TokenStatus.Text.StartsWith("Bot:", StringComparison.Ordinal)
            && !TokenStatus.Text.StartsWith("Mali", StringComparison.Ordinal))
        {
            TokenStatus.Text = $"Bot: @{name} ✓";
        }

        QueueStatus.Text = (await _service.PendingCountAsync()).ToString(CultureInfo.InvariantCulture);
        var schema = await _service.CheckSlotifyAsync();
        DbStatus.Text = schema.OwnerMessage ?? "✓ Compatible";
        ServerStatus.Text = _service.IsServerRunning() ? "✓ tumatakbo" : "✗ hindi tumatakbo";
        MqttStatus.Text = !_service.MqttEnabled ? "naka-off"
            : _service.MqttConnected ? "✓ konektado (live ang alerts)"
            : "✗ hindi konektado (walang live alerts hangga't hindi bumabalik)";
    }
}
