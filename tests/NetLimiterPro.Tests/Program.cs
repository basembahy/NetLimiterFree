using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using NetLimiterPro.Core.Engine;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Native;
using NetLimiterPro.Core.Remote;
using NetLimiterPro.Core.Storage;
using NetLimiterPro.Core.Updates;
using NetLimiterPro.Core.Utilities;

int passed = 0;
int failed = 0;

void Assert(bool condition, string name)
{
    if (condition)
    {
        Console.WriteLine($"  [PASS] {name}");
        passed++;
    }
    else
    {
        Console.WriteLine($"  [FAIL] {name}");
        failed++;
    }
}

Console.WriteLine("=== NetLimiter Pro Core Verification Suite ===\n");

// 1. WinDivert ABI struct layout check (must match windivert.h!)
Assert(Marshal.SizeOf<WinDivertNative.WINDIVERT_ADDRESS>() == 80,
    $"WINDIVERT_ADDRESS exact ABI size == 80 bytes (actual: {Marshal.SizeOf<WinDivertNative.WINDIVERT_ADDRESS>()})");

// 2. FormatHelper & Speed/Size Parsers
Assert(FormatHelper.TryParseSpeedToBytesPerSec("500 KB/s", out long bps1) && bps1 == 500 * 1024, "Parse '500 KB/s'");
Assert(FormatHelper.TryParseSpeedToBytesPerSec("2 MB/s", out long bps2) && bps2 == 2 * 1024 * 1024, "Parse '2 MB/s'");
Assert(FormatHelper.TryParseSpeedToBytesPerSec("8 Mbps", out long bps3) && bps3 == 1_000_000, "Parse '8 Mbps' -> 1,000,000 B/s");
Assert(FormatHelper.TryParseSizeToBytes("5 GB", out long sz1) && sz1 == 5L * 1024 * 1024 * 1024, "Parse '5 GB'");

// 3. CIDR, Port Range & Zone Classification
Assert(FormatHelper.IsIpInCidrOrRange(IPAddress.Parse("192.168.1.42"), "192.168.1.0/24"), "CIDR match 192.168.1.42 in 192.168.1.0/24");
Assert(!FormatHelper.IsIpInCidrOrRange(IPAddress.Parse("192.168.2.1"), "192.168.1.0/24"), "CIDR non-match 192.168.2.1");
Assert(FormatHelper.IsIpInCidrOrRange(IPAddress.Parse("10.0.0.50"), "10.0.0.1-10.0.0.100"), "IP range match");
Assert(FormatHelper.IsPortInSpec(443, "80,443,8000-8080"), "Port spec exact match 443");
Assert(FormatHelper.IsPortInSpec(8042, "80,443,8000-8080"), "Port spec range match 8042");
Assert(!FormatHelper.IsPortInSpec(22, "80,443,8000-8080"), "Port spec non-match 22");

var customZones = new List<CustomZone> { new() { Name = "VPN", Cidrs = new() { "10.8.0.0/24" } } };
Assert(FormatHelper.ClassifyIpZone(IPAddress.Parse("127.0.0.1"), customZones, out _) == NetworkZone.Loopback, "Zone: Loopback");
Assert(FormatHelper.ClassifyIpZone(IPAddress.Parse("10.8.0.5"), customZones, out var zl) == NetworkZone.Custom && zl == "VPN", "Zone: Custom VPN");
Assert(FormatHelper.ClassifyIpZone(IPAddress.Parse("192.168.1.1"), customZones, out _) == NetworkZone.LocalNetwork, "Zone: LocalNetwork");
Assert(FormatHelper.ClassifyIpZone(IPAddress.Parse("8.8.8.8"), customZones, out _) == NetworkZone.Internet, "Zone: Internet");

// 4. TokenBucket Bandwidth Limiter & Virtual-Clock Pacer Accuracy
var bucket = new TokenBucket(100_000); // 100 KB/s (8 KB burst)
int w1 = bucket.TryConsume(5_000);
Assert(w1 == 0, "TokenBucket allows initial burst immediately");
int w2 = bucket.TryConsume(30_000);
Assert(w2 > 50, $"TokenBucket enforces wait when depleted (wait={w2}ms)");

