using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using NetLimiterPro.Core.Engine;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Native;
using NetLimiterPro.Core.Remote;
using NetLimiterPro.Core.Storage;
using static NetLimiterPro.Core.Engine.MonitorPipe;

namespace NetLimiterPro.App;

internal sealed class DesktopMonitor : IDisposable
{
    private readonly NetworkMonitorService? _local;
    private readonly RemoteAdminServer? _remote;
    private readonly ServiceConfig? _serviceConfig;
    private readonly Dispatcher _dispatcher;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _seenAsks = new();
    private List<BlockerEvent> _blockerEvents = [];
    private List<QuotaStatus> _quotas = [];
    private RemoteStatus _remoteStatus = new(false, "", "");

    public ConfigStore Config { get; }
    public StatsDatabase StatsDb { get; }
    public bool UsesService => _serviceConfig != null;
    public bool IsElevated { get; } = ProcessMetadataResolver.IsCurrentProcessElevated();
    public SystemActivitySnapshot LatestSnapshot { get; private set; } = new();
    public EngineMode Mode => LatestSnapshot.EngineMode;
    public string EngineStatusMessage => LatestSnapshot.EngineStatusMessage;
    public RemoteStatus Remote => _remote == null
        ? _remoteStatus : new RemoteStatus(_remote.IsRunning, _remote.ListenUrl, _remote.LastError);
    public event Action<SystemActivitySnapshot>? SnapshotUpdated;
    public event Action<BlockerAskRequest>? BlockerAskRequested;
    public event Action<BlockerEvent>? BlockerEventLogged;
    public event Action<QuotaStatus>? QuotaExceeded;

    public DesktopMonitor(StatsDatabase db, Dispatcher dispatcher, bool useService)
    {
        StatsDb = db;
        _dispatcher = dispatcher;
        if (useService)
        {
            _serviceConfig = new ServiceConfig((action, body) => Run(action, body, () => { }));
            Config = _serviceConfig;
            ShowDisconnected();
        }
        else
        {
            Config = new ConfigStore();
            _local = new NetworkMonitorService(Config, db);
            _remote = new RemoteAdminServer(_local);
            _local.SnapshotUpdated += SetSnapshot;
            _local.BlockerAskRequested += a => BlockerAskRequested?.Invoke(a);
            _local.BlockerEventLogged += b => BlockerEventLogged?.Invoke(b);
            _local.QuotaExceeded += q => QuotaExceeded?.Invoke(q);
        }
        Config.LoadAll(createMissing: !useService);
        _serviceConfig?.MarkSettingsSaved();
    }

    public void Start(bool captureEnabled)
    {
        if (_local != null)
        {
            _local.Start(captureEnabled);
            if (captureEnabled && Config.Settings.RemoteAdminEnabled) _remote!.Start();
        }
        else
        {
            var token = _stop.Token;
            _ = PollAsync(token);
        }
    }

