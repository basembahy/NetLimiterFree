using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetLimiterPro.Core.Engine;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.Core.Remote;

/// <summary>
/// Built-in NetLimiter Pro Remote Administration Web Server & JSON REST API.
/// Allows monitoring live bandwidth, setting per-app limits/blocker/priorities,
/// inspecting stats & quotas, and toggling global switches remotely via browser or API.
/// </summary>
public sealed class RemoteAdminServer : IDisposable
{
    private readonly NetworkMonitorService _monitor;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public bool IsRunning => _listener?.IsListening == true;
    public string ListenUrl { get; private set; } = "";
    public string LastError { get; private set; } = "";

    public RemoteAdminServer(NetworkMonitorService monitor)
    {
        _monitor = monitor;
    }

    public bool Start()
    {
        Stop();
        var s = _monitor.Config.Settings;
        if (!s.RemoteAdminEnabled) return false;

        int port = Math.Clamp(s.RemoteAdminPort, 1024, 65535);
        string prefix = s.RemoteAdminAllowLan ? $"http://+:{port}/" : $"http://localhost:{port}/";

        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add(prefix);
            _listener.Start();
            ListenUrl = $"http://localhost:{port}/";
            LastError = "";
        }
        catch (Exception ex)
        {
            // Fallback to localhost if LAN binding requires netsh http add urlacl
            if (s.RemoteAdminAllowLan)
            {
                try
                {
                    _listener = new HttpListener();
                    _listener.Prefixes.Add($"http://localhost:{port}/");
                    _listener.Start();
                    ListenUrl = $"http://localhost:{port}/";
                    LastError = "Bound to localhost (run as Admin for LAN binding).";
                }
                catch (Exception ex2)
                {
                    LastError = ex2.Message;
                    return false;
                }
            }
            else
            {
                LastError = ex.Message;
                return false;
            }
        }

        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => ServeLoopAsync(_cts.Token));
        return true;
    }

    public void Stop()
    {
        if (_cts != null)
        {
            try { _cts.Cancel(); } catch { }
            _cts.Dispose();
            _cts = null;
        }
        if (_listener != null)
        {
            try { _listener.Stop(); _listener.Close(); } catch { }
            _listener = null;
        }
        ListenUrl = "";
    }

    private async Task ServeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener?.IsListening == true)
        {
            try
            {
                var ctx = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleRequestAsync(ctx), ct);
            }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.Add("Access-Control-Allow-Origin", "*");
        res.Headers.Add("Access-Control-Allow-Headers", "Authorization, X-Api-Key, Content-Type");
        res.Headers.Add("Access-Control-Allow-Methods", "GET, POST, DELETE, OPTIONS");

        if (req.HttpMethod == "OPTIONS")
        {
            res.StatusCode = 204;
            res.Close();
            return;
        }

        string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
        if (string.IsNullOrEmpty(path)) path = "/";

        try
        {
            if (path == "/" && req.HttpMethod == "GET")
            {
                await WriteResponseAsync(res, 200, "text/html; charset=utf-8", BuildWebDashboardHtml());
                return;
            }

            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) && !Authorize(req))
            {
                res.Headers.Add("WWW-Authenticate", "Basic realm=\"NetLimiter Pro Remote Admin\"");
                await WriteJsonAsync(res, 401, new { error = "Unauthorized. Supply X-Api-Key header or Basic credentials." });
                return;
            }

            switch (path.ToLowerInvariant())
            {
                case "/api/status":
                {
                    var snap = _monitor.LatestSnapshot;
                    var st = _monitor.Config.Settings;
                    await WriteJsonAsync(res, 200, new
                    {
                        machineName = snap.MachineName,
                        engineMode = snap.EngineMode.ToString(),
                        engineMessage = snap.EngineStatusMessage,
                        isElevated = snap.IsElevated,
                        dlRate = snap.TotalDownloadBytesPerSec,
                        ulRate = snap.TotalUploadBytesPerSec,
                        dlRateFormatted = FormatHelper.FormatSpeed(snap.TotalDownloadBytesPerSec, st.SpeedUnit),
                        ulRateFormatted = FormatHelper.FormatSpeed(snap.TotalUploadBytesPerSec, st.SpeedUnit),
                        activeConnections = snap.TotalConnections,
                        activeRules = snap.ActiveRulesCount,
                        blockedPackets = snap.BlockedPacketsCount,
                        throttledPackets = snap.ThrottledPacketsCount,
                        limiterEnabled = st.LimiterEnabled,
                        blockerEnabled = st.BlockerEnabled,
                        priorityEnabled = st.PriorityEnabled,
                        quotasEnabled = st.QuotasEnabled,
                        schedulerEnabled = st.SchedulerEnabled,
                        blockerMode = st.BlockerMode.ToString()
                    });
                    return;
                }

                case "/api/activity":
                    await WriteJsonAsync(res, 200, _monitor.LatestSnapshot);
                    return;

                case "/api/rules":
                    if (req.HttpMethod == "GET")
                    {
                        await WriteJsonAsync(res, 200, _monitor.Config.GetRulesSnapshot());
                        return;
                    }
                    if (req.HttpMethod == "POST")
                    {
                        var body = await ReadBodyAsync(req);
                        var rule = JsonSerializer.Deserialize<TrafficRule>(body, JsonOpts);
                        if (rule == null) { await WriteJsonAsync(res, 400, new { error = "Invalid rule payload" }); return; }
                        _monitor.Config.AddOrUpdateRule(rule);
                        await WriteJsonAsync(res, 200, new { ok = true, rule });
                        return;
                    }
                    break;

                case "/api/limit":
                    if (req.HttpMethod == "POST")
                    {
                        var doc = JsonDocument.Parse(await ReadBodyAsync(req)).RootElement;
                        string appPath = doc.TryGetProperty("appPath", out var p1) ? p1.GetString() ?? "" : "";
                        string appName = doc.TryGetProperty("appName", out var p2) ? p2.GetString() ?? "" : "";
                        string dirStr = doc.TryGetProperty("direction", out var p3) ? p3.GetString() ?? "Inbound" : "Inbound";
                        bool enabled = doc.TryGetProperty("enabled", out var p4) && p4.GetBoolean();
                        long limitBps = doc.TryGetProperty("limitBytesPerSec", out var p5) ? p5.GetInt64() : 512 * 1024;
                        var dir = Enum.TryParse<TrafficDirection>(dirStr, true, out var d) ? d : TrafficDirection.Inbound;

                        _monitor.SetAppLimit(appPath, appName, dir, enabled, limitBps);
                        await WriteJsonAsync(res, 200, new { ok = true });
                        return;
                    }
                    break;

                case "/api/blocker":
                    if (req.HttpMethod == "POST")
                    {
                        var doc = JsonDocument.Parse(await ReadBodyAsync(req)).RootElement;
                        string appPath = doc.TryGetProperty("appPath", out var p1) ? p1.GetString() ?? "" : "";
                        string appName = doc.TryGetProperty("appName", out var p2) ? p2.GetString() ?? "" : "";
                        bool enabled = doc.TryGetProperty("enabled", out var p3) && p3.GetBoolean();
                        string actStr = doc.TryGetProperty("action", out var p4) ? p4.GetString() ?? "Deny" : "Deny";
                        var act = Enum.TryParse<BlockerAction>(actStr, true, out var a) ? a : BlockerAction.Deny;

                        _monitor.SetAppBlocker(appPath, appName, enabled, act);
                        await WriteJsonAsync(res, 200, new { ok = true });
                        return;
                    }
                    break;

                case "/api/toggles":
                    if (req.HttpMethod == "POST")
                    {
                        var doc = JsonDocument.Parse(await ReadBodyAsync(req)).RootElement;
                        var st = _monitor.Config.Settings;
                        if (doc.TryGetProperty("limiterEnabled", out var v1)) st.LimiterEnabled = v1.GetBoolean();
                        if (doc.TryGetProperty("blockerEnabled", out var v2)) st.BlockerEnabled = v2.GetBoolean();
                        if (doc.TryGetProperty("priorityEnabled", out var v3)) st.PriorityEnabled = v3.GetBoolean();
                        if (doc.TryGetProperty("quotasEnabled", out var v4)) st.QuotasEnabled = v4.GetBoolean();
                        if (doc.TryGetProperty("blockerMode", out var v5) && Enum.TryParse<BlockerMode>(v5.GetString(), true, out var bm))
                            st.BlockerMode = bm;
                        _monitor.Config.SaveSettings();
                        await WriteJsonAsync(res, 200, new { ok = true });
                        return;
                    }
                    break;

                case "/api/quotas":
                    await WriteJsonAsync(res, 200, _monitor.Rules.GetAllQuotaStatuses());
                    return;

                case "/api/stats":
                    var from = DateTime.UtcNow.AddDays(-7);
                    var to = DateTime.UtcNow;
                    await WriteJsonAsync(res, 200, new
                    {
                        series = _monitor.StatsDb.GetTrafficSeries(from, to, true),
                        topApps = _monitor.StatsDb.GetTopApps(from, to, null, 25),
                        topWebsites = _monitor.StatsDb.GetTopWebsites(from, to, null, 25)
                    });
                    return;

                case "/api/history":
                    await WriteJsonAsync(res, 200, _monitor.StatsDb.QueryConnectionHistory(null, null, 150));
                    return;
            }

            await WriteJsonAsync(res, 404, new { error = "Not Found" });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(res, 500, new { error = ex.Message });
        }
    }

    private bool Authorize(HttpListenerRequest req)
    {
        var st = _monitor.Config.Settings;
        if (!st.RemoteRequireAuth) return true;

        string? apiKey = req.Headers["X-Api-Key"] ?? req.QueryString["apikey"];
        if (!string.IsNullOrEmpty(apiKey) && string.Equals(apiKey, st.RemoteApiKey, StringComparison.Ordinal))
            return true;

        string? auth = req.Headers["Authorization"];
        if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(auth[7..].Trim(), st.RemoteApiKey, StringComparison.Ordinal))
                return true;
        }
        if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var raw = Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..].Trim()));
                int idx = raw.IndexOf(':');
                if (idx > 0)
                {
                    string user = raw[..idx];
                    string pass = raw[(idx + 1)..];
                    if (string.Equals(user, st.RemoteAdminUsername, StringComparison.OrdinalIgnoreCase) &&
                        FormatHelper.VerifySecret(pass, st.RemoteAdminPasswordHash))
                        return true;
                }
            }
            catch { }
        }
        return false;
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest req)
    {
        using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int status, object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        await WriteResponseAsync(res, status, "application/json; charset=utf-8", json);
    }

    private static async Task WriteResponseAsync(HttpListenerResponse res, int status, string contentType, string body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        res.StatusCode = status;
        res.ContentType = contentType;
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static string BuildWebDashboardHtml() => """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width,initial-scale=1"/>
<title>NetLimiter Pro — Remote Web Administration</title>
<style>
  body{margin:0;font-family:'Segoe UI',system-ui,sans-serif;background:#0f172a;color:#e2e8f0}
  header{background:#1e293b;padding:14px 24px;display:flex;align-items:center;justify-content:space-between;border-bottom:1px solid #334155}
  .brand{font-weight:700;font-size:18px;color:#38bdf8}.pill{font-size:12px;padding:4px 10px;border-radius:99px;background:#0f172a;border:1px solid #334155}
  .bar{display:flex;gap:12px;padding:12px 24px;background:#162033;flex-wrap:wrap;align-items:center;border-bottom:1px solid #1e293b}
  .stat{background:#1e293b;padding:8px 16px;border-radius:8px;min-width:130px}
  .stat small{display:block;color:#94a3b8;font-size:11px}.dl{color:#38bdf8;font-weight:700;font-size:18px}.ul{color:#fb923c;font-weight:700;font-size:18px}
  button{background:#2563eb;color:#fff;border:none;padding:6px 12px;border-radius:6px;cursor:pointer;font-size:12px}
  button.off{background:#334155;color:#94a3b8}button.danger{background:#dc2626}
  main{padding:16px 24px}table{width:100%;border-collapse:collapse;background:#1e293b;border-radius:8px;overflow:hidden}
  th,td{padding:10px 12px;text-align:left;border-bottom:1px solid #334155;font-size:13px}th{background:#0f172a;color:#94a3b8;font-weight:600}
  input[type=number]{width:82px;background:#0f172a;color:#e2e8f0;border:1px solid #334155;border-radius:4px;padding:3px 6px}
</style>
</head>
<body>
<header>
  <div><span class="brand">NetLimiter Pro</span> &nbsp;<span id="host" class="pill">Loading...</span></div>
  <div id="engine" class="pill">Connecting...</div>
</header>
<div class="bar">
  <div class="stat"><small>DOWNLOAD RATE</small><span id="dl" class="dl">0 B/s</span></div>
  <div class="stat"><small>UPLOAD RATE</small><span id="ul" class="ul">0 B/s</span></div>
  <div class="stat"><small>CONNECTIONS</small><span id="conns" style="font-size:18px;font-weight:700">0</span></div>
  <div style="margin-left:auto;display:flex;gap:8px">
    <button id="btnLim" onclick="toggle('limiterEnabled')">Limiter: ON</button>
    <button id="btnBlk" onclick="toggle('blockerEnabled')">Blocker: ON</button>
    <button id="btnPri" onclick="toggle('priorityEnabled')">Priority: ON</button>
    <button id="btnQuo" onclick="toggle('quotasEnabled')">Quotas: ON</button>
  </div>
</div>
<main>
  <table>
    <thead><tr><th>Application</th><th>DL Rate</th><th>UL Rate</th><th>DL Limit (KB/s)</th><th>UL Limit (KB/s)</th><th>Blocker</th><th>Connections</th></tr></thead>
    <tbody id="rows"></tbody>
  </table>
</main>
<script>
let state={};
function fmt(b){if(b<1024)return b.toFixed(0)+' B/s';if(b<1048576)return (b/1024).toFixed(1)+' KB/s';return (b/1048576).toFixed(2)+' MB/s';}
async function refresh(){
  try{
    const [s,a]=await Promise.all([fetch('/api/status').then(r=>r.json()),fetch('/api/activity').then(r=>r.json())]);
    state=s;
    document.getElementById('host').textContent=s.machineName;
    document.getElementById('engine').textContent=s.engineMode;
    document.getElementById('dl').textContent=s.dlRateFormatted;
    document.getElementById('ul').textContent=s.ulRateFormatted;
    document.getElementById('conns').textContent=s.activeConnections;
    setBtn('btnLim','Limiter',s.limiterEnabled);setBtn('btnBlk','Blocker',s.blockerEnabled);
    setBtn('btnPri','Priority',s.priorityEnabled);setBtn('btnQuo','Quotas',s.quotasEnabled);
    const tb=document.getElementById('rows');
    tb.innerHTML=(a.apps||[]).slice(0,40).map(app=>`<tr>
      <td><b>${esc(app.displayName)}</b><br><small style="color:#64748b">${esc(app.exePath||app.processName)}</small></td>
      <td style="color:#38bdf8">${fmt(app.downloadBytesPerSec)}</td>
      <td style="color:#fb923c">${fmt(app.uploadBytesPerSec)}</td>
      <td><input type="checkbox" ${app.downloadLimitEnabled?'checked':''} onchange="setLim('${escJs(app.exePath)}','${escJs(app.displayName)}','Inbound',this.checked,${Math.max(50,Math.round((app.downloadLimitBps||524288)/1024))})"/> ${Math.round((app.downloadLimitBps||0)/1024)||'—'}</td>
      <td><input type="checkbox" ${app.uploadLimitEnabled?'checked':''} onchange="setLim('${escJs(app.exePath)}','${escJs(app.displayName)}','Outbound',this.checked,${Math.max(50,Math.round((app.uploadLimitBps||262144)/1024))})"/> ${Math.round((app.uploadLimitBps||0)/1024)||'—'}</td>
      <td><button class="${app.blockerEnabled&&app.blockerAction==='Deny'?'danger':'off'}" onclick="setBlk('${escJs(app.exePath)}','${escJs(app.displayName)}',${!(app.blockerEnabled&&app.blockerAction==='Deny')})">${app.blockerEnabled&&app.blockerAction==='Deny'?'Blocked':'Allow'}</button></td>
      <td>${(app.connections||[]).length}</td>
    </tr>`).join('');
  }catch(e){}
}
function setBtn(id,lbl,on){const b=document.getElementById(id);b.textContent=lbl+': '+(on?'ON':'OFF');b.className=on?'':'off';}
async function toggle(k){await fetch('/api/toggles',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({[k]:!state[k]})});refresh();}
async function setLim(p,n,dir,en,kb){await fetch('/api/limit',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({appPath:p,appName:n,direction:dir,enabled:en,limitBytesPerSec:kb*1024})});refresh();}
async function setBlk(p,n,deny){await fetch('/api/blocker',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({appPath:p,appName:n,enabled:deny,action:deny?'Deny':'Allow'})});refresh();}
function esc(s){return (s||'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));}
function escJs(s){return (s||'').replace(/\\/g,'\\\\').replace(/'/g,"\\'");}
refresh();setInterval(refresh,1500);
</script>
</body>
</html>
""";

    public void Dispose() => Stop();
}