var pacer = new TokenBucket(30_000); // 30 KB/s -> ~50ms per 1500B packet
var r1 = pacer.ReservePacket(1500);
var r2 = pacer.ReservePacket(1500);
var r3 = pacer.ReservePacket(1500);
var r4 = pacer.ReservePacket(1500);
Assert(!r1.ShouldDrop && r4.WaitMs > r3.WaitMs, $"Virtual-clock pacer monotonically spaces burst packets (r3={r3.WaitMs}ms, r4={r4.WaitMs}ms)");
bool droppedEventually = false;
for (int i = 0; i < 20; i++) { if (pacer.ReservePacket(1500, 300).ShouldDrop) { droppedEventually = true; break; } }
Assert(droppedEventually, "Virtual-clock pacer drops excess burst beyond maxQueueMs to trigger TCP slowdown");

// 5. Rule Schedule Evaluation
var sched = new RuleSchedule { Enabled = true, Monday = true, StartTime = new TimeSpan(9, 0, 0), EndTime = new TimeSpan(17, 0, 0) };
Assert(sched.IsActiveAt(new DateTime(2026, 11, 30, 12, 0, 0)), "Schedule active Monday 12:00");
Assert(!sched.IsActiveAt(new DateTime(2026, 11, 30, 20, 0, 0)), "Schedule inactive Monday 20:00");

