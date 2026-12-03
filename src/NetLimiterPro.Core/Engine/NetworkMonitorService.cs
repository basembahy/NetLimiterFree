using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Native;
using NetLimiterPro.Core.Storage;
using NetLimiterPro.Core.Utilities;
using static NetLimiterPro.Core.Storage.StatsDatabase;

namespace NetLimiterPro.Core.Engine;

/// <summary>
/// 3-second sliding rate window that matches NetLimiter's smooth rate display:
/// avoids 1-second burst spikes and 0 B/s dropouts between YouTube/DASH video chunks
/// while reporting exact true speed on steady transfers and exact byte totals in Stats/Quotas.
/// </summary>
public sealed class RollingRateWindow
{
    private const int Slots = 3;
    private readonly long[] _bytes = new long[Slots];
    private readonly double[] _secs = new double[Slots];
    private int _idx;
    private int _count;

    public double AddSampleAndGetRate(long bytes, double elapsedSec)
    {
        _bytes[_idx] = Math.Max(0, bytes);
        _secs[_idx] = Math.Max(0.1, elapsedSec);
        _idx = (_idx + 1) % Slots;
        if (_count < Slots) _count++;

        long sumBytes = 0;
        double sumSec = 0;
        for (int i = 0; i < _count; i++)
        {
            sumBytes += _bytes[i];
            sumSec += _secs[i];
        }
        return sumSec > 0 ? sumBytes / sumSec : 0;
    }
}

public sealed class NetworkMonitorService : IDisposable
{
    private const int HistorySamples = 60;
    private readonly ConfigStore _config;
    private readonly StatsDatabase _statsDb;
    private readonly RuleEngine _ruleEngine;
    private readonly ProcessMetadataResolver _procResolver = new();
    private readonly int _selfPid = Environment.ProcessId;

    private readonly ConcurrentDictionary<string, string> _dnsCache = new();
    private readonly ConcurrentDictionary<string, bool> _dnsPending = new();
    private readonly ConcurrentDictionary<string, string> _flowHostMap = new();
    private readonly ConcurrentDictionary<string, string> _ipSniCache = new();
    private readonly EndpointOwners _owners = new();
    private readonly object _ownerScanLock = new();

    private readonly record struct StatsBucketKey(long Minute, string Zone);
    private readonly object _statsLock = new();
    private readonly object _flushLock = new();
    private readonly Dictionary<(LiveAppState App, StatsBucketKey Bucket), StatsDelta> _appStats = new();
    private readonly Dictionary<(string Host, StatsBucketKey Bucket), StatsDelta> _websiteStats = new();

    private sealed class LiveConnectionState
    {
        public string Key = "";
        public int Pid;
        public string AppKey = "";
        public string AppName = "";
        public string AppPath = "";
        public ProtocolType Protocol;
        public string LocalIp = "";
        public int LocalPort;
        public string RemoteIp = "";
        public int RemotePort;
        public string TcpState = "";
        public NetworkZone Zone;
        public string ZoneLabel = "Internet";
        public DateTime FirstSeenUtc = DateTime.UtcNow;
        public DateTime LastSeenUtc = DateTime.UtcNow;
        public long PendingDlBytes;
        public long PendingUlBytes;
        public Dictionary<StatsBucketKey, (long Dl, long Ul)>? AwaitingOwner;
        public long TotalDlBytes;
        public long TotalUlBytes;
        public double DlRate;
        public double UlRate;
        public readonly RollingRateWindow DlWindow = new();
        public readonly RollingRateWindow UlWindow = new();
        public string FirewallState = "Allowed";
    }

    private sealed class LiveAppState
    {
        public string AppKey = "";
        public ProcessMetadata Meta = new();
        public readonly HashSet<int> Pids = new();
        public long PendingDlBytes;
        public long PendingUlBytes;
        public long UnflushedDbDlBytes;
        public long UnflushedDbUlBytes;
        public long SessionDlBytes;
        public long SessionUlBytes;
        public double DlRate;
        public double UlRate;
        public readonly RollingRateWindow DlWindow = new();
        public readonly RollingRateWindow UlWindow = new();
        public DateTime LastActiveUtc = DateTime.UtcNow;
        public NetworkZone PrimaryZone = NetworkZone.Internet;
        public string PrimaryZoneLabel = "Internet";
        public readonly double[] DlHistory = new double[HistorySamples];
        public readonly double[] UlHistory = new double[HistorySamples];
        public int HistoryIdx;
    }

    private sealed class PacedPacket
    {
        public byte[] Data = Array.Empty<byte>();
        public int Length;
        public WinDivertNative.WINDIVERT_ADDRESS Addr;
        public long ReleaseTick;
        public PriorityLevel Priority;
    }

    private readonly ConcurrentDictionary<string, LiveConnectionState> _connections = new();
    private readonly ConcurrentDictionary<string, LiveAppState> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BlockerAskRequest> _pendingAsks = new();
    private readonly ConcurrentDictionary<string, BlockerAction> _sessionAskDecisions = new();
    private readonly ConcurrentQueue<BlockerEvent> _recentBlockerEvents = new();
    private readonly ConcurrentQueue<ConnectionHistoryRecord> _pendingHistoryRecords = new();
    private readonly ConcurrentDictionary<string, DateTime> _blockerLogDebounce = new();

    private readonly double[] _globalDlHistory = new double[HistorySamples];
    private readonly double[] _globalUlHistory = new double[HistorySamples];
    private int _globalHistoryIdx;
    private long _sessionGlobalDl;
    private long _sessionGlobalUl;
    private long _blockedPackets;
    private long _throttledPackets;
    private Dictionary<string, (long Dl, long Ul)> _todayTotalsCache = new(StringComparer.OrdinalIgnoreCase);

    private long _prevNicRxBytes = -1;
    private long _prevNicTxBytes = -1;

    private IntPtr _socketHandle = WinDivertNative.INVALID_HANDLE_VALUE;
    private IntPtr _flowHandle = WinDivertNative.INVALID_HANDLE_VALUE;
    private IntPtr _netHandle = WinDivertNative.INVALID_HANDLE_VALUE;
    private readonly object _sendLock = new();
    private readonly PriorityQueue<PacedPacket, (long Tick, int NegPrio)> _pacingQueue = new();
    private readonly object _pacingLock = new();
    private readonly AutoResetEvent _pacingSignal = new(false);

    private long _lastFastPidScanTick;
    private readonly RollingRateWindow _kernelDlWindow = new();
    private readonly RollingRateWindow _kernelUlWindow = new();

    private CancellationTokenSource? _cts;
    private Mutex? _captureInstance;
    private Thread? _socketThread;
    private Thread? _flowThread;
    private Thread? _netThread;
    private Thread? _pacingThread;
    private Task? _aggregatorTask;
    private int _tickCount;

    public ConfigStore Config => _config;
    public StatsDatabase StatsDb => _statsDb;
    public RuleEngine Rules => _ruleEngine;
    public EngineMode Mode { get; private set; } = EngineMode.Stopped;
    public string EngineStatusMessage { get; private set; } = "Starting...";
    public bool IsElevated { get; } = ProcessMetadataResolver.IsCurrentProcessElevated();
    public SystemActivitySnapshot LatestSnapshot { get; private set; } = new();

    public event Action<SystemActivitySnapshot>? SnapshotUpdated;
    public event Action<BlockerAskRequest>? BlockerAskRequested;
    public event Action<BlockerEvent>? BlockerEventLogged;
    public event Action<QuotaStatus>? QuotaExceeded;

    public NetworkMonitorService(ConfigStore config, StatsDatabase statsDb)
    {
        _config = config;
        _statsDb = statsDb;
        _ruleEngine = new RuleEngine(config, statsDb);
        _ruleEngine.QuotaExceeded += q => QuotaExceeded?.Invoke(q);
    }

    public bool IsCapturing => Mode == EngineMode.WinDivertKernel && _netThread?.IsAlive == true;

    public void Start(bool captureEnabled = true)
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();

        try { _todayTotalsCache = _statsDb.GetTodayTotalsByApp(); } catch { }
        try
        {
            foreach (var ev in _statsDb.GetRecentBlockerEvents(100).AsEnumerable().Reverse())
                _recentBlockerEvents.Enqueue(ev);
        }
        catch { }

        ScanIpHelperConnections();

