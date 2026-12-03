using RentalServer.Core.EventLog;
using System.Collections.ObjectModel;
using System.Globalization;

using System.Windows;

namespace RentalServer;

/// <summary>
/// S33: daily coin-insertion history for the operator. Sister to
/// TransactionsWindow, but stripped down to plain-language columns —
/// no JSON payload, no hash chain, no internal event_type enum. The
/// operator sees: when, where, how much, how long added, was it a coin
/// or admin Add Time.
///
/// Default view is today (local time). Older days reachable via the
/// date picker. The DB stores ISO 8601 UTC strings, so the date filter
/// converts the chosen local date to a [00:00 local, 24:00 local) UTC
/// half-open window before querying.
/// </summary>
public partial class CoinHistoryWindow : Window
{
    private readonly EventLogRepository _repository;
    private readonly ObservableCollection<CoinHistoryRow> _rows = new();

    public CoinHistoryWindow(EventLogRepository repository)
    {
        _repository = repository;
        InitializeComponent();

        HistoryGrid.ItemsSource = _rows;
        DatePicker.SelectedDate = DateTime.Today;

        // Load synchronously on first open. SelectedDateChanged is what fires
        // ReloadAsync — set it AFTER InitializeComponent so the assignment
        // above triggers the load.
    }

    private async void OnDateChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DatePicker.SelectedDate is null)
        {
            return;
        }

        try
        {
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            // Async void in a WPF event handler escapes to the dispatcher
            // unhandled-exception pipeline if it throws. Swallow + surface
            // in the totals strip so the window stays open.
            TotalsText.Text = $"Error loading history: {ex.Message}";
        }
    }

    private async void OnTodayClicked(object sender, RoutedEventArgs e)
    {
        DatePicker.SelectedDate = DateTime.Today;
        await ReloadAsync();
    }

    private async void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        var date = DatePicker.SelectedDate ?? DateTime.Today;

        // The rules (local calendar day, starter-claim split, peso amounts,
        // Remove Time as negative) live in Core's DailyCoinReportBuilder so
        // the web panel shows the same numbers as this window.
        DailyCoinReport report;
        try
        {
            report = await DailyCoinReportBuilder.LoadAsync(
                _repository,
                DateOnly.FromDateTime(date),
                TimeZoneInfo.Local);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"Failed to load coin history: {ex.Message}",
                "Coin History",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        _rows.Clear();
        foreach (var entry in report.Entries)
        {
            _rows.Add(MapToRow(entry));
        }

        var count = report.Entries.Count;
        TotalsText.Text =
            count == 0
                ? $"No coin or admin activity on {date:MMM d, yyyy}."
                : report.TotalRemovedSeconds == 0
                    ? $"{count} event(s) on {date:MMM d, yyyy}.  " +
                      $"Total ₱{report.TotalPesos}.  Total time added: {FormatDuration(report.TotalAddedSeconds)}."
                    : $"{count} event(s) on {date:MMM d, yyyy}.  " +
                      $"Total ₱{report.TotalPesos}.  " +
                      $"Added: {FormatDuration(report.TotalAddedSeconds)}, " +
                      $"removed: {FormatDuration(report.TotalRemovedSeconds)}, " +
                      $"net: {FormatDuration(report.NetSeconds)}.";
    }

    private static CoinHistoryRow MapToRow(CoinEntry e)
    {
        var addedText = e.BelowMinimum
            ? "Below minimum"
            : e.Seconds is > 0
                ? (e.Kind == CoinEntryKind.AdminRemove
                    ? $"-{FormatDuration(e.Seconds.Value)}"
                    : FormatDuration(e.Seconds.Value))
                : "—";

        var sourceLabel = e.Kind switch
        {
            CoinEntryKind.StarterCoin => "Starter coin",
            CoinEntryKind.AddTimeCoin => "Add-time coin",
            CoinEntryKind.Coin => "Coin drop",
            CoinEntryKind.AdminAdd => "Add Time (admin)",
            CoinEntryKind.AdminRemove => "Remove Time (admin)",
            _ => e.Kind.ToString()
        };

        return new CoinHistoryRow(
            TimeOfDay: e.AtLocal.ToString("HH:mm", CultureInfo.InvariantCulture),
            Station: e.StationId,
            AmountText: e.Pesos is > 0 ? $"₱{e.Pesos}" : "—",
            AddedText: addedText,
            AddedForeground: e.BelowMinimum ? "#C62828" : "#222222",
            SourceLabel: sourceLabel);
    }

    private static string FormatDuration(int totalSeconds)
    {
        if (totalSeconds <= 0)
        {
            return "0s";
        }

        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;

        if (hours > 0)
        {
            return $"{hours}h {minutes}m {seconds}s";
        }

        return minutes > 0 ? $"{minutes}m {seconds}s" : $"{seconds}s";
    }
}

/// <summary>
/// View-model row for the HistoryGrid. Pre-formatted display strings so the
/// XAML binds to plain text without converters or templates.
/// </summary>
public sealed record CoinHistoryRow(
    string TimeOfDay,
    string Station,
    string AmountText,
    string AddedText,
    string AddedForeground,
    string SourceLabel);
