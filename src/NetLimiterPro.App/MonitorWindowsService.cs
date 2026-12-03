using System.IO;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetLimiterPro.Core.Engine;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Remote;
using NetLimiterPro.Core.Storage;
using static NetLimiterPro.Core.Engine.MonitorPipe;

namespace NetLimiterPro.App;

internal sealed class MonitorWindowsService : ServiceBase
{
    private CancellationTokenSource? _stop;
    private Task? _worker;

    public MonitorWindowsService()
    {
        ServiceName = MonitorPipe.ServiceName;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _worker = Task.Run(async () =>
        {
            try
            {
                var config = new ConfigStore();
                config.LoadAll();
                using var db = new StatsDatabase();
                using var monitor = new NetworkMonitorService(config, db);
                using var remote = new RemoteAdminServer(monitor);
                monitor.Start();
                if (!monitor.IsCapturing) throw new InvalidOperationException(monitor.EngineStatusMessage);
                if (config.Settings.RemoteAdminEnabled) remote.Start();

                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                var listener = ListenAsync(monitor, remote, lifetime.Token);
                try
                {
                    while (await Task.WhenAny(listener, Task.Delay(TimeSpan.FromSeconds(3), token)) != listener)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!monitor.IsCapturing)
                            throw new InvalidOperationException("The network capture thread stopped.");
                    }
                    await listener;
                }
                finally
                {
                    lifetime.Cancel();
                    try { await listener; } catch (OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                App.LogError("Background monitor", ex);
                // Let SCM apply the configured recovery actions after an unexpected engine failure.
                if (!token.IsCancellationRequested) Environment.Exit(1);
            }
        }, token);
    }

    protected override void OnStop() => StopMonitor();
    protected override void OnShutdown() => StopMonitor();

    private void StopMonitor()
    {
        _stop?.Cancel();
        try { _worker?.Wait(TimeSpan.FromSeconds(15)); } catch (AggregateException) { }
        _stop?.Dispose();
    }

    private static async Task ListenAsync(NetworkMonitorService monitor, RemoteAdminServer remote, CancellationToken token)
    {
        string instance = Guid.NewGuid().ToString("N");
        long revision = 0;
        monitor.Config.ConfigChanged += () => Interlocked.Increment(ref revision);
        using var pipe = CreateServer();
        while (!token.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(token);
            try
            {
                using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(6));
                var request = await ReadAsync<Request>(pipe, requestTimeout.Token);
                Reply reply;
                try
                {
                    string version = $"{instance}:{Volatile.Read(ref revision)}";
                    MonitorStatus? status = null;
                    if (request.Action == "poll")
                    {
                        status = new MonitorStatus(version, monitor.LatestSnapshot,
                            request.Data.GetString() == version ? null : monitor.Config.GetBundle(),
                            monitor.GetPendingBlockerAsks(), monitor.GetRecentBlockerEvents(),
                            monitor.Rules.GetAllQuotaStatuses());
                    }
                    else
                    {
                        Dispatch(monitor, remote, request);
                    }
                    reply = new Reply(Remote: new RemoteStatus(remote.IsRunning, remote.ListenUrl, remote.LastError), Status: status);
                }
                catch (Exception ex) { reply = new Reply(Error: ex.Message); }
                await WriteAsync(pipe, reply, requestTimeout.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException) { }
            finally { pipe.Disconnect(); }
        }
    }

    private static void Dispatch(NetworkMonitorService monitor, RemoteAdminServer remote, Request request)
    {
        T Body<T>() => request.Data.Deserialize<T>() ?? throw new InvalidDataException("Missing monitor command data.");
        var config = monitor.Config;
        switch (request.Action)
        {
            case "settings": config.ApplySettingsPatch(Body<JsonObject>()); break;
            case "import": config.ApplyBundle(Body<FullConfigBundle>()); break;
            case "saveRule": config.AddOrUpdateRule(Body<TrafficRule>()); break;
            case "removeRule": config.RemoveRule(Body<string>()); break;
            case "ruleOrder":
                var order = Body<RuleOrder>();
                config.MoveRuleOrder(order.Id, order.Delta);
                break;
            case "saveFilter": config.AddOrUpdateFilter(Body<TrafficFilter>()); break;
            case "removeFilter": config.RemoveFilter(Body<string>()); break;
            case "saveZone": config.AddOrUpdateZone(Body<CustomZone>()); break;
            case "removeZone": config.RemoveZone(Body<string>()); break;
            case "resetQuota": monitor.Rules.ResetQuota(Body<string>()); break;
            case "resolveAsk":
                var ask = Body<AskResponse>();
                monitor.ResolveBlockerAsk(ask.Id, ask.Decision);
                break;
            case "flush": monitor.FlushStatsAndHistoryToDatabase(); break;
            case "startRemote": remote.Start(); break;
            case "stopRemote": remote.Stop(); break;
            case "appLimit":
            case "globalLimit":
            case "appPriority":
            case "appBlocker":
            case "connectionRule": ApplyRule(monitor, request.Action, Body<RuleTarget>()); break;
            default: throw new InvalidDataException("Unknown monitor command.");
        }
    }

    private static void ApplyRule(NetworkMonitorService monitor, string action, RuleTarget target)
    {
        var (path, name, direction, enabled, bytes, priority, block, ip, port, type) = target;
        switch (action)
        {
            case "appLimit": monitor.SetAppLimit(path, name, direction, enabled, bytes); break;
            case "globalLimit": monitor.SetGlobalLimit(direction, enabled, bytes); break;
            case "appPriority": monitor.SetAppPriority(path, name, enabled, priority); break;
            case "appBlocker": monitor.SetAppBlocker(path, name, enabled, block); break;
            case "connectionRule": monitor.SetConnectionRule(path, name, ip, port, type, direction, enabled, bytes, block); break;
        }
    }
}