        if (captureEnabled && IsElevated && WinDivertNative.IsDriverAvailable())
        {
            var security = new MutexSecurity();
            foreach (var role in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(role, null), MutexRights.FullControl, AccessControlType.Allow));
            _captureInstance = MutexAcl.Create(false, @"Global\NetLimiterPro_Capture", out bool firstInstance, security);
            if (firstInstance)
            {
                TryStartWinDivert();
                if (Mode != EngineMode.WinDivertKernel) ReleaseCaptureInstance();
            }
            else
            {
                ReleaseCaptureInstance();
                Mode = EngineMode.MonitorFallback;
                EngineStatusMessage = "Another NetLimiter Pro process is already monitoring traffic.";
            }
        }
        else if (!IsElevated)
        {
            Mode = EngineMode.MonitorFallback;
            EngineStatusMessage = "Monitor Mode (Standard User) — Click 'Run as Admin' to enable WinDivert Kernel Limiter & Interactive Firewall";
        }
        else
        {
            Mode = EngineMode.MonitorFallback;
            EngineStatusMessage = "Monitor Mode — WinDivert64.sys not found alongside executable";
        }

        // Emit immediate initial snapshot so UI populates instantaneously
        LatestSnapshot = BuildSnapshotAndTick(1.0);
        SnapshotUpdated?.Invoke(LatestSnapshot);

        _aggregatorTask = Task.Run(() => AggregatorLoopAsync(_cts.Token));
    }

    private void TryStartWinDivert()
    {
        try
        {
            // Open SOCKET layer first: captures ProcessId at bind()/connect()/accept() BEFORE Packet #1 hits the wire!
            _socketHandle = WinDivertNative.WinDivertOpen(
                "true",
                WinDivertNative.Layer.Socket,
                0,
                WinDivertNative.OpenFlags.Sniff | WinDivertNative.OpenFlags.RecvOnly);

            if (_socketHandle != WinDivertNative.INVALID_HANDLE_VALUE)
            {
                WinDivertNative.WinDivertSetParam(_socketHandle, WinDivertNative.Param.QueueLength, 8192);
                WinDivertNative.WinDivertSetParam(_socketHandle, WinDivertNative.Param.QueueSize, 8 * 1024 * 1024);
            }

            _flowHandle = WinDivertNative.WinDivertOpen(
                "true",
                WinDivertNative.Layer.Flow,
                0,
                WinDivertNative.OpenFlags.Sniff | WinDivertNative.OpenFlags.RecvOnly);

            if (_flowHandle != WinDivertNative.INVALID_HANDLE_VALUE)
            {
                WinDivertNative.WinDivertSetParam(_flowHandle, WinDivertNative.Param.QueueLength, 8192);
                WinDivertNative.WinDivertSetParam(_flowHandle, WinDivertNative.Param.QueueSize, 8 * 1024 * 1024);
            }

            string filter = "(ip or ipv6) and !loopback";
            _netHandle = WinDivertNative.WinDivertOpen(
                filter,
                WinDivertNative.Layer.Network,
                0,
                WinDivertNative.OpenFlags.None);

            if (_netHandle == WinDivertNative.INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                CloseWinDivertHandles();
                Mode = EngineMode.MonitorFallback;
                EngineStatusMessage = $"Monitor Mode — WinDivert open failed (Win32 error {err}).";
                return;
            }

            WinDivertNative.WinDivertSetParam(_netHandle, WinDivertNative.Param.QueueLength, 16384);
            WinDivertNative.WinDivertSetParam(_netHandle, WinDivertNative.Param.QueueSize, 16 * 1024 * 1024);
            WinDivertNative.WinDivertSetParam(_netHandle, WinDivertNative.Param.QueueTime, 2000);

            Mode = EngineMode.WinDivertKernel;
            EngineStatusMessage = "WinDivert 2.2 Kernel Engine Active — Full Bandwidth Limiting, Priority QoS, Quotas & Interactive Firewall";

            if (_socketHandle != WinDivertNative.INVALID_HANDLE_VALUE)
            {
                _socketThread = new Thread(SocketCaptureLoop) { IsBackground = true, Name = "NL-WinDivert-Socket", Priority = ThreadPriority.AboveNormal };
                _socketThread.Start();
            }

            if (_flowHandle != WinDivertNative.INVALID_HANDLE_VALUE)
            {
                _flowThread = new Thread(FlowCaptureLoop) { IsBackground = true, Name = "NL-WinDivert-Flow", Priority = ThreadPriority.AboveNormal };
                _flowThread.Start();
            }

            _pacingThread = new Thread(PacingDispatchLoop) { IsBackground = true, Name = "NL-Packet-Pacer", Priority = ThreadPriority.Highest };
            _pacingThread.Start();

            _netThread = new Thread(NetworkPacketLoop) { IsBackground = true, Name = "NL-WinDivert-Net", Priority = ThreadPriority.Highest };
            _netThread.Start();
        }
        catch (Exception ex)
        {
            CloseWinDivertHandles();
            Mode = EngineMode.MonitorFallback;
            EngineStatusMessage = $"Monitor Mode — WinDivert error: {ex.Message}";
        }
    }

    private unsafe void SocketCaptureLoop()
    {
        var token = _cts!.Token;
        while (!token.IsCancellationRequested && _socketHandle != WinDivertNative.INVALID_HANDLE_VALUE)
        {
            if (!WinDivertNative.WinDivertRecv(_socketHandle, null, 0, out _, out var addr))
            {
                if (token.IsCancellationRequested) break;
                Thread.Sleep(5);
                continue;
            }

            try
            {
                if (addr.Event is not (WinDivertNative.Event.SocketBind or WinDivertNative.Event.SocketConnect
                    or WinDivertNative.Event.SocketAccept or WinDivertNative.Event.SocketClose))
                    continue;

                int pid = (int)addr.Socket.ProcessId;
                if (pid <= 0) continue;

                var proto = MapProtocolByte(addr.Socket.Protocol);
                var localIp = WinDivertNative.DecodeFlowAddress(addr.Socket.LocalAddr, addr.IPv6);
                var remoteIp = WinDivertNative.DecodeFlowAddress(addr.Socket.RemoteAddr, addr.IPv6);
                int localPort = addr.Socket.LocalPort;
                int remotePort = addr.Socket.RemotePort;

                if (localPort == 0 || remotePort == 0 || remoteIp.Equals(IPAddress.Any) || remoteIp.Equals(IPAddress.IPv6Any)) continue;
                string key = MakeFlowKey(proto, localIp.ToString(), localPort, remoteIp.ToString(), remotePort);
                TrackEndpoint(WinDivertNative.Layer.Socket, key, addr.Socket.EndpointId, pid, addr.Event == WinDivertNative.Event.SocketClose);
            }
            catch { }
        }
    }

    private unsafe void FlowCaptureLoop()
    {
        var token = _cts!.Token;
        while (!token.IsCancellationRequested && _flowHandle != WinDivertNative.INVALID_HANDLE_VALUE)
        {
            if (!WinDivertNative.WinDivertRecv(_flowHandle, null, 0, out _, out var addr))
            {
                if (token.IsCancellationRequested) break;
                Thread.Sleep(5);
                continue;
            }

            try
            {
                if (addr.Event is not (WinDivertNative.Event.FlowEstablished or WinDivertNative.Event.FlowDeleted))
                    continue;

                int pid = (int)addr.Flow.ProcessId;
                if (pid <= 0) continue;

                var proto = MapProtocolByte(addr.Flow.Protocol);
                var localIp = WinDivertNative.DecodeFlowAddress(addr.Flow.LocalAddr, addr.IPv6);
                var remoteIp = WinDivertNative.DecodeFlowAddress(addr.Flow.RemoteAddr, addr.IPv6);
                int localPort = addr.Flow.LocalPort;
                int remotePort = addr.Flow.RemotePort;

                if (localPort == 0 || remotePort == 0 || remoteIp.Equals(IPAddress.Any) || remoteIp.Equals(IPAddress.IPv6Any)) continue;
                string key = MakeFlowKey(proto, localIp.ToString(), localPort, remoteIp.ToString(), remotePort);
                TrackEndpoint(WinDivertNative.Layer.Flow, key, addr.Flow.EndpointId, pid, addr.Event == WinDivertNative.Event.FlowDeleted);
            }
            catch { }
        }
    }

    private static ProtocolType MapProtocolByte(byte p) => p switch
    {
        6 => ProtocolType.TCP,
        17 => ProtocolType.UDP,
        1 => ProtocolType.ICMP,
        58 => ProtocolType.ICMPv6,
        _ => ProtocolType.Other
    };

    private void TrackEndpoint(WinDivertNative.Layer layer, string key, ulong endpoint, int pid, bool closed)
    {
        _owners.Observe(layer, key, endpoint, pid, closed);
        if (!closed && _connections.TryGetValue(key, out var conn))
            ReconcileOwner(conn);
    }

    private void ReconcileOwner(LiveConnectionState conn)
    {
        if (Volatile.Read(ref conn.Pid) > 4) return;
        lock (conn)
        {
            if (conn.Pid > 4) return;
            var owner = _owners.Lookup(conn.Protocol, conn.Key, conn.LocalIp, conn.LocalPort);
            if (owner.AccountingPid > 0 && conn.Pid != owner.AccountingPid)
                AssignOwner(conn, _procResolver.Resolve(owner.AccountingPid));
        }
    }

    private void CreditApp(LiveAppState app, StatsBucketKey bucket, long dl, long ul)
    {
        Interlocked.Add(ref app.PendingDlBytes, dl);
        Interlocked.Add(ref app.PendingUlBytes, ul);
        if (!_config.Settings.StatsEnabled || (dl == 0 && ul == 0)) return;

        var meta = app.Meta;
        string path = string.IsNullOrEmpty(meta.ExePath) ? meta.DisplayName : meta.ExePath;
        lock (_statsLock)
        {
            var key = (app, bucket);
            _appStats.TryGetValue(key, out var pending);
            _appStats[key] = new StatsDelta(bucket.Minute, path, meta.DisplayName, bucket.Zone,
                pending.Download + dl, pending.Upload + ul);
            Interlocked.Add(ref app.UnflushedDbDlBytes, dl);
            Interlocked.Add(ref app.UnflushedDbUlBytes, ul);
        }
    }

    private LiveAppState GetApp(ProcessMetadata meta)
    {
        var app = _apps.GetOrAdd(meta.AppKey, _ => new LiveAppState { AppKey = meta.AppKey, Meta = meta });
        app.Meta = meta;
        app.LastActiveUtc = DateTime.UtcNow;
        lock (app.Pids) app.Pids.Add(meta.Pid);
        return app;
    }

    private void AssignOwner(LiveConnectionState conn, ProcessMetadata meta)
    {
        lock (conn)
        {
            if (conn.Pid == meta.Pid) return;
            var app = GetApp(meta);
            conn.Pid = meta.Pid;
            conn.AppKey = meta.AppKey;
            conn.AppName = meta.DisplayName;
            conn.AppPath = meta.ExePath;
            if (meta.Pid != 0) CreditAwaitingBytes(conn, app);
        }
    }

    // Caller holds the connection lock. Windows can report the PID several UI ticks later.
    private void CreditAwaitingBytes(LiveConnectionState conn, LiveAppState app)
    {
        if (conn.AwaitingOwner == null) return;
        foreach (var (bucket, bytes) in conn.AwaitingOwner)
            CreditApp(app, bucket, bytes.Dl, bytes.Ul);
        conn.AwaitingOwner = null;
    }

    private PacketOwner ResolvePacketOwner(ProtocolType proto, string flowKey, string localIp, int localPort)
    {
        var owner = _owners.Lookup(proto, flowKey, localIp, localPort);
        if (owner.AccountingPid > 0 || proto is not (ProtocolType.TCP or ProtocolType.UDP) || localPort == 0) return owner;
        if (Stopwatch.GetTimestamp() - Volatile.Read(ref _lastFastPidScanTick) >= Stopwatch.Frequency / 6 &&
            System.Threading.Monitor.TryEnter(_ownerScanLock))
        {
            try { RefreshSocketOwners(); }
            catch { }
            finally { System.Threading.Monitor.Exit(_ownerScanLock); }
        }
        return _owners.Lookup(proto, flowKey, localIp, localPort);
    }

    private List<RawConnectionEntry> RefreshSocketOwners()
    {
        var rows = IpHelperNative.GetAllActiveConnections();
        _owners.ReplaceTable(rows);
        Volatile.Write(ref _lastFastPidScanTick, Stopwatch.GetTimestamp());
        return rows;
    }

    private unsafe void NetworkPacketLoop()
    {
        var token = _cts!.Token;
        // 128 KB handles full IPv6 jumbograms and Wi-Fi 6 / NIC RSC coalesced segments (> 65535 bytes)
        byte[] buffer = new byte[131072];

        fixed (byte* pBuf = buffer)
        {
            while (!token.IsCancellationRequested && _netHandle != WinDivertNative.INVALID_HANDLE_VALUE)
            {
                if (!WinDivertNative.WinDivertRecv(_netHandle, pBuf, (uint)buffer.Length, out uint recvLen, out var addr))
                {
                    const int invalidHandle = 6, noData = 232, operationAborted = 995;
                    if (token.IsCancellationRequested || Marshal.GetLastWin32Error() is invalidHandle or noData or operationAborted)
                        break;
                    continue;
                }

                if (recvLen == 0) continue;

                try
                {
                    var parsed = WinDivertNative.ParsePacketHeaders(buffer.AsSpan(0, (int)recvLen));
                    if (!parsed.Valid)
                    {
                        InjectPacket(pBuf, recvLen, ref addr);
                        continue;
                    }

                    bool isOutbound = addr.Outbound;
                    var dir = isOutbound ? TrafficDirection.Outbound : TrafficDirection.Inbound;
                    var localIp = isOutbound ? parsed.SrcIp : parsed.DstIp;
                    int localPort = isOutbound ? parsed.SrcPort : parsed.DstPort;
                    var remoteIp = isOutbound ? parsed.DstIp : parsed.SrcIp;
                    int remotePort = isOutbound ? parsed.DstPort : parsed.SrcPort;

                    string flowKey = MakeFlowKey(parsed.Protocol, localIp.ToString(), localPort, remoteIp.ToString(), remotePort);

                    // Inspect outbound TCP handshake payload for TLS SNI (HTTPS) or HTTP Host header
                    if (isOutbound && parsed.Protocol == ProtocolType.TCP &&
                        parsed.PayloadOffset > 0 && parsed.PayloadOffset < (int)recvLen &&
                        !_flowHostMap.ContainsKey(flowKey))
                    {
                        var extractedHost = WinDivertNative.TryExtractServerHostname(
                            buffer.AsSpan(parsed.PayloadOffset, (int)recvLen - parsed.PayloadOffset));
                        if (!string.IsNullOrEmpty(extractedHost))
                        {
                            _flowHostMap[flowKey] = extractedHost;
                            _ipSniCache[remoteIp.ToString()] = extractedHost;
                        }
                    }
                    var owner = ResolvePacketOwner(parsed.Protocol, flowKey, localIp.ToString(), localPort);
                    int pid = owner.Pid;

                    if (pid == _selfPid ||
                        (_config.Settings.RemoteAdminEnabled &&
                         (localPort == _config.Settings.RemoteAdminPort || remotePort == _config.Settings.RemoteAdminPort)))
                    {
                        InjectPacket(pBuf, recvLen, ref addr);
                        continue;
                    }

                    var meta = _procResolver.Resolve(pid);
                    var trafficMeta = owner.PendingKernel ? _procResolver.Resolve(0) : meta;
                    var zone = FormatHelper.ClassifyIpZone(remoteIp, _config.GetZonesSnapshot(), out string zoneLabel);

                    var ctx = new PacketContext
                    {
                        Pid = pid,
                        AppPath = meta.ExePath,
                        AppName = meta.ProcessName,
                        ServiceName = meta.ServiceName,
                        UserName = meta.UserName,
                        LocalIp = localIp,
                        LocalPort = localPort,
                        RemoteIp = remoteIp,
                        RemotePort = remotePort,
                        Protocol = parsed.Protocol,
                        Direction = dir,
                        Zone = zone,
                        ZoneLabel = zoneLabel,
                        PacketBytes = (int)recvLen
                    };

                    var eval = _ruleEngine.Evaluate(ctx);

                    if (eval.IgnoreTraffic)
                    {
                        InjectPacket(pBuf, recvLen, ref addr);
                        continue;
                    }

                    if (eval.QuotaExceededBlock)
                    {
                        Interlocked.Increment(ref _blockedPackets);
                        RecordTrafficPacket(trafficMeta, flowKey, parsed.Protocol, localIp.ToString(), localPort, remoteIp.ToString(), remotePort, zone, zoneLabel, dir, 0, "Quota Blocked");
                        LogBlockerIfNotThrottled(meta, remoteIp.ToString(), remotePort, localPort, parsed.Protocol, dir, zone, BlockerAction.Deny, eval.QuotaExceededRuleName ?? "Quota Exceeded");
                        continue;
                    }

                    if (eval.BlockerAction == BlockerAction.Deny)
                    {
                        Interlocked.Increment(ref _blockedPackets);
                        RecordTrafficPacket(trafficMeta, flowKey, parsed.Protocol, localIp.ToString(), localPort, remoteIp.ToString(), remotePort, zone, zoneLabel, dir, 0, "Blocked");
                        LogBlockerIfNotThrottled(meta, remoteIp.ToString(), remotePort, localPort, parsed.Protocol, dir, zone, BlockerAction.Deny, eval.MatchedBlockerRuleName ?? "Blocker");
                        continue;
                    }
                    else if (eval.BlockerAction == BlockerAction.Ask)
                    {
                        string askSig = $"{meta.AppKey}|{dir}";
                        if (_sessionAskDecisions.TryGetValue(askSig, out var cachedDecision))
                        {
                            if (cachedDecision == BlockerAction.Deny)
                            {
                                Interlocked.Increment(ref _blockedPackets);
                                RecordTrafficPacket(trafficMeta, flowKey, parsed.Protocol, localIp.ToString(), localPort, remoteIp.ToString(), remotePort, zone, zoneLabel, dir, 0, "Blocked");
                                continue;
                            }
                        }
                        else
                        {
                            TriggerBlockerAsk(askSig, meta, remoteIp.ToString(), remotePort, localPort, parsed.Protocol, dir, zone);
                            Interlocked.Increment(ref _blockedPackets);
                            continue;
                        }
                    }

                    if (eval.EffectiveLimitBytesPerSec.HasValue && eval.EffectiveLimitBytesPerSec.Value > 0)
                    {
                        string bucketKey = $"{eval.MatchedLimitRuleId ?? meta.AppKey}|{dir}";
                        var bucket = _ruleEngine.GetOrCreateBucket(bucketKey, eval.EffectiveLimitBytesPerSec.Value);
                        var (shouldDrop, releaseTick, waitMs) = bucket.ReservePacket((int)recvLen, maxQueueMs: 320);

                        if (shouldDrop || (waitMs > 0 && GetPacingQueueSize() >= 1500))
                        {
                            Interlocked.Increment(ref _throttledPackets);
                            // Packet dropped to trigger TCP congestion slowdown — do not count as delivered bytes
                            RecordTrafficPacket(trafficMeta, flowKey, parsed.Protocol, localIp.ToString(), localPort, remoteIp.ToString(), remotePort, zone, zoneLabel, dir, 0, "Throttled");
                            continue;
                        }

                        if (waitMs > 0)
                        {
                            Interlocked.Increment(ref _throttledPackets);
                            RecordTrafficPacket(trafficMeta, flowKey, parsed.Protocol, localIp.ToString(), localPort, remoteIp.ToString(), remotePort, zone, zoneLabel, dir, (int)recvLen, "Throttled");

                            int prioShiftMs = eval.Priority switch
                            {
                                PriorityLevel.Critical => -6,
                                PriorityLevel.High => -2,
                                PriorityLevel.Low => 8,
                                _ => 0
                            };
                            long finalRelease = releaseTick + (long)(prioShiftMs * (Stopwatch.Frequency / 1000.0));
                            var copy = new byte[recvLen];
                            Buffer.BlockCopy(buffer, 0, copy, 0, (int)recvLen);

                            EnqueuePacedPacket(new PacedPacket
                            {
                                Data = copy,
                                Length = (int)recvLen,
                                Addr = addr,
                                ReleaseTick = finalRelease,
                                Priority = eval.Priority
                            });
                            continue;
                        }

                        RecordTrafficPacket(trafficMeta, flowKey, parsed.Protocol, localIp.ToString(), localPort, remoteIp.ToString(), remotePort, zone, zoneLabel, dir, (int)recvLen, "Throttled");
                        InjectPacket(pBuf, recvLen, ref addr);
                        continue;
                    }

                    RecordTrafficPacket(trafficMeta, flowKey, parsed.Protocol, localIp.ToString(), localPort, remoteIp.ToString(), remotePort, zone, zoneLabel, dir, (int)recvLen, "Allowed");

                    if (_config.Settings.PriorityEnabled && eval.Priority == PriorityLevel.Low && GetPacingQueueSize() > 2)
                    {
                        var copy = new byte[recvLen];
                        Buffer.BlockCopy(buffer, 0, copy, 0, (int)recvLen);
                        EnqueuePacedPacket(new PacedPacket
                        {
                            Data = copy,
                            Length = (int)recvLen,
                            Addr = addr,
                            ReleaseTick = Stopwatch.GetTimestamp() + (long)(8 * (Stopwatch.Frequency / 1000.0)),
                            Priority = eval.Priority
                        });
                        continue;
                    }

                    InjectPacket(pBuf, recvLen, ref addr);
                }
                catch
                {
                    InjectPacket(pBuf, recvLen, ref addr);
                }
            }
        }
    }

    private void EnqueuePacedPacket(PacedPacket pkt)
    {
        lock (_pacingLock)
        {
            _pacingQueue.Enqueue(pkt, (pkt.ReleaseTick, -(int)pkt.Priority));
        }
        _pacingSignal.Set();
    }

    private int GetPacingQueueSize()
    {
        lock (_pacingLock) return _pacingQueue.Count;
    }

    private unsafe void PacingDispatchLoop()
    {
        var token = _cts!.Token;
        while (!token.IsCancellationRequested)
        {
            PacedPacket? ready = null;
            int sleepMs = 20;

            lock (_pacingLock)
            {
                if (_pacingQueue.TryPeek(out var next, out _))
                {
                    long now = Stopwatch.GetTimestamp();
                    if (next.ReleaseTick <= now)
                        ready = _pacingQueue.Dequeue();
                    else
                        sleepMs = Math.Clamp((int)Math.Ceiling((next.ReleaseTick - now) * 1000.0 / Stopwatch.Frequency), 1, 20);
                }
            }

            if (ready != null)
            {
                fixed (byte* pData = ready.Data)
                {
                    var addr = ready.Addr;
                    InjectPacket(pData, (uint)ready.Length, ref addr);
                }
            }
            else
            {
                _pacingSignal.WaitOne(sleepMs);
            }
        }
    }

    private unsafe void InjectPacket(byte* pBuf, uint len, ref WinDivertNative.WINDIVERT_ADDRESS addr)
    {
        if (_netHandle == WinDivertNative.INVALID_HANDLE_VALUE) return;
        lock (_sendLock)
        {
            WinDivertNative.WinDivertSend(_netHandle, pBuf, len, out _, ref addr);
        }
    }

    private void LogBlockerIfNotThrottled(ProcessMetadata meta, string remoteIp, int remotePort, int localPort,
        ProtocolType proto, TrafficDirection dir, NetworkZone zone, BlockerAction action, string ruleName)
    {
        string key = $"{meta.AppKey}|{remoteIp}|{remotePort}|{action}";
        var now = DateTime.UtcNow;
        if (_blockerLogDebounce.TryGetValue(key, out var last) && (now - last).TotalSeconds < 3)
            return;
        _blockerLogDebounce[key] = now;

        var ev = new BlockerEvent
        {
            TimestampUtc = now,
            AppName = meta.DisplayName,
            AppPath = meta.ExePath,
            Pid = meta.Pid,
            RemoteIp = remoteIp,
            RemoteHost = GetCachedHost(remoteIp),
            RemotePort = remotePort,
            LocalPort = localPort,
            Protocol = proto,
            Direction = dir,
            Zone = zone,
            Action = action,
            RuleName = ruleName
        };

        _recentBlockerEvents.Enqueue(ev);
        while (_recentBlockerEvents.Count > 250) _recentBlockerEvents.TryDequeue(out _);

        Task.Run(() =>
        {
            try { _statsDb.RecordBlockerEvent(ev); } catch { }
            BlockerEventLogged?.Invoke(ev);
        });
    }

    private void TriggerBlockerAsk(string askSig, ProcessMetadata meta, string remoteIp, int remotePort, int localPort,
        ProtocolType proto, TrafficDirection dir, NetworkZone zone)
    {
        if (_pendingAsks.ContainsKey(askSig)) return;

        var req = new BlockerAskRequest
        {
            FlowSignature = askSig,
            AppName = meta.DisplayName,
            AppPath = meta.ExePath,
            Publisher = meta.Publisher,
            IsSigned = meta.IsSigned,
            Pid = meta.Pid,
            RemoteIp = remoteIp,
            RemoteHost = GetCachedHost(remoteIp),
            RemotePort = remotePort,
            LocalPort = localPort,
            Protocol = proto,
            Direction = dir,
            Zone = zone,
            TimeoutSeconds = Math.Max(5, _config.Settings.BlockerAskTimeoutSeconds)
        };

        if (!_pendingAsks.TryAdd(askSig, req)) return;
        BlockerAskRequested?.Invoke(req);

        _ = Task.Run(async () =>
        {
            try
            {
                var delay = Task.Delay(TimeSpan.FromSeconds(req.TimeoutSeconds));
                var completed = await Task.WhenAny(req.DecisionSource.Task, delay);

                BlockerAskDecision decision = completed == req.DecisionSource.Task
                    ? await req.DecisionSource.Task
                    : new BlockerAskDecision
                    {
                        Action = _config.Settings.BlockerAskTimeoutDefault,
                        RememberPermanently = false,
                        Direction = dir
                    };

                ApplyAskDecision(req, decision);
            }
            finally
            {
                _pendingAsks.TryRemove(askSig, out _);
            }
        });
    }

    public void ResolveBlockerAsk(BlockerAskRequest request, BlockerAskDecision decision)
    {
        request.DecisionSource.TrySetResult(decision);
    }

    public List<BlockerAskRequest> GetPendingBlockerAsks() => _pendingAsks.Values.ToList();

    public void ResolveBlockerAsk(string requestId, BlockerAskDecision decision)
    {
        var request = _pendingAsks.Values.FirstOrDefault(item => item.RequestId == requestId);
        if (request != null) ResolveBlockerAsk(request, decision);
    }

    private void ApplyAskDecision(BlockerAskRequest req, BlockerAskDecision decision)
    {
        _sessionAskDecisions[req.FlowSignature] = decision.Action;
        if (decision.RememberPermanently)
        {
            _config.AddOrUpdateRule(new TrafficRule
            {
                Name = $"{decision.Action} {req.AppName}",
                IsEnabled = true,
                RuleType = RuleType.Blocker,
                BlockerAction = decision.Action,
                Direction = decision.Direction,
                AppPath = string.IsNullOrEmpty(req.AppPath) ? null : req.AppPath,
                AppName = req.AppName,
                RemoteIp = decision.Scope == AskScope.ApplicationAndRemoteIp ? req.RemoteIp : null,
                RemotePort = decision.Scope == AskScope.ApplicationAndRemotePort ? req.RemotePort : null,
                Zone = NetworkZone.Any
            });
        }

        LogBlockerIfNotThrottled(
            new ProcessMetadata { Pid = req.Pid, DisplayName = req.AppName, ExePath = req.AppPath },
            req.RemoteIp, req.RemotePort, req.LocalPort, req.Protocol, req.Direction, req.Zone,
            decision.Action, decision.RememberPermanently ? "User Ask (Saved Rule)" : "User Ask (Session)");
    }

    internal void RecordTrafficPacket(ProcessMetadata meta, string flowKey, ProtocolType proto,
        string localIp, int localPort, string remoteIp, int remotePort,
        NetworkZone zone, string zoneLabel, TrafficDirection dir, int bytes, string fwState, DateTime? capturedUtc = null)
    {
        var now = DateTime.UtcNow;
        var bucket = new StatsBucketKey(MinuteEpoch(capturedUtc ?? now), zoneLabel);
        var conn = _connections.GetOrAdd(flowKey, _ =>
        {
            return new LiveConnectionState
            {
                Key = flowKey,
                Pid = meta.Pid,
                AppKey = meta.AppKey,
                AppName = meta.DisplayName,
                AppPath = meta.ExePath,
                Protocol = proto,
                LocalIp = localIp,
                LocalPort = localPort,
                RemoteIp = remoteIp,
                RemotePort = remotePort,
                TcpState = proto == ProtocolType.TCP ? "ESTABLISHED" : proto.ToString(),
                Zone = zone,
                ZoneLabel = zoneLabel
            };
        });

        lock (conn)
        {
            // A socket event or table refresh can arrive between rule evaluation and accounting.
            if (meta.Pid is 0 or 4)
            {
                var current = _owners.Lookup(proto, flowKey, localIp, localPort);
                if ((current.AccountingPid > 0 || current.PendingKernel) && current.AccountingPid != meta.Pid)
                    meta = _procResolver.Resolve(current.AccountingPid);
            }
            if (conn.Pid != meta.Pid) AssignOwner(conn, meta);
            var app = GetApp(meta);
            conn.LastSeenUtc = app.LastActiveUtc = now;
            conn.FirewallState = fwState;
            if (zone == NetworkZone.Internet || app.PrimaryZone == NetworkZone.Loopback)
            {
                app.PrimaryZone = zone;
                app.PrimaryZoneLabel = zoneLabel;
            }
            long dl = dir == TrafficDirection.Inbound ? bytes : 0;
            long ul = dir == TrafficDirection.Outbound ? bytes : 0;
            if (conn.Pid != 0)
            {
                CreditApp(app, bucket, dl, ul);
            }
            else if (bytes > 0)
            {
                conn.AwaitingOwner ??= new();
                conn.AwaitingOwner.TryGetValue(bucket, out var pending);
                conn.AwaitingOwner[bucket] = (pending.Dl + dl, pending.Ul + ul);
            }
            Interlocked.Add(ref conn.PendingDlBytes, dl);
            Interlocked.Add(ref conn.PendingUlBytes, ul);
        }

        if (bytes > 0 && _config.Settings.StatsEnabled)
        {
            RecordWebsiteTraffic(flowKey, remoteIp, bucket,
                dir == TrafficDirection.Inbound ? bytes : 0,
                dir == TrafficDirection.Outbound ? bytes : 0);
        }

        if (_config.Settings.ResolveHostnames && zone != NetworkZone.Loopback)
            QueueReverseDns(remoteIp);
    }

    internal void ScanIpHelperConnections()
    {
        try
        {
            List<RawConnectionEntry> rawList;
            lock (_ownerScanLock) rawList = RefreshSocketOwners();
            var zones = _config.GetZonesSnapshot();
            var now = DateTime.UtcNow;

            foreach (var raw in rawList)
            {
                string localIpStr = raw.LocalIp.ToString();
                string remoteIpStr = raw.RemoteIp.ToString();
                string flowKey = MakeFlowKey(raw.Protocol, localIpStr, raw.LocalPort, remoteIpStr, raw.RemotePort);

                bool isUnboundUdp = raw.Protocol == ProtocolType.UDP && raw.RemotePort == 0 &&
                                    (raw.RemoteIp.Equals(IPAddress.Any) || raw.RemoteIp.Equals(IPAddress.IPv6Any));

                if (raw.Pid <= 0) continue;
                var meta = _procResolver.Resolve(raw.Pid);
                var zone = FormatHelper.ClassifyIpZone(raw.RemoteIp, zones, out string zoneLabel);

                GetApp(meta);

                if (isUnboundUdp) continue;

                var conn = _connections.GetOrAdd(flowKey, _ => new LiveConnectionState
                {
                    Key = flowKey,
                    Pid = raw.Pid,
                    AppKey = meta.AppKey,
                    AppName = meta.DisplayName,
                    AppPath = meta.ExePath,
                    Protocol = raw.Protocol,
                    LocalIp = localIpStr,
                    LocalPort = raw.LocalPort,
                    RemoteIp = remoteIpStr,
                    RemotePort = raw.RemotePort,
                    Zone = zone,
                    ZoneLabel = zoneLabel
                });

                ReconcileOwner(conn);

                conn.TcpState = raw.State;
                conn.LastSeenUtc = now;
                if (_config.Settings.ResolveHostnames && zone != NetworkZone.Loopback)
                    QueueReverseDns(remoteIpStr);
            }
        }
        catch { }
    }

    private (long DeltaRx, long DeltaTx) SampleSystemNicDelta()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                var stats = nic.GetIPStatistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }
        }
        catch { return (0, 0); }

        if (_prevNicRxBytes < 0)
        {
            _prevNicRxBytes = rx;
            _prevNicTxBytes = tx;
            return (0, 0);
        }

        long dRx = Math.Max(0, rx - _prevNicRxBytes);
        long dTx = Math.Max(0, tx - _prevNicTxBytes);
        _prevNicRxBytes = rx;
        _prevNicTxBytes = tx;
        return (dRx, dTx);
    }

    private async Task AggregatorLoopAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                int intervalMs = Math.Clamp(_config.Settings.RefreshIntervalMs, 500, 5000);
                await Task.Delay(intervalMs, ct);

                double elapsedSec = Math.Max(0.25, sw.Elapsed.TotalSeconds);
                sw.Restart();
                _tickCount++;

                ScanIpHelperConnections();
                var snapshot = BuildSnapshotAndTick(elapsedSec);
                LatestSnapshot = snapshot;
                SnapshotUpdated?.Invoke(snapshot);

                if (_tickCount % 10 == 0)
                    FlushStatsAndHistoryToDatabase();
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    internal SystemActivitySnapshot BuildSnapshotAndTick(double elapsedSec)
    {
        var now = DateTime.UtcNow;
        var rules = _config.GetRulesSnapshot();
        var activeRules = rules.Where(r => r.IsCurrentlyScheduledActive).ToList();

        double fallbackGlobalDl = 0, fallbackGlobalUl = 0;
        if (Mode != EngineMode.WinDivertKernel)
        {
            var (dRx, dTx) = SampleSystemNicDelta();
            fallbackGlobalDl = dRx / elapsedSec;
            fallbackGlobalUl = dTx / elapsedSec;
            Interlocked.Add(ref _sessionGlobalDl, dRx);
            Interlocked.Add(ref _sessionGlobalUl, dTx);
        }

        var connsByApp = new Dictionary<string, List<ConnectionSnapshot>>(StringComparer.OrdinalIgnoreCase);
        long kernelDl = 0, kernelUl = 0;
        foreach (var kv in _connections)
        {
            var c = kv.Value;
            long dl = Interlocked.Exchange(ref c.PendingDlBytes, 0);
            long ul = Interlocked.Exchange(ref c.PendingUlBytes, 0);
            kernelDl += dl;
            kernelUl += ul;
            if (c.Pid is 0 or 4)
            {
                ReconcileOwner(c);
                if (c.Pid == 0 && (now - c.FirstSeenUtc).TotalSeconds > 12) FlushUnattributed(c);
            }
            c.TotalDlBytes += dl;
            c.TotalUlBytes += ul;
            c.DlRate = c.DlWindow.AddSampleAndGetRate(dl, elapsedSec);
            c.UlRate = c.UlWindow.AddSampleAndGetRate(ul, elapsedSec);

            if ((now - c.LastSeenUtc).TotalSeconds > 12)
            {
                if (_connections.TryRemove(kv.Key, out var removed))
                {
                    FlushUnattributed(removed);
                    _flowHostMap.TryRemove(kv.Key, out _);
                    if (_config.Settings.ConnectionHistoryEnabled)
                    {
                        _pendingHistoryRecords.Enqueue(new ConnectionHistoryRecord
                        {
                            StartTimeUtc = removed.FirstSeenUtc,
                            EndTimeUtc = removed.LastSeenUtc,
                            AppPath = removed.AppPath,
                            AppName = removed.AppName,
                            Protocol = removed.Protocol.ToString(),
                            LocalIp = removed.LocalIp,
                            LocalPort = removed.LocalPort,
                            RemoteIp = removed.RemoteIp,
                            RemoteHost = ResolveBestHostname(removed.Key, removed.RemoteIp),
                            RemotePort = removed.RemotePort,
                            Zone = removed.ZoneLabel,
                            DownloadBytes = removed.TotalDlBytes,
                            UploadBytes = removed.TotalUlBytes,
                            Action = removed.FirewallState
                        });
                    }
                }
                continue;
            }

            if (!connsByApp.TryGetValue(c.AppKey, out var list))
            {
                list = new List<ConnectionSnapshot>();
                connsByApp[c.AppKey] = list;
            }

            var connDlRule = rules.FirstOrDefault(r => r.RuleType == RuleType.Limit && r.Direction == TrafficDirection.Inbound &&
                !string.IsNullOrEmpty(r.RemoteIp) && r.RemoteIp == c.RemoteIp && MatchesAppTarget(r, c.AppPath, c.AppName));
            var connUlRule = rules.FirstOrDefault(r => r.RuleType == RuleType.Limit && r.Direction == TrafficDirection.Outbound &&
                !string.IsNullOrEmpty(r.RemoteIp) && r.RemoteIp == c.RemoteIp && MatchesAppTarget(r, c.AppPath, c.AppName));
            var connBlockRule = rules.FirstOrDefault(r => r.RuleType == RuleType.Blocker && r.IsEnabled && r.BlockerAction == BlockerAction.Deny &&
                !string.IsNullOrEmpty(r.RemoteIp) && r.RemoteIp == c.RemoteIp && MatchesAppTarget(r, c.AppPath, c.AppName));

            list.Add(new ConnectionSnapshot
            {
                Key = c.Key,
                Pid = c.Pid,
                AppKey = c.AppKey,
                AppName = c.AppName,
                AppPath = c.AppPath,
                Protocol = c.Protocol,
                LocalIp = c.LocalIp,
                LocalPort = c.LocalPort,
                RemoteIp = c.RemoteIp,
                RemoteHost = ResolveBestHostname(c.Key, c.RemoteIp),
                RemotePort = c.RemotePort,
                State = c.TcpState,
                Zone = c.Zone,
                ZoneLabel = c.ZoneLabel,
                DownloadBytesPerSec = c.DlRate,
                UploadBytesPerSec = c.UlRate,
                TotalDownloadBytes = c.TotalDlBytes,
                TotalUploadBytes = c.TotalUlBytes,
                FirewallState = c.FirewallState,
                FirstSeen = c.FirstSeenUtc,
                LastSeen = c.LastSeenUtc,
                HasDownloadLimit = connDlRule?.IsEnabled == true,
                DownloadLimitBps = connDlRule?.LimitBytesPerSec ?? 0,
                HasUploadLimit = connUlRule?.IsEnabled == true,
                UploadLimitBps = connUlRule?.LimitBytesPerSec ?? 0,
                IsBlocked = connBlockRule != null || c.FirewallState == "Blocked"
            });
        }

        if (_config.Settings.ShowOfflineApps)
        {
            foreach (var r in rules.Where(r => !string.IsNullOrWhiteSpace(r.AppPath)))
            {
                string ak = r.AppPath!.ToLowerInvariant();
                _apps.TryAdd(ak, new LiveAppState
                {
                    AppKey = ak,
                    Meta = new ProcessMetadata
                    {
                        Pid = 0,
                        ProcessName = Path.GetFileNameWithoutExtension(r.AppPath),
                        DisplayName = string.IsNullOrWhiteSpace(r.AppName) ? Path.GetFileNameWithoutExtension(r.AppPath) : r.AppName,
                        ExePath = r.AppPath
                    },
                    LastActiveUtc = DateTime.MinValue
                });
            }
        }

        double totalDl = 0, totalUl = 0;
        long todayGrandDl = 0, todayGrandUl = 0;
        var appSnapshots = new List<AppActivitySnapshot>();
        var quotaStatuses = _ruleEngine.GetAllQuotaStatuses();

        foreach (var kv in _apps)
        {
            var a = kv.Value;
            long dl = Interlocked.Exchange(ref a.PendingDlBytes, 0);
            long ul = Interlocked.Exchange(ref a.PendingUlBytes, 0);
            a.SessionDlBytes += dl;
            a.SessionUlBytes += ul;
            a.DlRate = a.DlWindow.AddSampleAndGetRate(dl, elapsedSec);
            a.UlRate = a.UlWindow.AddSampleAndGetRate(ul, elapsedSec);

            a.DlHistory[a.HistoryIdx] = a.DlRate;
            a.UlHistory[a.HistoryIdx] = a.UlRate;
            a.HistoryIdx = (a.HistoryIdx + 1) % HistorySamples;

            connsByApp.TryGetValue(a.AppKey, out var appConns);
            appConns ??= new List<ConnectionSnapshot>();
            bool isOnline = appConns.Count > 0 || (now - a.LastActiveUtc).TotalSeconds < 15;

            if (!isOnline && !_config.Settings.ShowOfflineApps)
                continue;

            var appRules = rules.Where(r => !r.IsGlobalComputerRule && string.IsNullOrEmpty(r.RemoteIp) && MatchesAppTarget(r, a.Meta.ExePath, a.Meta.ProcessName)).ToList();
            var dlRule = appRules.FirstOrDefault(r => r.RuleType == RuleType.Limit && r.Direction is TrafficDirection.Inbound or TrafficDirection.Both);
            var ulRule = appRules.FirstOrDefault(r => r.RuleType == RuleType.Limit && r.Direction is TrafficDirection.Outbound or TrafficDirection.Both);
            var prioRule = appRules.FirstOrDefault(r => r.RuleType == RuleType.Priority);
            var blockRule = appRules.FirstOrDefault(r => r.RuleType == RuleType.Blocker);
            var quotaRule = appRules.FirstOrDefault(r => r.RuleType == RuleType.Quota);
            var qStatus = quotaRule != null ? quotaStatuses.FirstOrDefault(q => q.RuleId == quotaRule.Id) : null;

            string dbKey = string.IsNullOrEmpty(a.Meta.ExePath) ? a.Meta.DisplayName : a.Meta.ExePath;
            _todayTotalsCache.TryGetValue(dbKey, out var dbToday);
            long appTodayDl = dbToday.Dl + Interlocked.Read(ref a.UnflushedDbDlBytes);
            long appTodayUl = dbToday.Ul + Interlocked.Read(ref a.UnflushedDbUlBytes);
            todayGrandDl += appTodayDl;
            todayGrandUl += appTodayUl;

            List<int> pidsCopy;
            lock (a.Pids) pidsCopy = a.Pids.ToList();

            appSnapshots.Add(new AppActivitySnapshot
            {
                AppKey = a.AppKey,
                PrimaryPid = a.Meta.Pid,
                Pids = pidsCopy,
                ProcessName = a.Meta.ProcessName,
                DisplayName = a.Meta.DisplayName,
                ExePath = a.Meta.ExePath,
                ServiceName = a.Meta.ServiceName,
                Publisher = a.Meta.Publisher,
                FileVersion = a.Meta.FileVersion,
                IsSigned = a.Meta.IsSigned,
                UserName = a.Meta.UserName,
                IsOnline = isOnline,
                DownloadBytesPerSec = a.DlRate,
                UploadBytesPerSec = a.UlRate,
                SessionDownloadBytes = a.SessionDlBytes,
                SessionUploadBytes = a.SessionUlBytes,
                TodayDownloadBytes = appTodayDl,
                TodayUploadBytes = appTodayUl,
                DownloadLimitEnabled = dlRule?.IsEnabled == true,
                DownloadLimitBps = dlRule?.LimitBytesPerSec ?? 0,
                UploadLimitEnabled = ulRule?.IsEnabled == true,
                UploadLimitBps = ulRule?.LimitBytesPerSec ?? 0,
                PriorityEnabled = prioRule?.IsEnabled == true,
                PriorityLevel = prioRule?.PriorityLevel ?? PriorityLevel.Normal,
                BlockerEnabled = blockRule?.IsEnabled == true,
                BlockerAction = blockRule?.BlockerAction,
                HasQuota = quotaRule?.IsEnabled == true,
                QuotaPercent = qStatus?.Percent ?? 0,
                ActiveRuleCount = appRules.Count(r => r.IsEnabled),
                PrimaryZone = appConns.Any(c => c.Zone == NetworkZone.Internet) ? NetworkZone.Internet : a.PrimaryZone,
                Connections = appConns.OrderByDescending(c => c.DownloadBytesPerSec + c.UploadBytesPerSec).ThenBy(c => c.RemoteIp).ToList(),
                RecentDlHistory = CopyRingOrdered(a.DlHistory, a.HistoryIdx),
                RecentUlHistory = CopyRingOrdered(a.UlHistory, a.HistoryIdx)
            });
        }

        if (Mode == EngineMode.WinDivertKernel)
        {
            Interlocked.Add(ref _sessionGlobalDl, kernelDl);
            Interlocked.Add(ref _sessionGlobalUl, kernelUl);
            totalDl = _kernelDlWindow.AddSampleAndGetRate(kernelDl, elapsedSec);
            totalUl = _kernelUlWindow.AddSampleAndGetRate(kernelUl, elapsedSec);
        }
        else
        {
            totalDl = fallbackGlobalDl;
            totalUl = fallbackGlobalUl;
        }

        _globalDlHistory[_globalHistoryIdx] = totalDl;
        _globalUlHistory[_globalHistoryIdx] = totalUl;
        _globalHistoryIdx = (_globalHistoryIdx + 1) % HistorySamples;

        var globalDlRule = rules.FirstOrDefault(r => r.IsGlobalComputerRule && r.RuleType == RuleType.Limit && r.Direction is TrafficDirection.Inbound or TrafficDirection.Both);
        var globalUlRule = rules.FirstOrDefault(r => r.IsGlobalComputerRule && r.RuleType == RuleType.Limit && r.Direction is TrafficDirection.Outbound or TrafficDirection.Both);

        return new SystemActivitySnapshot
        {
            TimestampUtc = now,
            MachineName = Environment.MachineName,
            EngineMode = Mode,
            EngineStatusMessage = EngineStatusMessage,
            IsElevated = IsElevated,
            TotalDownloadBytesPerSec = totalDl,
            TotalUploadBytesPerSec = totalUl,
            SessionTotalDownloadBytes = Interlocked.Read(ref _sessionGlobalDl),
            SessionTotalUploadBytes = Interlocked.Read(ref _sessionGlobalUl),
            TodayTotalDownloadBytes = todayGrandDl,
            TodayTotalUploadBytes = todayGrandUl,
            GlobalDlLimitEnabled = globalDlRule?.IsEnabled == true,
            GlobalDlLimitBps = globalDlRule?.LimitBytesPerSec ?? 0,
            GlobalUlLimitEnabled = globalUlRule?.IsEnabled == true,
            GlobalUlLimitBps = globalUlRule?.LimitBytesPerSec ?? 0,
            TotalConnections = appSnapshots.Sum(a => a.Connections.Count),
            ActiveRulesCount = activeRules.Count,
            BlockedPacketsCount = Interlocked.Read(ref _blockedPackets),
            ThrottledPacketsCount = Interlocked.Read(ref _throttledPackets),
            GlobalDlHistory = CopyRingOrdered(_globalDlHistory, _globalHistoryIdx),
            GlobalUlHistory = CopyRingOrdered(_globalUlHistory, _globalHistoryIdx),
            Apps = appSnapshots.OrderByDescending(a => a.DownloadBytesPerSec + a.UploadBytesPerSec)
                               .ThenByDescending(a => a.Connections.Count)
                               .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                               .ToList()
        };
    }

    public void FlushStatsAndHistoryToDatabase()
    {
        lock (_flushLock)
        {
            try
            {
                FlushTrafficStats();
                if (_config.Settings.ConnectionHistoryEnabled && !_pendingHistoryRecords.IsEmpty)
                {
                    var batch = new List<ConnectionHistoryRecord>();
                    while (batch.Count < 200 && _pendingHistoryRecords.TryDequeue(out var rec))
                        batch.Add(rec);
                    if (batch.Count > 0)
                        _statsDb.RecordConnectionHistory(batch);
                }
                _ruleEngine.FlushQuotasToDatabase();
            }
            catch { }
        }
    }

    private void FlushTrafficStats()
    {
        KeyValuePair<(LiveAppState App, StatsBucketKey Bucket), StatsDelta>[] apps;
        KeyValuePair<(string Host, StatsBucketKey Bucket), StatsDelta>[] websites;
        lock (_statsLock)
        {
            if (_appStats.Count == 0 && _websiteStats.Count == 0) return;
            apps = _appStats.ToArray();
            websites = _websiteStats.ToArray();
        }

        _statsDb.RecordStatsBatch(apps.Select(a => a.Value), websites.Select(w => w.Value));

        // Keep traffic received during the write, and leave the whole batch pending if the transaction fails.
        lock (_statsLock)
        {
            SubtractSavedStats(_appStats, apps);
            SubtractSavedStats(_websiteStats, websites);
            foreach (var (key, delta) in apps)
            {
                Interlocked.Add(ref key.App.UnflushedDbDlBytes, -delta.Download);
                Interlocked.Add(ref key.App.UnflushedDbUlBytes, -delta.Upload);
            }
        }
        if (apps.Length > 0) _todayTotalsCache = _statsDb.GetTodayTotalsByApp();
    }

    private static void SubtractSavedStats<TKey>(Dictionary<TKey, StatsDelta> pending,
        IEnumerable<KeyValuePair<TKey, StatsDelta>> saved) where TKey : notnull
    {
        foreach (var (key, delta) in saved)
        {
            var remaining = pending[key];
            long dl = remaining.Download - delta.Download;
            long ul = remaining.Upload - delta.Upload;
            if (dl == 0 && ul == 0)
                pending.Remove(key);
            else
                pending[key] = remaining with { Download = dl, Upload = ul };
        }
    }

    public void SetAppLimit(string appPath, string appName, TrafficDirection direction, bool enabled, long limitBytesPerSec)
    {
        var rules = _config.GetRulesSnapshot();
        var existing = rules.FirstOrDefault(r => !r.IsGlobalComputerRule && r.RuleType == RuleType.Limit &&
            r.Direction == direction && string.IsNullOrEmpty(r.RemoteIp) && MatchesAppTarget(r, appPath, appName));

        if (existing != null)
        {
            existing.IsEnabled = enabled;
            if (limitBytesPerSec > 0) existing.LimitBytesPerSec = limitBytesPerSec;
            _config.AddOrUpdateRule(existing);
        }
        else if (enabled || limitBytesPerSec > 0)
        {
            _config.AddOrUpdateRule(new TrafficRule
            {
                Name = $"{(direction == TrafficDirection.Inbound ? "DL" : "UL")} Limit - {appName}",
                IsEnabled = enabled,
                RuleType = RuleType.Limit,
                Direction = direction,
                AppPath = string.IsNullOrWhiteSpace(appPath) ? null : appPath,
                AppName = appName,
                LimitBytesPerSec = limitBytesPerSec > 0 ? limitBytesPerSec : 512 * 1024
            });
        }
    }

    public void SetGlobalLimit(TrafficDirection direction, bool enabled, long limitBytesPerSec)
    {
        var existing = _config.GetRulesSnapshot().FirstOrDefault(r => r.IsGlobalComputerRule &&
            r.RuleType == RuleType.Limit && r.Direction == direction);

        if (existing != null)
        {
            existing.IsEnabled = enabled;
            if (limitBytesPerSec > 0) existing.LimitBytesPerSec = limitBytesPerSec;
            _config.AddOrUpdateRule(existing);
        }
        else
        {
            _config.AddOrUpdateRule(new TrafficRule
            {
                Name = $"Global {(direction == TrafficDirection.Inbound ? "Download" : "Upload")} Limit",
                IsGlobalComputerRule = true,
                IsEnabled = enabled,
                RuleType = RuleType.Limit,
                Direction = direction,
                LimitBytesPerSec = limitBytesPerSec > 0 ? limitBytesPerSec : 1024 * 1024
            });
        }
    }

    public void SetAppPriority(string appPath, string appName, bool enabled, PriorityLevel level)
    {
        var existing = _config.GetRulesSnapshot().FirstOrDefault(r => !r.IsGlobalComputerRule &&
            r.RuleType == RuleType.Priority && string.IsNullOrEmpty(r.RemoteIp) && MatchesAppTarget(r, appPath, appName));

        if (existing != null)
        {
            existing.IsEnabled = enabled;
            existing.PriorityLevel = level;
            _config.AddOrUpdateRule(existing);
        }
        else
        {
            _config.AddOrUpdateRule(new TrafficRule
            {
                Name = $"Priority ({level}) - {appName}",
                IsEnabled = enabled,
                RuleType = RuleType.Priority,
                Direction = TrafficDirection.Both,
                AppPath = string.IsNullOrWhiteSpace(appPath) ? null : appPath,
                AppName = appName,
                PriorityLevel = level
            });
        }
    }

    public void SetAppBlocker(string appPath, string appName, bool enabled, BlockerAction action)
    {
        var existing = _config.GetRulesSnapshot().FirstOrDefault(r => !r.IsGlobalComputerRule &&
            r.RuleType == RuleType.Blocker && string.IsNullOrEmpty(r.RemoteIp) && MatchesAppTarget(r, appPath, appName));

        if (existing != null)
        {
            existing.IsEnabled = enabled;
            existing.BlockerAction = action;
            existing.Name = $"Blocker ({action}) - {appName}";
            _config.AddOrUpdateRule(existing);
        }
        else if (enabled)
        {
            _config.AddOrUpdateRule(new TrafficRule
            {
                Name = $"Blocker ({action}) - {appName}",
                IsEnabled = true,
                RuleType = RuleType.Blocker,
                Direction = TrafficDirection.Both,
                AppPath = string.IsNullOrWhiteSpace(appPath) ? null : appPath,
                AppName = appName,
                BlockerAction = action
            });
        }

        if (_config.Settings.SyncWindowsFirewall)
            Task.Run(() => WindowsFirewallSync.SyncBlockerRules(_config.GetRulesSnapshot()));
    }

    public void SetConnectionRule(string appPath, string appName, string remoteIp, int? remotePort, RuleType type, TrafficDirection dir, bool enabled, long limitBps = 256 * 1024, BlockerAction blockAction = BlockerAction.Deny)
    {
        var existing = _config.GetRulesSnapshot().FirstOrDefault(r => r.RuleType == type && r.Direction == dir &&
            r.RemoteIp == remoteIp && MatchesAppTarget(r, appPath, appName));

        if (existing != null)
        {
            existing.IsEnabled = enabled;
            if (type == RuleType.Limit && limitBps > 0) existing.LimitBytesPerSec = limitBps;
            if (type == RuleType.Blocker) existing.BlockerAction = blockAction;
            _config.AddOrUpdateRule(existing);
        }
        else
        {
            _config.AddOrUpdateRule(new TrafficRule
            {
                Name = $"{type} {appName} -> {remoteIp}",
                IsEnabled = enabled,
                RuleType = type,
                Direction = dir,
                AppPath = string.IsNullOrWhiteSpace(appPath) ? null : appPath,
                AppName = appName,
                RemoteIp = remoteIp,
                RemotePort = remotePort,
                LimitBytesPerSec = limitBps,
                BlockerAction = blockAction
            });
        }
    }

    public List<BlockerEvent> GetRecentBlockerEvents() => _recentBlockerEvents.Reverse().ToList();

    private static bool MatchesAppTarget(TrafficRule r, string? appPath, string? appName)
    {
        if (!string.IsNullOrWhiteSpace(r.AppPath) && !string.IsNullOrWhiteSpace(appPath))
            return string.Equals(r.AppPath, appPath, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(r.AppName) && !string.IsNullOrWhiteSpace(appName))
            return string.Equals(r.AppName, appName, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    private string ResolveBestHostname(string flowKey, string ip)
    {
        if (!string.IsNullOrEmpty(flowKey) && _flowHostMap.TryGetValue(flowKey, out var sniHost) && !string.IsNullOrEmpty(sniHost))
            return sniHost;
        if (!string.IsNullOrEmpty(ip) && _ipSniCache.TryGetValue(ip, out var cachedSni) && !string.IsNullOrEmpty(cachedSni))
            return cachedSni;
        return GetCachedHost(ip);
    }

    private void RecordWebsiteTraffic(string flowKey, string remoteIp, StatsBucketKey bucket, long dlBytes, long ulBytes)
    {
        if (dlBytes <= 0 && ulBytes <= 0) return;
        if (string.IsNullOrWhiteSpace(remoteIp) || remoteIp is "0.0.0.0" or "::" or "127.0.0.1" or "::1") return;

        string bestHost = ResolveBestHostname(flowKey, remoteIp);
        string display = !string.IsNullOrWhiteSpace(bestHost) ? CollapseToReadableWebsite(bestHost) : remoteIp;
        string key = display.ToLowerInvariant();

        lock (_statsLock)
        {
            var id = (key, bucket);
            _websiteStats.TryGetValue(id, out var pending);
            _websiteStats[id] = new StatsDelta(bucket.Minute, key, display, bucket.Zone,
                pending.Download + dlBytes, pending.Upload + ulBytes, remoteIp);
        }
    }

    private static string CollapseToReadableWebsite(string host)
    {
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        return host;
    }

    private string GetCachedHost(string ip)
    {
        if (string.IsNullOrEmpty(ip)) return "";
        return _dnsCache.TryGetValue(ip, out var host) ? host : "";
    }

    private void QueueReverseDns(string ip)
    {
        if (string.IsNullOrEmpty(ip) || ip is "0.0.0.0" or "::" or "127.0.0.1" or "::1") return;
        if (_dnsCache.ContainsKey(ip) || !_dnsPending.TryAdd(ip, true)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var task = Dns.GetHostEntryAsync(ip);
                if (await Task.WhenAny(task, Task.Delay(2500)) == task && !task.IsFaulted)
                    _dnsCache[ip] = task.Result.HostName;
                else
                    _dnsCache[ip] = "";
            }
            catch { _dnsCache[ip] = ""; }
            finally { _dnsPending.TryRemove(ip, out _); }
        });
    }

    private static double[] CopyRingOrdered(double[] ring, int headIdx)
    {
        var arr = new double[ring.Length];
        for (int i = 0; i < ring.Length; i++)
            arr[i] = ring[(headIdx + i) % ring.Length];
        return arr;
    }

    internal static string MakeFlowKey(ProtocolType proto, string localIp, int localPort, string remoteIp, int remotePort)
        => $"{(int)proto}|{localIp}|{localPort}|{remoteIp}|{remotePort}";

    private void CloseWinDivertHandles()
    {
        if (_netHandle != WinDivertNative.INVALID_HANDLE_VALUE)
        {
            try { WinDivertNative.WinDivertShutdown(_netHandle, WinDivertNative.ShutdownHow.Both); } catch { }
            try { WinDivertNative.WinDivertClose(_netHandle); } catch { }
            _netHandle = WinDivertNative.INVALID_HANDLE_VALUE;
        }
        if (_flowHandle != WinDivertNative.INVALID_HANDLE_VALUE)
        {
            try { WinDivertNative.WinDivertShutdown(_flowHandle, WinDivertNative.ShutdownHow.Both); } catch { }
            try { WinDivertNative.WinDivertClose(_flowHandle); } catch { }
            _flowHandle = WinDivertNative.INVALID_HANDLE_VALUE;
        }
        if (_socketHandle != WinDivertNative.INVALID_HANDLE_VALUE)
        {
            try { WinDivertNative.WinDivertShutdown(_socketHandle, WinDivertNative.ShutdownHow.Both); } catch { }
            try { WinDivertNative.WinDivertClose(_socketHandle); } catch { }
            _socketHandle = WinDivertNative.INVALID_HANDLE_VALUE;
        }
    }

    private void FlushUnattributed(LiveConnectionState conn)
    {
        lock (conn)
        {
            if (conn.Pid == 0 && _apps.TryGetValue(conn.AppKey, out var unknown))
                CreditAwaitingBytes(conn, unknown);
        }
    }

    public void Stop()
    {
        if (_cts == null) return;
        try { _cts.Cancel(); } catch { }
        _pacingSignal.Set();
        CloseWinDivertHandles();
        try { _aggregatorTask?.Wait(1500); } catch { }
        _netThread?.Join(1500);
        foreach (var conn in _connections.Values) FlushUnattributed(conn);
        FlushStatsAndHistoryToDatabase();
        _cts.Dispose();
        _cts = null;
        Mode = EngineMode.Stopped;
        ReleaseCaptureInstance();
    }

    private void ReleaseCaptureInstance()
    {
        _captureInstance?.Dispose();
        _captureInstance = null;
    }

    public void Dispose()
    {
        Stop();
        _pacingSignal.Dispose();
    }
}