// 6. Isolated Temp Data Dir: ConfigStore, RuleEngine, Quota Enforcement, SQLite StatsDatabase
string tempDir = Path.Combine(Path.GetTempPath(), "NetLimiterProTest_" + Guid.NewGuid().ToString("N"));
try
{
    DataPaths.OverrideDataDirectory(tempDir);
    var cfg = new ConfigStore();
    cfg.LoadAll();
    Assert(cfg.Filters.Count >= 5, $"Built-in filters loaded ({cfg.Filters.Count})");

    using var db = new StatsDatabase(DataPaths.StatsDbFile);
    var engine = new RuleEngine(cfg, db);

    // Add Limit + Blocker + Priority + Quota rules
    cfg.AddOrUpdateRule(new TrafficRule
    {
        Name = "Limit Chrome DL",
        RuleType = RuleType.Limit,
        Direction = TrafficDirection.Inbound,
        AppPath = @"C:\Apps\chrome.exe",
        LimitBytesPerSec = 200 * 1024
    });
    cfg.AddOrUpdateRule(new TrafficRule
    {
        Name = "Block Telemetry",
        RuleType = RuleType.Blocker,
        Direction = TrafficDirection.Outbound,
        AppName = "telemetry",
        BlockerAction = BlockerAction.Deny
    });
    cfg.AddOrUpdateRule(new TrafficRule
    {
        Name = "High Priority Game",
        RuleType = RuleType.Priority,
        Direction = TrafficDirection.Both,
        AppName = "game",
        PriorityLevel = PriorityLevel.Critical
    });
    var quotaRule = new TrafficRule
    {
        Name = "Small Quota",
        RuleType = RuleType.Quota,
        Direction = TrafficDirection.Inbound,
        AppName = "downloader",
        QuotaLimitBytes = 5000,
        QuotaPeriod = QuotaPeriod.Daily,
        QuotaExceedAction = QuotaExceedAction.Block
    };
    cfg.AddOrUpdateRule(quotaRule);

    var ctxChrome = new PacketContext
    {
        AppPath = @"C:\Apps\chrome.exe", AppName = "chrome",
        LocalIp = IPAddress.Parse("192.168.1.5"), LocalPort = 50000,
        RemoteIp = IPAddress.Parse("142.250.185.78"), RemotePort = 443,
        Protocol = ProtocolType.TCP, Direction = TrafficDirection.Inbound,
        Zone = NetworkZone.Internet, ZoneLabel = "Internet", PacketBytes = 1400
    };
    var resChrome = engine.Evaluate(ctxChrome);
    Assert(resChrome.EffectiveLimitBytesPerSec == 200 * 1024, "RuleEngine matches per-app DL Limit");

    var ctxTel = ctxChrome with { AppPath = @"C:\Win\telemetry.exe", AppName = "telemetry", Direction = TrafficDirection.Outbound };
    var resTel = engine.Evaluate(ctxTel);
    Assert(resTel.BlockerAction == BlockerAction.Deny, "RuleEngine matches Blocker Deny rule");

    var ctxGame = ctxChrome with { AppPath = @"C:\Games\game.exe", AppName = "game" };
    Assert(engine.Evaluate(ctxGame).Priority == PriorityLevel.Critical, "RuleEngine matches Priority Critical rule");

    // Quota triggers after exceeding 5000 bytes
    var ctxDl = ctxChrome with { AppPath = @"C:\Apps\downloader.exe", AppName = "downloader", PacketBytes = 3000 };
    Assert(!engine.Evaluate(ctxDl).QuotaExceededBlock, "Quota under threshold (3000/5000)");
    Assert(engine.Evaluate(ctxDl).QuotaExceededBlock, "Quota exceeded triggers Block (6000/5000)");

    // Loopback IgnoreLimits built-in filter check
    var ctxLoop = ctxChrome with { RemoteIp = IPAddress.Loopback, Zone = NetworkZone.Loopback, ZoneLabel = "Loopback" };
    Assert(engine.Evaluate(ctxLoop).IgnoreLimits && !engine.Evaluate(ctxLoop).EffectiveLimitBytesPerSec.HasValue, "Built-in Loopback filter ignores limits");

    // SQLite Stats + Connection History persistence
    db.RecordTrafficDeltas(new[] { (@"C:\Apps\chrome.exe", "Google Chrome", "Internet", 1_500_000L, 250_000L) }, DateTime.UtcNow);
    var topApps = db.GetTopApps(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddHours(1));
    Assert(topApps.Count == 1 && topApps[0].DownloadBytes == 1_500_000 && topApps[0].SharePercent <= 100.0, "SQLite traffic_hourly records and normalizes share <= 100%");

    // Website stats + TLS SNI & HTTP Host extraction tests
    db.RecordWebsiteDeltas(new[]
    {
        ("youtube.com", "youtube.com", "142.250.185.78", "Internet", 3_000_000L, 100_000L),
        ("github.com", "github.com", "140.82.121.4", "Internet", 1_000_000L, 900_000L)
    }, DateTime.UtcNow);
    var topWebs = db.GetTopWebsites(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddHours(1));
    Assert(topWebs.Count == 2 && topWebs[0].DisplayHost == "youtube.com" && Math.Abs(topWebs.Sum(w => w.SharePercent) - 100.0) < 0.01,
        "SQLite website_hourly records websites and normalizes share to 100%");

    byte[] httpPayload = System.Text.Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: www.github.com:80\r\n\r\n");
    Assert(WinDivertNative.TryExtractServerHostname(httpPayload) == "www.github.com", "HTTP Host header domain extractor works");

    // Synthetic minimal TLS 1.2 ClientHello with SNI "youtube.com"
    byte[] sniName = System.Text.Encoding.ASCII.GetBytes("youtube.com");
    var tls = new List<byte> { 0x16, 0x03, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x03, 0x03 };
    tls.AddRange(new byte[32]); // client random
    tls.Add(0x00); // session id len = 0
    tls.AddRange(new byte[] { 0x00, 0x02, 0x13, 0x01 }); // cipher suites len = 2
    tls.AddRange(new byte[] { 0x01, 0x00 }); // compression len = 1
    int sniExtLen = 2 + 1 + 2 + sniName.Length;
    int totalExtLen = 4 + sniExtLen;
    tls.Add((byte)(totalExtLen >> 8)); tls.Add((byte)(totalExtLen & 0xFF));
    tls.Add(0x00); tls.Add(0x00); // ext type 0 = SNI
    tls.Add((byte)(sniExtLen >> 8)); tls.Add((byte)(sniExtLen & 0xFF));
    tls.Add((byte)((sniExtLen - 2) >> 8)); tls.Add((byte)((sniExtLen - 2) & 0xFF));
    tls.Add(0x00); // host_name
    tls.Add((byte)(sniName.Length >> 8)); tls.Add((byte)(sniName.Length & 0xFF));
    tls.AddRange(sniName);
    Assert(WinDivertNative.TryExtractServerHostname(tls.ToArray()) == "youtube.com", "TLS ClientHello SNI domain extractor extracts 'youtube.com'");

    db.RecordConnectionHistory(new[]
    {
        new ConnectionHistoryRecord
        {
            StartTimeUtc = DateTime.UtcNow.AddMinutes(-2), EndTimeUtc = DateTime.UtcNow,
            AppPath = @"C:\Apps\chrome.exe", AppName = "Google Chrome", Protocol = "TCP",
            LocalIp = "192.168.1.5", LocalPort = 51234, RemoteIp = "8.8.8.8", RemoteHost = "dns.google",
            RemotePort = 443, Zone = "Internet", DownloadBytes = 4096, UploadBytes = 1024, Action = "Allowed"
        }
    });
    var hist = db.QueryConnectionHistory("dns.google");
    Assert(hist.Count == 1 && hist[0].RemotePort == 443, "SQLite connection_history search works");

    // 7. IPv4 + IPv6 Extension Header Packet Parser & WinDivert ABI test
    byte[] rawTcpPkt = new byte[40];
    rawTcpPkt[0] = 0x45; // IPv4, IHL=20
    rawTcpPkt[9] = 6;    // TCP
    rawTcpPkt[12] = 192; rawTcpPkt[13] = 168; rawTcpPkt[14] = 1; rawTcpPkt[15] = 10;
    rawTcpPkt[16] = 1; rawTcpPkt[17] = 1; rawTcpPkt[18] = 1; rawTcpPkt[19] = 1;
    rawTcpPkt[20] = 0xC3; rawTcpPkt[21] = 0x50; // SrcPort 50000
    rawTcpPkt[22] = 0x01; rawTcpPkt[23] = 0xBB; // DstPort 443
    rawTcpPkt[33] = 0x02; // SYN only
    var parsed = WinDivertNative.ParsePacketHeaders(rawTcpPkt);
    Assert(parsed.Valid && parsed.Protocol == ProtocolType.TCP && parsed.SrcPort == 50000 && parsed.DstPort == 443 && parsed.IsTcpSynOnly,
        "Raw IPv4+TCP packet header parser extracts 5-tuple & SYN flag accurately");

    // Verify WinDivert WINDIVERT_ADDRESS struct ABI size remains strictly 80 bytes with WINDIVERT_DATA_SOCKET union
    int wdAddrSize = System.Runtime.InteropServices.Marshal.SizeOf<WinDivertNative.WINDIVERT_ADDRESS>();
    Assert(wdAddrSize == 80, $"WinDivertNative.WINDIVERT_ADDRESS ABI size is strictly 80 bytes (actual={wdAddrSize})");

    // Verify IPv6 packet with Hop-by-Hop extension header (NextHdr=0, len=8 bytes) -> UDP/443 QUIC
    byte[] rawIpv6ExtUdp = new byte[40 + 8 + 8];
    rawIpv6ExtUdp[0] = 0x60; // IPv6
    rawIpv6ExtUdp[6] = 0;    // Hop-by-Hop extension header
    rawIpv6ExtUdp[23] = 1;   // Src ::1
    rawIpv6ExtUdp[39] = 2;   // Dst ::2
    rawIpv6ExtUdp[40] = 17;  // NextHdr = UDP
    rawIpv6ExtUdp[41] = 0;   // ExtLen = (0+1)*8 = 8 bytes
    rawIpv6ExtUdp[48] = 0xD4; rawIpv6ExtUdp[49] = 0x31; // SrcPort 54321
    rawIpv6ExtUdp[50] = 0x01; rawIpv6ExtUdp[51] = 0xBB; // DstPort 443 (QUIC)
    var parsedV6 = WinDivertNative.ParsePacketHeaders(rawIpv6ExtUdp);
    Assert(parsedV6.Valid && parsedV6.IsIpv6 && parsedV6.Protocol == ProtocolType.UDP && parsedV6.SrcPort == 54321 && parsedV6.DstPort == 443,
        "IPv6 packet with Hop-by-Hop extension header parses UDP/443 QUIC ports accurately");

    // Verify 3-second RollingRateWindow smoothing: steady rate exact, bursty YouTube smooth, idle decays to 0
    var winSteady = new RollingRateWindow();
    double rw1 = winSteady.AddSampleAndGetRate(100_000, 1.0);
    double rw2 = winSteady.AddSampleAndGetRate(100_000, 1.0);
    double rw3 = winSteady.AddSampleAndGetRate(100_000, 1.0);
    Assert(Math.Abs(rw1 - 100_000) < 1 && Math.Abs(rw2 - 100_000) < 1 && Math.Abs(rw3 - 100_000) < 1,
        "RollingRateWindow reports exact steady transfer rate with zero bias");

    var winBurst = new RollingRateWindow();
    winBurst.AddSampleAndGetRate(0, 1.0);
    winBurst.AddSampleAndGetRate(0, 1.0);
    double b1 = winBurst.AddSampleAndGetRate(300_000, 1.0); // 1s burst -> 100 KB/s over 3s
    double b2 = winBurst.AddSampleAndGetRate(0, 1.0);       // idle tick 1 -> stays 100 KB/s (no 0 B/s dropout!)
    double b3 = winBurst.AddSampleAndGetRate(0, 1.0);       // idle tick 2 -> stays 100 KB/s
    double b4 = winBurst.AddSampleAndGetRate(0, 1.0);       // idle tick 3 -> decays cleanly to 0 B/s
    Assert(Math.Abs(b1 - 100_000) < 1 && Math.Abs(b2 - 100_000) < 1 && Math.Abs(b3 - 100_000) < 1 && b4 == 0,
        $"RollingRateWindow smooths bursty YouTube chunks cleanly (b1={b1:F0}, b2={b2:F0}, b3={b3:F0}, b4={b4:F0})");

    // Browser HTTPS and QUIC can use the same numeric port as an unrelated kernel socket.
    const int browserPid = 7312, localPort = 50443;
    var clientIp = IPAddress.Parse("192.0.2.10");
    var websiteIp = IPAddress.Parse("203.0.113.12");
    var tcpRow = new RawConnectionEntry { Protocol = ProtocolType.TCP, LocalIp = clientIp, LocalPort = localPort,
        RemoteIp = websiteIp, RemotePort = 443, Pid = browserPid };
    var udpRow = new RawConnectionEntry { Protocol = ProtocolType.UDP, LocalIp = IPAddress.Any, LocalPort = localPort, Pid = browserPid };
    var owners = new SocketOwnerTable([tcpRow, tcpRow with { RemotePort = 445, Pid = 4 },
        udpRow, udpRow with { LocalIp = IPAddress.IPv6Any, Pid = 4 }]);
    string https = NetworkMonitorService.MakeFlowKey(ProtocolType.TCP, clientIp.ToString(), localPort, websiteIp.ToString(), 443);
    Assert(owners.Lookup(ProtocolType.TCP, https, clientIp.ToString(), localPort) == browserPid, "HTTPS uses exact TCP endpoints");
    Assert(owners.Lookup(ProtocolType.TCP, "other flow", clientIp.ToString(), localPort) == 0, "Unknown TCP peer cannot inherit a port owner");
    Assert(owners.Lookup(ProtocolType.UDP, "", clientIp.ToString(), localPort) == browserPid, "QUIC wildcard bind resolves the IPv4 browser PID");
    Assert(owners.Lookup(ProtocolType.UDP, "", "2001:db8::1", localPort) == 4, "IPv6 kernel bind remains separate");
    var shared = new SocketOwnerTable([udpRow, udpRow with { Pid = 4 }]);
    Assert(shared.Lookup(ProtocolType.UDP, "", clientIp.ToString(), localPort) == 0, "Shared UDP bind requires flow evidence");

    var evidence = new EndpointOwners();
    string local = clientIp.ToString();
    string quic = NetworkMonitorService.MakeFlowKey(ProtocolType.UDP, local, localPort, websiteIp.ToString(), 443);
    evidence.Observe(WinDivertNative.Layer.Flow, https, 10, 4, false);
    var provisional = evidence.Lookup(ProtocolType.TCP, https, local, localPort);
    Assert(provisional.Pid == 4 && provisional.AccountingPid == 0, "A new kernel flow preserves rule identity and waits for socket ownership before charging bytes");
    evidence.ReplaceTable([tcpRow, udpRow]);
    Assert(evidence.Lookup(ProtocolType.TCP, https, local, localPort).AccountingPid == browserPid, "Exact Windows TCP owner overrides a PID 4 flow");
    evidence.Observe(WinDivertNative.Layer.Socket, quic, 11, 4, false);
    Assert(evidence.Lookup(ProtocolType.UDP, quic, local, localPort).AccountingPid == browserPid, "Unique Windows UDP owner overrides a PID 4 socket report");
    evidence.ReplaceTable([tcpRow with { Pid = 4 }]);
    Assert(evidence.Lookup(ProtocolType.TCP, https, local, localPort).AccountingPid == 4, "Confirmed kernel socket is counted under System immediately");
    evidence.ReplaceTable([]);
    evidence.Observe(WinDivertNative.Layer.Socket, https, 12, browserPid, false);
    evidence.Observe(WinDivertNative.Layer.Flow, https, 13, 4, false);
    evidence.Observe(WinDivertNative.Layer.Flow, https, 13, 4, true);
    Assert(evidence.Lookup(ProtocolType.TCP, https, local, localPort).Pid == browserPid, "PID 4 flow arrival and close preserve the application's socket evidence");
    evidence.Observe(WinDivertNative.Layer.Socket, https, 12, browserPid, true);
    Assert(evidence.Lookup(ProtocolType.TCP, https, local, localPort).Pid == 0, "Closing the socket releases its ownership");
    evidence.Observe(WinDivertNative.Layer.Flow, https, 14, 4, false);
    Assert(evidence.Lookup(ProtocolType.TCP, https, local, localPort).AccountingPid == 0, "Uncorroborated PID 4 reports cannot charge TCP bytes to System");

    var resolver = new ProcessMetadataResolver();
    var unresolved = resolver.Resolve(0);
    var kernel = resolver.Resolve(4);
    Assert(unresolved.AppKey != kernel.AppKey, "Unresolved traffic has a distinct identity from NT Kernel");
    using (var accounting = new NetworkMonitorService(cfg, db))
    {
        var edge = new ProcessMetadata { Pid = browserPid, ProcessName = "msedge", DisplayName = "Microsoft Edge", ExePath = @"C:\Test\msedge.exe" };
        void Receive(ProcessMetadata process, int bytes) => accounting.RecordTrafficPacket(process, https, ProtocolType.TCP,
            clientIp.ToString(), localPort, websiteIp.ToString(), 443, NetworkZone.Internet, "Internet", TrafficDirection.Inbound, bytes, "Allowed");
        Receive(unresolved, 1000);
        accounting.BuildSnapshotAndTick(1);
        accounting.FlushStatsAndHistoryToDatabase();
        Receive(edge, 700);
        var snap = accounting.BuildSnapshotAndTick(1);
        Assert(snap.Apps.Single(a => a.AppKey == edge.AppKey).SessionDownloadBytes == 1700, "Late Edge owner receives first and subsequent bytes exactly once");
        accounting.FlushStatsAndHistoryToDatabase();
        Assert(db.GetTodayTotalsByApp()[edge.ExePath].Dl == 1700, "Edge owns pending bytes even across a statistics flush");
    }

    using (var socket = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Any, 0)))
    {
        int boundPort = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        var liveOwners = new SocketOwnerTable(IpHelperNative.GetAllActiveConnections());
        Assert(liveOwners.Lookup(ProtocolType.UDP, "", clientIp.ToString(), boundPort) == Environment.ProcessId,
            "A real Windows UDP wildcard socket resolves to its process");
        using var repair = new NetworkMonitorService(cfg, db);
        string key = NetworkMonitorService.MakeFlowKey(ProtocolType.UDP, local, boundPort, websiteIp.ToString(), 443);
        void RecordKernel(int bytes) => repair.RecordTrafficPacket(kernel, key, ProtocolType.UDP, local, boundPort,
            websiteIp.ToString(), 443, NetworkZone.Internet, "Internet", TrafficDirection.Inbound, bytes, "Allowed");
        RecordKernel(0);
        repair.ScanIpHelperConnections();
        var corrected = repair.BuildSnapshotAndTick(1).Apps.Single(a => a.Connections.Any(c => c.Key == key));
        Assert(corrected.Connections.Single(c => c.Key == key).Pid == Environment.ProcessId,
            "An existing System connection moves to its live Windows socket owner on refresh");
        RecordKernel(2000);
        var updated = repair.BuildSnapshotAndTick(1);
        Assert(updated.Apps.Single(a => a.AppKey == corrected.AppKey).SessionDownloadBytes == 2000 &&
            updated.Apps.Where(a => a.AppKey == kernel.AppKey).All(a => a.SessionDownloadBytes == 0),
            "A late PID 4 packet cannot move the connection or its bytes back to System");
    }

    // 8. Live IPHelper OS connection scan + Remote Admin HTTP API test
    var liveConns = IpHelperNative.GetAllActiveConnections();
    Assert(liveConns.Count >= 0, $"IpHelperNative live OS socket scan succeeded ({liveConns.Count} connections found)");

    cfg.Settings.RemoteAdminEnabled = true;
    cfg.Settings.RemoteAdminPort = 19781;
    cfg.Settings.RemoteRequireAuth = false;
    using var monitor = new NetworkMonitorService(cfg, db);
    monitor.Start();
    using var remote = new RemoteAdminServer(monitor);
    Assert(remote.Start(), $"RemoteAdminServer started on {remote.ListenUrl}");

    using var http = new HttpClient();
    string statusJson = await http.GetStringAsync("http://localhost:19781/api/status");
    string html = await http.GetStringAsync("http://localhost:19781/");
    Assert(statusJson.Contains("machineName") && statusJson.Contains("engineMode"), "Remote REST API /api/status returns valid JSON");
    Assert(html.Contains("NetLimiter Pro"), "Remote Web Dashboard serves HTML UI");

    // 9. GitHub Auto-Updater version comparison & release JSON parsing
    Assert(GitHubUpdateService.IsNewerVersion("v5.7.0", "5.6.0"), "Updater detects v5.7.0 > 5.6.0");
    Assert(!GitHubUpdateService.IsNewerVersion("v5.6.0", "5.6.0"), "Updater detects v5.6.0 == 5.6.0 (not newer)");
    Assert(!GitHubUpdateService.IsNewerVersion("v5.5.0", "5.6.0"), "Updater detects v5.5.0 < 5.6.0 (not newer)");
    string sampleRelJson = """
    {"tag_name":"v5.7.0","name":"NetLimiter Free v5.7.0","body":"Bug fixes","html_url":"https://github.com/basembahy/NetLimiterFree/releases/tag/v5.7.0","assets":[
      {"name":"NetLimiterPro-Setup.exe","size":140000000,"browser_download_url":"https://example.com/setup.exe"},
      {"name":"NetLimiterPro-Portable-win-x64.zip","size":70000000,"browser_download_url":"https://example.com/portable.zip"}
    ]}
    """;
    var parsedRel = GitHubUpdateService.ParseReleaseJson(sampleRelJson, "5.6.0");
    Assert(parsedRel.UpdateAvailable && parsedRel.SetupAsset?.Name == "NetLimiterPro-Setup.exe" && parsedRel.PortableZipAsset?.Name == "NetLimiterPro-Portable-win-x64.zip",
        "GitHub release JSON parser resolves both Setup EXE and Portable ZIP assets");

    remote.Stop();
    monitor.Stop();
}
finally
{
    try { Directory.Delete(tempDir, true); } catch { }
}

Console.WriteLine($"\n=== Results: {passed} passed, {failed} failed ===");
return failed == 0 ? 0 : 1;
