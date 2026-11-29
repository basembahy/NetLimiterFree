using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using NetLimiterPro.Core.Native;

namespace NetLimiterPro.Core.Tools;

public class TracerouteHop
{
    public int Hop { get; set; }
    public string IpAddress { get; set; } = "*";
    public string Hostname { get; set; } = "";
    public string Latency { get; set; } = "*";
    public string Status { get; set; } = "";
}

public class PingSample
{
    public int Sequence { get; set; }
    public string Address { get; set; } = "";
    public long RoundtripMs { get; set; }
    public int Ttl { get; set; }
    public string Status { get; set; } = "";
    public bool Success { get; set; }
}

public static class NetworkDiagnostics
{
    /// <summary>
    /// Real WHOIS client (RFC 3912 TCP port 43) with automatic IANA referral resolution.
    /// </summary>
    public static async Task<string> WhoisLookupAsync(string target, CancellationToken ct = default)
    {
        target = target.Trim();
        if (string.IsNullOrEmpty(target)) return "Please enter an IP address or domain name.";

        var sb = new StringBuilder();
        try
        {
            string initialServer = "whois.iana.org";
            sb.AppendLine($"=== WHOIS Query for: {target} ===");
            sb.AppendLine($"[Querying {initialServer}:43 ...]");

            string ianaResp = await QueryWhoisServerAsync(initialServer, target, ct);
            string? referServer = ExtractReferralServer(ianaResp);

            if (!string.IsNullOrEmpty(referServer) && !referServer.Equals(initialServer, StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine($"[Referred to {referServer}:43 ...]");
                sb.AppendLine();
                string queryStr = referServer.Contains("arin.net", StringComparison.OrdinalIgnoreCase)
                    ? $"n + {target}"
                    : target;
                string detailResp = await QueryWhoisServerAsync(referServer, queryStr, ct);
                sb.AppendLine(detailResp);

                // Follow second referral (e.g. ARIN -> LACNIC/RIPE/APNIC or registrar)
                string? secondRefer = ExtractReferralServer(detailResp);
                if (!string.IsNullOrEmpty(secondRefer) &&
                    !secondRefer.Equals(referServer, StringComparison.OrdinalIgnoreCase) &&
                    !secondRefer.Equals(initialServer, StringComparison.OrdinalIgnoreCase))
                {
                    sb.AppendLine($"\n--- Secondary Referral: {secondRefer} ---\n");
                    sb.AppendLine(await QueryWhoisServerAsync(secondRefer, target, ct));
                }
            }
            else
            {
                sb.AppendLine();
                sb.AppendLine(ianaResp);
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"WHOIS lookup failed: {ex.Message}");
        }
        return sb.ToString();
    }

    private static async Task<string> QueryWhoisServerAsync(string server, string query, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));