    private async Task PollAsync(CancellationToken token)
    {
        string version = "";
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var reply = await CallAsync("poll", version, token);
                    if (reply.Status is not { } status) throw new IOException(reply.Error ?? "Monitor status is unavailable.");
                    await _dispatcher.InvokeAsync(() => ApplyStatus(reply, status), DispatcherPriority.Background, token);
                    version = status.Version;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or UnauthorizedAccessException or JsonException ||
                    ex is OperationCanceledException && !token.IsCancellationRequested)
                {
                    await _dispatcher.InvokeAsync(ShowDisconnected, DispatcherPriority.Background, token);
                }
                await Task.Delay(Math.Clamp(Config.Settings.RefreshIntervalMs, 500, 5000), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _dispatcher.HasShutdownStarted) { }
    }

    private void ApplyStatus(Reply reply, MonitorStatus status)
    {
        if (reply.Remote != null) _remoteStatus = reply.Remote;
        if (status.Config != null) _serviceConfig!.ApplyRemoteConfig(status.Config);
        var oldEvents = _blockerEvents;
        var oldQuotas = _quotas;
        _blockerEvents = status.BlockerEvents;
        _quotas = status.Quotas;
        status.Snapshot.EngineStatusMessage = "Windows service · " + status.Snapshot.EngineStatusMessage;
        SetSnapshot(status.Snapshot);
        _seenAsks.IntersectWith(status.Asks.Select(a => a.RequestId));
        foreach (var ask in status.Asks)
            if (_seenAsks.Add(ask.RequestId)) BlockerAskRequested?.Invoke(ask);
        if (_blockerEvents.FirstOrDefault() is { } newest && newest.TimestampUtc != oldEvents.FirstOrDefault()?.TimestampUtc)
            BlockerEventLogged?.Invoke(newest);
        foreach (var quota in _quotas.Where(q => q.IsExceeded && oldQuotas.Any(old => old.RuleId == q.RuleId &&
                     (!old.IsExceeded || old.PeriodStartUtc != q.PeriodStartUtc))))
            QuotaExceeded?.Invoke(quota);
    }

    private void ShowDisconnected()
    {
        _remoteStatus = new RemoteStatus(false, "", "Waiting for the Windows monitor service.");
        SetSnapshot(new SystemActivitySnapshot
        {
            MachineName = Environment.MachineName,
            EngineMode = EngineMode.Stopped,
            EngineStatusMessage = IsElevated ? "Waiting for the Windows monitor service." :
                "Open as administrator to connect to the Windows monitor service."
        });
    }

    private void SetSnapshot(SystemActivitySnapshot snapshot)
    {
        snapshot.IsElevated = IsElevated;
        LatestSnapshot = snapshot;
        SnapshotUpdated?.Invoke(snapshot);
    }

    private void Run(string action, object? data, Action local, bool ignoreUnavailable = false)
    {
        if (_local != null) { local(); return; }
        try
        {
            var reply = CallAsync(action, data, _stop.Token).GetAwaiter().GetResult();
            if (reply.Error != null) throw new IOException(reply.Error);
            if (reply.Remote != null) _remoteStatus = reply.Remote;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        {
            if (!ignoreUnavailable) throw new MonitorCommandException(ex);
        }
    }

    public void SetAppLimit(string path, string name, TrafficDirection dir, bool enabled, long bytes) =>
        Run("appLimit", new RuleTarget(path, name, dir, enabled, bytes), () => _local!.SetAppLimit(path, name, dir, enabled, bytes));
    public void SetGlobalLimit(TrafficDirection dir, bool enabled, long bytes) =>
        Run("globalLimit", new RuleTarget(Direction: dir, Enabled: enabled, BytesPerSecond: bytes), () => _local!.SetGlobalLimit(dir, enabled, bytes));
    public void SetAppPriority(string path, string name, bool enabled, PriorityLevel priority) =>
        Run("appPriority", new RuleTarget(path, name, Enabled: enabled, Priority: priority), () => _local!.SetAppPriority(path, name, enabled, priority));
    public void SetAppBlocker(string path, string name, bool enabled, BlockerAction action) =>
        Run("appBlocker", new RuleTarget(path, name, Enabled: enabled, BlockAction: action), () => _local!.SetAppBlocker(path, name, enabled, action));
    public void SetConnectionRule(string path, string name, string ip, int? port, RuleType type, TrafficDirection dir,
        bool enabled, long bytes = 256 * 1024, BlockerAction action = BlockerAction.Deny) =>
        Run("connectionRule", new RuleTarget(path, name, dir, enabled, bytes, BlockAction: action, RemoteIp: ip, RemotePort: port, RuleType: type),
            () => _local!.SetConnectionRule(path, name, ip, port, type, dir, enabled, bytes, action));
    public void ResolveBlockerAsk(BlockerAskRequest ask, BlockerAskDecision decision) =>
        Run("resolveAsk", new AskResponse(ask.RequestId, decision), () => _local!.ResolveBlockerAsk(ask, decision));
    public List<BlockerEvent> GetRecentBlockerEvents() => _local?.GetRecentBlockerEvents() ?? _blockerEvents;
    public List<QuotaStatus> GetAllQuotaStatuses() => _local?.Rules.GetAllQuotaStatuses() ?? _quotas;
    public void ResetQuota(string ruleId) => Run("resetQuota", ruleId, () => _local!.Rules.ResetQuota(ruleId));
    public void FlushStatsAndHistoryToDatabase() => Run("flush", null, () => _local!.FlushStatsAndHistoryToDatabase(), ignoreUnavailable: true);
    public void StartRemote() => Run("startRemote", null, () => _remote!.Start());
    public void StopRemote() => Run("stopRemote", null, () => _remote!.Stop());

    public void StopLocal()
    {
        _remote?.Stop();
        _local?.Stop();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _remote?.Dispose();
        _local?.Dispose();
        _stop.Dispose();
    }

    private sealed class ServiceConfig(Action<string, object?> send) : ConfigStore
    {
        private JsonObject _savedSettings = new();

        public void MarkSettingsSaved() => _savedSettings = (JsonObject)JsonSerializer.SerializeToNode(Settings)!;

        public void ApplyRemoteConfig(FullConfigBundle bundle)
        {
            _savedSettings = (JsonObject)JsonSerializer.SerializeToNode(bundle.Settings)!;
            ReplaceConfig(bundle, persist: false);
        }

        public override void SaveSettings()
        {
            var current = (JsonObject)JsonSerializer.SerializeToNode(Settings)!;
            var changes = new JsonObject();
            foreach (var (name, value) in current)
                if (!JsonNode.DeepEquals(_savedSettings[name], value))
                    changes[name] = value?.DeepClone();
            if (changes.Count == 0) return;
            send("settings", changes);
            _savedSettings = current;
        }

        public override void ApplyBundle(FullConfigBundle bundle) => send("import", bundle);
        public override void AddOrUpdateRule(TrafficRule rule) => send("saveRule", rule);
        public override bool RemoveRule(string id) { send("removeRule", id); return true; }
        public override void MoveRuleOrder(string id, int delta) => send("ruleOrder", new RuleOrder(id, delta));
        public override void AddOrUpdateFilter(TrafficFilter filter) => send("saveFilter", filter);
        public override bool RemoveFilter(string id) { send("removeFilter", id); return true; }
        public override void AddOrUpdateZone(CustomZone zone) => send("saveZone", zone);
        public override bool RemoveZone(string id) { send("removeZone", id); return true; }
    }
}

internal sealed class MonitorCommandException(Exception cause) : Exception(cause.Message, cause);
