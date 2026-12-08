using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RentalServer.Core.Abuse;
using RentalServer.Core.Acceptors;
using RentalServer.Core.Admin;
using RentalServer.Core.Backups;
using RentalServer.Core.Claims;
using RentalServer.Core.Credits;
using RentalServer.Core.EventLog;
using RentalServer.Core.Mqtt;
using RentalServer.Core.PcPolicy;
using RentalServer.Core.Persistence;
using RentalServer.Core.Rates;
using RentalServer.Core.Sessions;
using RentalServer.Core.Stations;
using RentalServer.Core.TabletAdmin;
using RentalServer.Core.TabletApps;
using RentalServer.Core.Time;
using RentalShared.Mqtt;
using RentalServer.Engine.Web;
using static RentalServer.Engine.ServerEnvironment;

namespace RentalServer.Engine;

/// <summary>
/// The Slotify server engine without any UI: repositories, services, MQTT
/// wiring, the 1 s session tick, auto idle shutdown, scheduled backups, LAN
/// discovery, the OTA file server and the online update poller.
///
/// It never shows UI. It reports through events, which are raised on
/// background threads; a UI must marshal them to its own thread. Today the
/// WPF MainWindow owns one instance (closing the window still stops the
/// server, exactly as before); the web UI will use the same host.
/// </summary>
public sealed class ServerHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly PeriodicTimer _tickTimer = new(TimeSpan.FromSeconds(1));
    private readonly PeriodicTimer _backupTimer = new(TimeSpan.FromHours(1));
    private readonly ServerBackupService _backupService = new();
    private readonly SemaphoreSlim _backupGate = new(1, 1);
    private readonly PcIdleShutdownTracker _pcIdleShutdownTracker;

    // requestId -> operator-facing label ("Restart Client" etc.) for recent
    // admin commands, so an inbound ack can name what it is confirming.
    private readonly ConcurrentDictionary<string, string> _pendingCommandLabels = new();

    private Task? _tickLoop;
    private Task? _backupLoop;
    private UdpDiscoveryBroadcaster? _udpBroadcaster;
    private MdnsDiscoveryAdvertiser? _mdnsAdvertiser;
    private HttpFileServer? _httpServer;
    private OnlineUpdatePoller? _onlineUpdatePoller;

    private volatile IReadOnlyList<StationRecord> _stationsSnapshot = Array.Empty<StationRecord>();
    private volatile IReadOnlyList<AcceptorRecord> _acceptorsSnapshot = Array.Empty<AcceptorRecord>();
    private readonly WebPanel _webPanel;
    private volatile ClaimRecord? _activeClaim;
    private volatile PcPolicyConfig _pcPolicyConfig = PcPolicyConfig.Default;
    private int _isBackingUp;

    public ServerHost()
    {
        DatabasePath = RentalDatabase.GetDefaultDatabasePath();
        BackupOptions = CreateBackupOptions(DatabasePath, reason: "scheduled");
        Stations = new StationRepository(DatabasePath);
        Acceptors = new AcceptorRepository(DatabasePath);
        ClaimRepository = new ClaimRepository(DatabasePath);
        RateRepository = new RateRepository(DatabasePath);
        TabletAppRepository = new TabletAppRepository(DatabasePath);
        TabletAdminRepository = new TabletAdminRepository(DatabasePath);
        PcPolicyRepository = new PcPolicyRepository(DatabasePath);
        AbusePreventionRepository = new AbusePreventionRepository(DatabasePath);
        SessionRepository = new SessionRepository(DatabasePath);
        EventLog = new EventLogRepository(DatabasePath);
        PendingCredits = new PendingCreditsRepository(DatabasePath);

        StationRegistry = new StationRegistry(Stations);
        AcceptorRegistry = new AcceptorRegistry(Acceptors);
        TabletAppInventory = new TabletAppInventoryRegistry();

        MqttConfig = LoadServerMqttConfig();
        Mqtt = new RentalServerMqttService(MqttConfig);
        Sessions = new SessionService(
            SessionRepository,
            Mqtt,
            Mqtt,
            new SystemMonotonicClock(),
            EventLog,
            // S26: SessionService inserts a pending_credits row on each credit
            // publish; the credit/ack handler deletes it on receipt; the 1 Hz
            // tick republishes anything outstanding past the 5 s ACK window.
            PendingCredits);
        AdminTime = new AdminTimeService(Stations, Sessions, EventLog);
        AdminCommands = new AdminCommandService(Stations, Mqtt, EventLog);
        Rates = new RateService(RateRepository, Mqtt, EventLog);
        TabletAppConfig = new TabletAppConfigService(TabletAppRepository, Mqtt, EventLog);
        TabletAdminConfig = new TabletAdminConfigService(TabletAdminRepository, Mqtt, EventLog);
        PcPolicyConfigService = new PcPolicyConfigService(PcPolicyRepository, Mqtt, EventLog);
        _pcIdleShutdownTracker = new PcIdleShutdownTracker(new SystemMonotonicClock());

        AbusePrevention = new AbusePreventionService();

        Claims = new ClaimService(
            ClaimRepository,
            Acceptors,
            Mqtt,
            Mqtt,
            resolveRateModeAsync: (stationId, _) =>
                Task.FromResult(Sessions.GetLiveRemainingSeconds(stationId) is > 0
                    ? ClaimRateMode.AddTime
                    : ClaimRateMode.InsertCoin),
            applyResolvedCreditAsync: async (claim, seconds, ct) =>
            {
                var station = await Stations.GetAsync(claim.StationId, ct);
                if (station is null)
                {
                    throw new InvalidOperationException($"Station '{claim.StationId}' is not registered.");
                }

                await Sessions.StartSessionAsync(claim.StationId, station.DeviceType, ct);
                await Sessions.ApplyDeferredCreditAsync(
                    claim.StationId,
                    seconds,
                    cancellationToken: ct);
            },
            eventLogger: EventLog,
            abusePrevention: AbusePrevention,
            // Closing time: deny Insert Coin / Add Time when even the smallest
            // purchase would end after closing (ClosingTimeEnforcer).
            admitAsync: (stationId, mode, ct) => ClosingTime.AdmitAsync(stationId, mode, ct));

        Pulses = new PulseService(
            Acceptors,
            ClaimRepository,
            Stations,
            RateRepository,
            Sessions,
            Claims,
            Mqtt,
            EventLog);

        // ...and close the coin slot after a coin once one more peso would pass closing.
        ClosingTime = new ClosingTimeEnforcer(this);
        Pulses.PulseProcessed += (_, outcome) => _ = Task.Run(async () =>
        {
            try { await ClosingTime.OnPulseAsync(outcome, _shutdown.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Debug.WriteLine($"[closing] after-coin check failed: {ex.Message}"); }
        });

        // Inbound routing: each delegate is invoked at most once per message.
        Mqtt.OnStationStatus = HandleStationStatusAsync;
        Mqtt.OnAcceptorStatus = (topic, payload, ct) =>
            AcceptorRegistry.HandleStatusMessageAsync(topic, payload, ct);
        Mqtt.OnClaimRequest = (topic, payload, ct) =>
            Claims.HandleClaimRequestAsync(topic, payload, ct);
        Mqtt.OnClaimEnd = (topic, payload, ct) =>
            Claims.HandleClaimEndAsync(topic, payload, ct);
        Mqtt.OnSessionClear = HandleSessionClearAsync;
        Mqtt.OnPulse = (topic, payload, ct) =>
            Pulses.HandlePulseAsync(topic, payload, ct);
        Mqtt.OnCreditAck = HandleCreditAckAsync;
        Mqtt.OnCommandAck = HandleCommandAckAsync;
        Mqtt.OnStationAppInventory = (topic, payload, ct) =>
            TabletAppInventory.HandleInventoryMessageAsync(topic, payload, ct);

        // The host keeps its own copy of the station list and the open coin
        // claim, so auto idle shutdown no longer depends on the UI grid.
        StationRegistry.StationsChanged += (_, stations) => _stationsSnapshot = stations;
        AcceptorRegistry.AcceptorsChanged += (_, acceptors) => _acceptorsSnapshot = acceptors;
        PhoneAccess = new PhoneAccessService(DatabasePath);
        PhoneAccess.Load();
        _webPanel = new WebPanel(this);
        PhoneAccess.EnabledChanged += (_, _) => _ = _webPanel.RestartAsync();
        Claims.ClaimGranted += (_, claim) => _activeClaim = claim;
        Claims.ClaimResolved += (_, claim) =>
        {
            if (string.Equals(_activeClaim?.ClaimId, claim.ClaimId, StringComparison.Ordinal))
            {
                _activeClaim = null;
            }
        };
    }

    // ---------- Building blocks (read by the UI) ----------

    public string DatabasePath { get; }
    public PhoneAccessService PhoneAccess { get; }
    public ServerBackupOptions BackupOptions { get; }
    public ServerMqttConfig MqttConfig { get; }

    public StationRepository Stations { get; }
    public AcceptorRepository Acceptors { get; }
    public ClaimRepository ClaimRepository { get; }
    public RateRepository RateRepository { get; }
    public TabletAppRepository TabletAppRepository { get; }
    public TabletAdminRepository TabletAdminRepository { get; }
    public PcPolicyRepository PcPolicyRepository { get; }
    public AbusePreventionRepository AbusePreventionRepository { get; }
    public SessionRepository SessionRepository { get; }
    public EventLogRepository EventLog { get; }
    public PendingCreditsRepository PendingCredits { get; }

    public StationRegistry StationRegistry { get; }
    public AcceptorRegistry AcceptorRegistry { get; }
    public TabletAppInventoryRegistry TabletAppInventory { get; }

    public RentalServerMqttService Mqtt { get; }
    public SessionService Sessions { get; }
    public AbusePreventionService AbusePrevention { get; }
    public ClosingTimeEnforcer ClosingTime { get; }
    public ClaimService Claims { get; }
    public PulseService Pulses { get; }
    public AdminTimeService AdminTime { get; }
    public AdminCommandService AdminCommands { get; }
    public RateService Rates { get; }
    public TabletAppConfigService TabletAppConfig { get; }
    public TabletAdminConfigService TabletAdminConfig { get; }
    public PcPolicyConfigService PcPolicyConfigService { get; }

    public CancellationToken ShutdownToken => _shutdown.Token;
    public bool IsShuttingDown => _shutdown.IsCancellationRequested;

    /// <summary>The latest station list (same source as StationsChanged).</summary>
    public IReadOnlyList<StationRecord> CurrentStations => _stationsSnapshot;

    /// <summary>The station whose coin claim window is open, if any.</summary>
    public string? ActiveClaimStationId => _activeClaim?.StationId;

    /// <summary>Recent things the operator should see (acks, auto shutdowns, backups), for every UI.</summary>
    public RecentActivity Activity { get; } = new();

    /// <summary>The latest coin acceptor list.</summary>
    public IReadOnlyList<AcceptorRecord> CurrentAcceptors => _acceptorsSnapshot;

    /// <summary>Short backup status for the web panel, e.g. "OK 6:00 AM".</summary>
    public string? LastBackupText { get; private set; }

    public bool WebPanelRunning => _webPanel.IsRunning;

    public PcPolicyConfig PcPolicy => _pcPolicyConfig;
    public bool IsBackingUp => Volatile.Read(ref _isBackingUp) == 1;

    // Discovery state, for Check Setup and the status tooltip.
    public string? AdvertisedIp { get; private set; }
    public bool AdvertiseHostOverridden { get; private set; }
    public bool UdpDiscoveryRunning => _udpBroadcaster is not null;
    public bool MdnsRunning { get; private set; }
    public string? DiscoveryDiagnosticsText { get; private set; }

    // ---------- Events (raised on background threads) ----------

    /// <summary>A problem the operator should see in the status area.</summary>
    public event EventHandler<MqttConnectionStatus>? StatusReported;

    /// <summary>After each 1 s session tick, before auto idle shutdown runs.</summary>
    public event EventHandler? Ticked;

    /// <summary>Auto idle shutdown sent commands to these stations.</summary>
    public event EventHandler<IReadOnlyList<string>>? AutoIdleShutdownSent;

    /// <summary>A station answered an admin command.</summary>
    public event EventHandler<CommandAckReport>? CommandAcknowledged;

    /// <summary>Backup state changed (running, finished, failed, skipped).</summary>
    public event EventHandler<BackupReport>? BackupStatusChanged;

    /// <summary>LAN discovery started; diagnostics text is now available.</summary>
    public event EventHandler? DiscoveryStarted;

    /// <summary>An update was staged and its swap script started: the app must exit now.</summary>
    public event EventHandler? RestartForUpdateRequested;

    /// <summary>Asks the app to exit (after a short pause so a web reply can go out).</summary>
    public void RequestRestartForUpdate() =>
        _ = Task.Delay(1500).ContinueWith(_ => RestartForUpdateRequested?.Invoke(this, EventArgs.Empty), TaskScheduler.Default);

    // ---------- Lifecycle ----------

    /// <summary>
    /// Initializes the database and starts every background job, in the same
    /// order the window used to: init, tick + backup loops, broker connect,
    /// retained config publish, discovery, OTA file server, update poller.
    /// Returns false (and reports the error) if initialization failed; then
    /// nothing else is started.
    /// </summary>
    public async Task<bool> StartAsync()
    {
        var ct = _shutdown.Token;
        try
        {
            ClosingTime.Load();
            await StationRegistry.InitializeAsync(ct);
            await AcceptorRegistry.InitializeAsync(ct);
            await Sessions.InitializeAsync(ct);
            await Claims.InitializeAsync(ct);
            await RateRepository.InitializeAsync(ct);
            await RateRepository.EnsureSeededAsync(FormatUtc(DateTimeOffset.UtcNow), ct);
            await TabletAppRepository.InitializeAsync(ct);
            await TabletAppRepository.EnsureSeededAsync(FormatUtc(DateTimeOffset.UtcNow), ct);
            await TabletAdminRepository.InitializeAsync(ct);
            await TabletAdminRepository.EnsureSeededAsync(FormatUtc(DateTimeOffset.UtcNow), ct);
            await PcPolicyRepository.InitializeAsync(ct);
            await PcPolicyRepository.EnsureSeededAsync(FormatUtc(DateTimeOffset.UtcNow), ct);
            _pcPolicyConfig = await PcPolicyRepository.GetCurrentConfigAsync(ct) ?? PcPolicyConfig.Default;
            await AbusePreventionRepository.InitializeAsync(ct);
            await AbusePreventionRepository.EnsureSeededAsync(FormatUtc(DateTimeOffset.UtcNow), ct);
            AbusePrevention.UpdateConfig(
                await AbusePreventionRepository.GetCurrentConfigAsync(ct)
                ?? AbusePreventionService.DefaultConfig);
            // S22: event_log must exist before any service appends.
            await EventLog.InitializeAsync(ct);
            // S26: pending_credits must exist before SessionService publishes.
            await PendingCredits.InitializeAsync(ct);

            // Preload SessionService's cache so time remaining shows real
            // values right after start, not "—" until each station is touched.
            var allStations = await Stations.GetAllAsync(ct);
            var deviceTypeByStation = allStations.ToDictionary(
                s => s.StationId,
                s => s.DeviceType,
                StringComparer.Ordinal);
            await Sessions.PreloadActiveSessionsAsync(deviceTypeByStation, ct);
        }
        catch (Exception ex)
        {
            ReportStatus(new MqttConnectionStatus(false, "Startup initialization failed.", ex.Message));
            return false;
        }

        _tickLoop = Task.Run(() => TickLoopAsync(ct));
        _backupLoop = Task.Run(() => BackupLoopAsync(ct));
        await ConnectAsync();

        // Retained config after the broker is up, so fresh clients see rates
        // and the tablet app whitelist immediately on subscribe.
        try
        {
            await Rates.PublishCurrentAsync(ct);
            await TabletAppConfig.PublishCurrentAsync(ct);
            await TabletAdminConfig.PublishCurrentAsync(ct);
            await PcPolicyConfigService.PublishCurrentAsync(ct);
            await PublishAbusePreventionConfigAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportStatus(new MqttConnectionStatus(Mqtt.IsConnected, "Initial config publish failed.", ex.Message));
        }

        // S46: LAN discovery so clients with broker.host="auto" find us.
        StartDiscovery();

        // S50a: embedded HTTP file server for client EXE/APK downloads,
        // serving %ProgramData%\RentalSystem\updates\.
        var updatesDir = Path.Combine(
            Path.GetDirectoryName(DatabasePath) ?? AppContext.BaseDirectory,
            "updates");
        try
        {
            _httpServer = new HttpFileServer(8081, updatesDir);
            _httpServer.Start();
            Debug.WriteLine($"[update] HTTP file server started at {_httpServer.BaseUrl}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[update] HTTP file server failed to start: {ex.Message}");
            Debug.WriteLine($"[update] Run: netsh http add urlacl url=http://{GetLanIpAddress()}:8081/ user=Everyone");
        }

        // Online updates: bridge GitHub update.json -> local broker. The
        // broker is local to the server, so "auto"/blank host = 127.0.0.1.
        try
        {
            var updateBrokerHost = string.IsNullOrWhiteSpace(MqttConfig.Host) ||
                                   MqttConfig.Host.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? "127.0.0.1"
                : MqttConfig.Host;
            _onlineUpdatePoller = new OnlineUpdatePoller(updateBrokerHost, MqttConfig.Port,
                m => Debug.WriteLine(m));
            _onlineUpdatePoller.Start();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[online-update] poller failed to start: {ex.Message}");
        }

        // Web panel: loopback for the owner, plus the LAN for paired phones when phone access is on. A busy port is
        // logged and skipped; the rest of the server keeps running.
        await _webPanel.StartAsync();

        return true;
    }

    /// <summary>Connects (or reconnects) to the broker. Used by Retry.</summary>
    public async Task ConnectAsync()
    {
        try
        {
            await Mqtt.ConnectAsync(_shutdown.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ReportStatus(new MqttConnectionStatus(false, "Could not connect to local broker.", ex.Message));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        _tickTimer.Dispose();
        _backupTimer.Dispose();

        if (_tickLoop is not null)
        {
            try { await _tickLoop; } catch (OperationCanceledException) { }
        }

        if (_backupLoop is not null)
        {
            try { await _backupLoop; } catch (OperationCanceledException) { }
        }

        await Mqtt.DisposeAsync();
        _udpBroadcaster?.Dispose();
        _mdnsAdvertiser?.Dispose();
        _httpServer?.Dispose();
        _onlineUpdatePoller?.Dispose();
        await _webPanel.DisposeAsync();
        _backupGate.Dispose();
        _shutdown.Dispose();
    }

    // ---------- Admin command tracking ----------

    /// <summary>Remembers what an admin command was, for its ack message.</summary>
    public void TrackCommand(string? requestId, string label)
    {
        if (requestId is not null)
        {
            _pendingCommandLabels[requestId] = label;
        }
    }

    /// <summary>
    /// After the operator turns an acceptor's LED off by hand, stop treating
    /// its claim as open (same as the window did before the host existed).
    /// </summary>
    public void ForgetActiveClaimForAcceptor(string acceptorId)
    {
        if (string.Equals(_activeClaim?.AcceptorId, acceptorId, StringComparison.Ordinal))
        {
            _activeClaim = null;
        }
    }

    // ---------- Policy ----------

    /// <summary>
    /// Saves and publishes the PC policy and the coin-slot abuse config, and
    /// makes auto idle shutdown use the new policy right away.
    /// </summary>
    public async Task<(int PcVersion, PcPolicyConfig PcConfig, int AbuseVersion)> UpdatePoliciesAsync(
        PcPolicyConfig pcPolicy,
        AbusePreventionService.Config abuseConfig,
        CancellationToken cancellationToken)
    {
        var (version, config) = await PcPolicyConfigService.UpdateConfigAsync(pcPolicy, cancellationToken);
        var abuseVersion = await AbusePreventionRepository.PublishNewVersionAsync(
            abuseConfig,
            FormatUtc(DateTimeOffset.UtcNow),
            cancellationToken);

        _pcPolicyConfig = config;
        AbusePrevention.UpdateConfig(abuseConfig);
        await PublishAbusePreventionConfigAsync(cancellationToken);
        return (version, config, abuseVersion);
    }

    private async Task PublishAbusePreventionConfigAsync(CancellationToken cancellationToken = default)
    {
        var config = AbusePrevention.CurrentConfig;
        var updatedAt = await AbusePreventionRepository.GetCurrentPublishedAtAsync(cancellationToken)
                        ?? FormatUtc(DateTimeOffset.UtcNow);
        var message = new AbusePreventionConfigMessage
        {
            Enabled = config.Enabled,
            MaxEmptyClaims = config.MaxEmptyClaims,
            BanMinutes = config.BanMinutes,
            UpdatedAt = updatedAt
        };
        await Mqtt.PublishAbusePreventionAsync(message, cancellationToken);
    }

    // ---------- Check Setup ----------

    public async Task<RentalServer.Core.SetupCheck.SetupSnapshot> GatherSetupSnapshotAsync()
    {
        var stations = await Stations.GetAllAsync(_shutdown.Token);
        var acceptors = await Acceptors.GetAllAsync(_shutdown.Token);
        bool? defaultPassword;
        try
        {
            defaultPassword = await TabletAdminRepository.IsDefaultPasswordAsync(_shutdown.Token);
        }
        catch
        {
            defaultPassword = null;
        }

        return await Task.Run(() => SetupProbe.Gather(new SetupProbe.ServerState(
            ServerVersion: GetRunningVersionDisplay(),
            MqttPort: MqttConfig.Port,
            ServerConnectedToBroker: Mqtt.IsConnected,
            AdvertisedIp: AdvertisedIp,
            AdvertiseHostOverridden: AdvertiseHostOverridden,
            UdpDiscoveryRunning: UdpDiscoveryRunning,
            MdnsRunning: MdnsRunning,
            Stations: stations,
            Acceptors: acceptors,
            DefaultAdminPassword: defaultPassword,
            ClosingTimeOn: ClosingTime.Config.Enabled,
            PhoneAccessOn: PhoneAccess.State.Enabled)));
    }

    // ---------- Inbound MQTT handlers ----------

    private async Task HandleStationStatusAsync(string topic, string payload, CancellationToken cancellationToken)
    {
        await StationRegistry.HandleStatusMessageAsync(topic, payload, cancellationToken);

        // Fail-safe lock: when a station comes online with no session yet,
        // create a locked (0-time) session so a freshly-imaged PC is locked by
        // default. StartSessionAsync adopts any existing active session.
        try
        {
            if (!MqttTopics.TryGetStationIdFromStatusTopic(topic, out var stationId))
            {
                return;
            }

            var status = JsonSerializer.Deserialize<StationStatusMessage>(
                payload,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (status is { Online: true } && status.DeviceType is "pc" or "phn" or "tab")
            {
                await Sessions.StartSessionAsync(stationId, status.DeviceType!, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[autolock] ensure-locked-session failed: {ex.Message}");
        }
    }

    private async Task HandleSessionClearAsync(string topic, string payload, CancellationToken cancellationToken)
    {
        if (!MqttTopics.TryGetStationIdFromSessionClearTopic(topic, out var stationId))
        {
            return;
        }

        var message = JsonSerializer.Deserialize<SessionClearRequestMessage>(
            payload,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        if (message is null ||
            !string.Equals(message.StationId, stationId, StringComparison.Ordinal))
        {
            return;
        }

        var station = await Stations.GetAsync(stationId, cancellationToken);
        if (station is null)
        {
            return;
        }

        await Sessions.ClearSessionAsync(stationId, station.DeviceType, cancellationToken);
    }

    private async Task HandleCreditAckAsync(string topic, string payload, CancellationToken cancellationToken)
    {
        if (!MqttTopics.TryGetStationIdFromCreditAckTopic(topic, out var stationId))
        {
            return;
        }

        CreditAckMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<CreditAckMessage>(
                payload,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            // Malformed ACK: drop; the retry sweep keeps republishing.
            return;
        }

        if (message is null ||
            !string.Equals(message.StationId, stationId, StringComparison.Ordinal))
        {
            return;
        }

        // 0 rows = duplicate ACK after a successful first delivery (protocol §7).
        await PendingCredits.DeleteAsync(stationId, message.SeqNo, cancellationToken);
    }

    // S49 follow-up: the client's ack confirms the station actually received
    // the command. For reboot/shutdown it acks just before it goes offline.
    private Task HandleCommandAckAsync(string topic, string payload, CancellationToken cancellationToken)
    {
        if (!MqttTopics.TryGetStationIdFromCommandAckTopic(topic, out var stationId))
        {
            return Task.CompletedTask;
        }

        AdminCommandAckMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<AdminCommandAckMessage>(
                payload,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return Task.CompletedTask;
        }

        if (message is null || string.IsNullOrWhiteSpace(message.RequestId))
        {
            return Task.CompletedTask;
        }

        _ = ReportAckAsync(stationId, message);
        return Task.CompletedTask;
    }

    // A fast LAN ack can arrive before the sender (window or web panel) has
    // stored the command's label right after publishing. Wait up to ~1 s for
    // it, then fall back to "Command" (e.g. after a server restart).
    private async Task ReportAckAsync(string stationId, AdminCommandAckMessage message)
    {
        string? label = null;
        for (var i = 0; i < 20 && label is null; i++)
        {
            if (_pendingCommandLabels.TryRemove(message.RequestId, out var known))
            {
                label = known;
                break;
            }

            try { await Task.Delay(50, _shutdown.Token); } catch (OperationCanceledException) { return; }
        }

        label ??= "Command";
        var (text, isError) = message.Result switch
        {
            "rejected" => ($"{label}: {stationId} rejected the command — " +
                           $"{(string.IsNullOrWhiteSpace(message.Detail) ? "no reason given" : message.Detail)}.", true),
            "acknowledged" or "completed" => ($"{label}: {stationId} acknowledged the command.", false),
            _ => ($"{label}: {stationId} responded ({message.Result}).", false)
        };

        Activity.Add(!isError, text);
        CommandAcknowledged?.Invoke(this, new CommandAckReport(stationId, label, message.Result, message.Detail, text, isError));
    }

    // ---------- Background loops ----------

    private async Task TickLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _tickTimer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await Sessions.TickAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ReportStatus(new MqttConnectionStatus(Mqtt.IsConnected, "Session tick failed.", ex.Message));
                }

                // The UI refreshes time remaining AFTER the tick, so a lock
                // transition the tick just produced shows on the same cycle.
                Ticked?.Invoke(this, EventArgs.Empty);
                await DispatchAutoIdleShutdownsAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DispatchAutoIdleShutdownsAsync(CancellationToken cancellationToken)
    {
        var activeClaimStationId = ActiveClaimStationId;
        var snapshots = _stationsSnapshot
            .Select(station => new PcIdleStationSnapshot(
                station.StationId,
                station.DeviceType,
                station.IsOnline,
                Sessions.GetLiveRemainingSeconds(station.StationId) ?? 0,
                station.IsOnline &&
                string.Equals(station.StationId, activeClaimStationId, StringComparison.Ordinal)))
            .ToArray();

        var targets = _pcIdleShutdownTracker.Update(_pcPolicyConfig, snapshots);
        if (targets.Count == 0)
        {
            return;
        }

        var sent = new List<string>();
        foreach (var stationId in targets)
        {
            var result = await AdminCommands.ShutdownPcAsync(stationId, "auto idle shutdown", cancellationToken);
            if (result.Status == AdminCommandStatus.Published)
            {
                sent.Add(stationId);
                TrackCommand(result.RequestId, "Auto Idle Shutdown");
            }
        }

        if (sent.Count > 0)
        {
            Activity.Add(true, $"Auto Idle Shutdown: sent to {string.Join(", ", sent)}.");
            AutoIdleShutdownSent?.Invoke(this, sent);
        }
    }

    private async Task BackupLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await CreateScheduledBackupIfDueAsync(cancellationToken);

            while (await _backupTimer.WaitForNextTickAsync(cancellationToken))
            {
                await CreateScheduledBackupIfDueAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task CreateScheduledBackupIfDueAsync(CancellationToken cancellationToken)
    {
        if (HasBackupTodayUtc(BackupOptions.BackupRootPath))
        {
            LastBackupText = "Done today";
            BackupStatusChanged?.Invoke(this, new BackupReport(BackupState.AlreadyDoneToday, "scheduled", null, null));
            return;
        }

        await RunBackupAsync("scheduled", cancellationToken);
    }

    /// <summary>
    /// Creates a backup now. Returns Busy if one is already running. Progress
    /// is also raised through BackupStatusChanged.
    /// </summary>
    public async Task<BackupReport> RunBackupAsync(string reason, CancellationToken cancellationToken)
    {
        if (!await _backupGate.WaitAsync(0, cancellationToken))
        {
            return new BackupReport(BackupState.Busy, reason, null, null);
        }

        Volatile.Write(ref _isBackingUp, 1);
        BackupStatusChanged?.Invoke(this, new BackupReport(BackupState.Running, reason, null, null));

        BackupReport report;
        try
        {
            var result = await _backupService.CreateBackupAsync(
                BackupOptions with { Reason = reason },
                cancellationToken);
            report = new BackupReport(BackupState.Completed, reason, result, null);
        }
        catch (OperationCanceledException)
        {
            report = new BackupReport(BackupState.Cancelled, reason, null, null);
        }
        catch (Exception ex)
        {
            report = new BackupReport(BackupState.Failed, reason, null, ex.Message);
        }
        finally
        {
            _backupGate.Release();
            Volatile.Write(ref _isBackingUp, 0);
        }

        LastBackupText = DescribeBackup(report) ?? LastBackupText;
        if (report.State is BackupState.Completed or BackupState.Failed)
        {
            Activity.Add(report.State == BackupState.Completed,
                report.State == BackupState.Completed ? "Backup finished." : $"Backup failed: {report.Error}");
        }

        BackupStatusChanged?.Invoke(this, report);
        return report;
    }

    // ---------- Discovery ----------

    private void StartDiscovery()
    {
        // advertiseHost (config override) wins when set: the escape hatch for
        // a multi-homed server. Otherwise auto-detect, then the broker host.
        var candidates = DescribeCandidateAdapters();
        foreach (var line in candidates)
        {
            Debug.WriteLine($"[discovery] candidate adapter: {line}");
        }

        var advertiseHostOverride = MqttConfig.AdvertiseHost;
        var usingOverride = !string.IsNullOrWhiteSpace(advertiseHostOverride);
        var lanIp = usingOverride ? advertiseHostOverride! : GetLanIpAddress() ?? MqttConfig.Host;
        AdvertisedIp = lanIp;
        AdvertiseHostOverridden = usingOverride;

        var chosenSource = usingOverride ? "advertiseHost config override" : "auto-detected/fallback";
        Debug.WriteLine($"[discovery] chosen advertise IP: {lanIp} (source: {chosenSource})");

        // Operator-visible copy of the same lines (Debug output is invisible
        // in Release): explains which NIC was picked on a multi-homed server.
        var diagnosticsLines = new List<string> { "Discovery:" };
        diagnosticsLines.AddRange(candidates.Select(line => $"  adapter: {line}"));
        diagnosticsLines.Add($"  chosen advertise IP: {lanIp} (source: {chosenSource})");
        DiscoveryDiagnosticsText = string.Join("\n", diagnosticsLines);
        DiscoveryStarted?.Invoke(this, EventArgs.Empty);

        _udpBroadcaster = new UdpDiscoveryBroadcaster(lanIp, MqttConfig.Port, "1.1.0");
        _udpBroadcaster.Start();
        Debug.WriteLine($"[discovery] UDP broadcaster started, advertising {lanIp}:{MqttConfig.Port}");

        // mDNS reaches Wi-Fi devices the wired broadcast can't. Best-effort:
        // a 5353 bind failure must not take the server down.
        try
        {
            _mdnsAdvertiser = new MdnsDiscoveryAdvertiser(lanIp, MqttConfig.Port, "1.1.0");
            _mdnsAdvertiser.Start();
            MdnsRunning = true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[discovery] mDNS advertiser failed to start: {ex.Message}");
        }
    }

    private void ReportStatus(MqttConnectionStatus status) => StatusReported?.Invoke(this, status);

    private static string? DescribeBackup(BackupReport report) => report.State switch
    {
        BackupState.Completed => $"OK {DateTime.Now:h:mm tt}",
        BackupState.Failed => "Failed",
        BackupState.Running => "Running…",
        _ => null
    };
}

public sealed record CommandAckReport(string StationId, string Label, string? Result, string? Detail, string Message, bool IsError);

public enum BackupState { Running, Completed, Failed, Cancelled, Busy, AlreadyDoneToday }

public sealed record BackupReport(BackupState State, string Reason, ServerBackupResult? Result, string? Error);