        await client.ConnectAsync(server, 43, cts.Token);
        await using var stream = client.GetStream();
        byte[] req = Encoding.ASCII.GetBytes(query + "\r\n");
        await stream.WriteAsync(req, cts.Token);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(cts.Token);
    }

    private static string? ExtractReferralServer(string response)
    {
        foreach (var rawLine in response.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("refer:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("whois:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("ReferralServer:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Registrar WHOIS Server:", StringComparison.OrdinalIgnoreCase))
            {
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    var val = line[(colon + 1)..].Trim()
                        .Replace("whois://", "", StringComparison.OrdinalIgnoreCase)
                        .Replace("rwhois://", "", StringComparison.OrdinalIgnoreCase);
                    int portColon = val.IndexOf(':');
                    if (portColon > 0) val = val[..portColon];
                    if (!string.IsNullOrWhiteSpace(val) && val.Contains('.'))
                        return val;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Real ICMP Traceroute with live hop reporting & reverse DNS lookup.
    /// </summary>
    public static async Task<List<TracerouteHop>> TracerouteAsync(
        string hostOrIp, int maxHops = 30, int timeoutMs = 2000,
        Action<TracerouteHop>? onHop = null, CancellationToken ct = default)
    {
        var hops = new List<TracerouteHop>();
        IPAddress targetIp;

        if (!IPAddress.TryParse(hostOrIp.Trim(), out targetIp!))
        {
            var addrs = await Dns.GetHostAddressesAsync(hostOrIp.Trim(), ct);
            targetIp = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.First();
        }

        byte[] buffer = Encoding.ASCII.GetBytes("NetLimiterProTraceRoutePayload32");
        using var ping = new Ping();

        for (int ttl = 1; ttl <= maxHops; ttl++)
        {
            ct.ThrowIfCancellationRequested();
            var options = new PingOptions(ttl, true);
            var sw = Stopwatch.StartNew();
            PingReply reply = await ping.SendPingAsync(targetIp, timeoutMs, buffer, options);
            sw.Stop();

            var hop = new TracerouteHop
            {
                Hop = ttl,
                Status = reply.Status.ToString()
            };

            if (reply.Status is IPStatus.Success or IPStatus.TtlExpired)
            {
                hop.IpAddress = reply.Address?.ToString() ?? "*";
                hop.Latency = $"{Math.Max(1, reply.RoundtripTime > 0 ? reply.RoundtripTime : sw.ElapsedMilliseconds)} ms";
                if (reply.Address != null)
                {
                    try
                    {
                        var dnsTask = Dns.GetHostEntryAsync(reply.Address);
                        if (await Task.WhenAny(dnsTask, Task.Delay(400, ct)) == dnsTask)
                            hop.Hostname = dnsTask.Result.HostName;
                    }
                    catch { }
                }
            }
            else
            {
                hop.IpAddress = "*";
                hop.Latency = "Request timed out";
            }

            hops.Add(hop);
            onHop?.Invoke(hop);

            if (reply.Status == IPStatus.Success)
                break;
        }

        return hops;
    }

    /// <summary>
    /// Real ICMP Ping tool with live sample callback.
    /// </summary>
    public static async Task<List<PingSample>> PingAsync(
        string hostOrIp, int count = 4, int timeoutMs = 2000,
        Action<PingSample>? onSample = null, CancellationToken ct = default)
    {
        var list = new List<PingSample>();
        using var ping = new Ping();

        for (int i = 1; i <= count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var reply = await ping.SendPingAsync(hostOrIp.Trim(), timeoutMs);
            var sample = new PingSample
            {
                Sequence = i,
                Address = reply.Address?.ToString() ?? hostOrIp,
                RoundtripMs = reply.RoundtripTime,
                Ttl = reply.Options?.Ttl ?? 0,
                Status = reply.Status.ToString(),
                Success = reply.Status == IPStatus.Success
            };
            list.Add(sample);
            onSample?.Invoke(sample);

            if (i < count)
                await Task.Delay(500, ct);
        }
        return list;
    }

    /// <summary>
    /// Inspects Windows Service & WinDivert kernel driver status.
    /// </summary>
    public static (bool IsAdmin, bool DriverFilesPresent, string WinDivertServiceStatus, string AppServiceStatus) GetSystemDiagnostics()
    {
        bool isAdmin = ProcessMetadataResolver.IsCurrentProcessElevated();
        bool filesOk = WinDivertNative.IsDriverAvailable();
        string wdStatus = QueryScServiceState("WinDivert");
        string appSvcStatus = QueryScServiceState("NetLimiterProService");
        return (isAdmin, filesOk, wdStatus, appSvcStatus);
    }

    public static string QueryScServiceState(string serviceName)
    {
        try
        {
            var psi = new ProcessStartInfo("sc", $"query \"{serviceName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return "Unknown";
            string outText = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            if (outText.Contains("RUNNING")) return "Running";
            if (outText.Contains("STOPPED")) return "Stopped";
            if (outText.Contains("1060")) return "Not Installed";
            return "Unknown";
        }
        catch { return "Unavailable"; }
    }

    public static (bool Success, string Output) ControlWindowsService(string action, string exePath)
    {
        if (!ProcessMetadataResolver.IsCurrentProcessElevated())
            return (false, "Administrator privileges are required to manage Windows Services.");

        string args = action.ToLowerInvariant() switch
        {
            "install" => $"create \"NetLimiterProService\" binPath= \"\\\"{exePath}\\\" --service\" start= auto DisplayName= \"NetLimiter Pro Traffic Control Service\"",
            "start" => "start \"NetLimiterProService\"",
            "stop" => "stop \"NetLimiterProService\"",
            "uninstall" => "delete \"NetLimiterProService\"",
            _ => ""
        };
        if (string.IsNullOrEmpty(args)) return (false, "Unknown service action.");

        var psi = new ProcessStartInfo("sc", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return (false, "Could not start sc.exe");
        string output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
        proc.WaitForExit(8000);
        return (proc.ExitCode == 0, output.Trim());
    }
}
