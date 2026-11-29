using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace NetLimiterPro.Core.Updates;

public sealed class ReleaseAssetInfo
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string DownloadUrl { get; set; } = "";
}

public sealed class UpdateCheckResult
{
    public bool Success { get; set; }
    public bool UpdateAvailable { get; set; }
    public string CurrentVersion { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public string TagName { get; set; } = "";
    public string ReleaseTitle { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string ReleasePageUrl { get; set; } = "";
    public DateTime? PublishedAtUtc { get; set; }
    public ReleaseAssetInfo? SetupAsset { get; set; }
    public ReleaseAssetInfo? PortableZipAsset { get; set; }
    public string ErrorMessage { get; set; } = "";
}

/// <summary>
/// Checks GitHub Releases (basembahy/NetLimiterFree) for newer versions,
/// downloads updates with progress reporting, and applies upgrades cleanly
/// for both Installed (Setup.exe) and Portable (in-place ZIP swap preserving Data\) editions.
/// </summary>
public sealed class GitHubUpdateService
{
    public const string RepoOwner = "basembahy";
    public const string RepoName = "NetLimiterFree";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    public static string CurrentVersionString
    {
        get
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version
                    ?? typeof(GitHubUpdateService).Assembly.GetName().Version
                    ?? new Version(5, 6, 0);
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    public static bool IsInstalledEdition()
    {
        string baseDir = AppContext.BaseDirectory;
        return File.Exists(Path.Combine(baseDir, "Uninstall.exe"));
    }

    public static bool IsNewerVersion(string latestTagOrVersion, string currentVersion)
    {
        if (!TryParseSemVer(latestTagOrVersion, out var latest)) return false;
        if (!TryParseSemVer(currentVersion, out var current)) return false;
        return latest > current;
    }

    public static bool TryParseSemVer(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string cleaned = raw.Trim();
        if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[1..];
        int dash = cleaned.IndexOf('-');
        if (dash > 0) cleaned = cleaned[..dash];
        var parts = cleaned.Split('.');
        if (parts.Length == 2) cleaned += ".0";
        return Version.TryParse(cleaned, out version!);
    }

    public static UpdateCheckResult ParseReleaseJson(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        string name = root.TryGetProperty("name", out var n) ? n.GetString() ?? tag : tag;
        string body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        string htmlUrl = root.TryGetProperty("html_url", out var u) ? u.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;
        DateTime? pubAt = root.TryGetProperty("published_at", out var p) && DateTime.TryParse(p.GetString(), out var dt)
            ? dt.ToUniversalTime() : null;

        ReleaseAssetInfo? setupAsset = null;
        ReleaseAssetInfo? portableAsset = null;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                string aName = a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                long aSize = a.TryGetProperty("size", out var asz) ? asz.GetInt64() : 0;
                string aUrl = a.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? "" : "";
                var info = new ReleaseAssetInfo { Name = aName, Size = aSize, DownloadUrl = aUrl };

                if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && aName.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                    setupAsset = info;
                else if (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && aName.Contains("Portable", StringComparison.OrdinalIgnoreCase))
                    portableAsset = info;
            }
        }

        string normalizedLatest = tag.TrimStart('v', 'V');
        return new UpdateCheckResult
        {
            Success = true,
            CurrentVersion = currentVersion,
            LatestVersion = normalizedLatest,
            TagName = tag,
            ReleaseTitle = name,
            ReleaseNotes = body,
            ReleasePageUrl = htmlUrl,
            PublishedAtUtc = pubAt,
            SetupAsset = setupAsset,
            PortableZipAsset = portableAsset,
            UpdateAvailable = IsNewerVersion(tag, currentVersion)
        };
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        string current = CurrentVersionString;
        try
        {
            using var client = CreateHttpClient(TimeSpan.FromSeconds(15));
            using var resp = await client.GetAsync(LatestReleaseApiUrl, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    ReleasePageUrl = ReleasesPageUrl,
                    ErrorMessage = $"GitHub API returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})."
                };
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            return ParseReleaseJson(json, current);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = current,
                ReleasePageUrl = ReleasesPageUrl,
                ErrorMessage = $"Could not reach GitHub: {ex.Message}"
            };
        }
    }

    public async Task<(bool ReadyToExit, string Message)> DownloadAndLaunchUpdateAsync(
        UpdateCheckResult update,
        IProgress<(double Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        bool installedMode = IsInstalledEdition();
        ReleaseAssetInfo? asset = installedMode
            ? (update.SetupAsset ?? update.PortableZipAsset)
            : (update.PortableZipAsset ?? update.SetupAsset);

        if (asset == null || string.IsNullOrWhiteSpace(asset.DownloadUrl))
            return (false, "No downloadable release binary was found on this GitHub release.");

        string workDir = Path.Combine(Path.GetTempPath(), $"NetLimiterProUpdate_{update.LatestVersion}_{Environment.ProcessId}");
        Directory.CreateDirectory(workDir);
        string destFile = Path.Combine(workDir, asset.Name);

        progress?.Report((0, $"Connecting to GitHub to download {asset.Name}..."));

        using (var client = CreateHttpClient(TimeSpan.FromMinutes(20)))
        using (var resp = await client.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long totalBytes = resp.Content.Headers.ContentLength ?? asset.Size;
            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            await using var fileStream = File.Create(destFile);

            byte[] buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                double pct = totalBytes > 0 ? Math.Clamp((double)received / totalBytes * 100.0, 0, 100) : 0;
                progress?.Report((pct, $"Downloading {asset.Name}: {received / (1024.0 * 1024.0):F1} MB / {Math.Max(received, totalBytes) / (1024.0 * 1024.0):F1} MB ({pct:F0}%)"));
            }
        }

        // Case 1: Windows Installer (.exe) -> Launch Setup Wizard elevated to upgrade cleanly!
        if (asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report((100, "Launching NetLimiter Pro Setup Wizard..."));
            Process.Start(new ProcessStartInfo(destFile) { UseShellExecute = true, Verb = "runas" });
            return (true, "Setup Wizard launched. NetLimiter Pro will now close so the upgrade can complete.");
        }

        // Case 2: Portable ZIP -> Extract & run self-replacing updater script preserving Data\
        progress?.Report((99, "Extracting portable update package..."));
        string extractDir = Path.Combine(workDir, "extracted");
        Directory.CreateDirectory(extractDir);
        ZipFile.ExtractToDirectory(destFile, extractDir, overwriteFiles: true);

        string targetAppDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        string targetExe = Path.Combine(targetAppDir, "NetLimiterPro.exe");
        string scriptPath = Path.Combine(workDir, "apply_update.cmd");
        int currentPid = Environment.ProcessId;

        // Replace binaries cleanly after this PID exits while preserving user's Data\ folder untouched!
        string cmd = $@"@echo off
title Updating NetLimiter Pro to v{update.LatestVersion}...
:waitloop
tasklist /FI ""PID eq {currentPid}"" 2>NUL | find /I ""{currentPid}"" >NUL
if ""%ERRORLEVEL%""==""0"" (
    timeout /t 1 /nobreak >NUL
    goto waitloop
)
timeout /t 1 /nobreak >NUL
if exist ""{extractDir}\NetLimiterPro.exe"" copy /Y ""{extractDir}\NetLimiterPro.exe"" ""{targetAppDir}\NetLimiterPro.exe"" >NUL
if exist ""{extractDir}\WinDivert.dll"" copy /Y ""{extractDir}\WinDivert.dll"" ""{targetAppDir}\WinDivert.dll"" >NUL
if exist ""{extractDir}\WinDivert64.sys"" copy /Y ""{extractDir}\WinDivert64.sys"" ""{targetAppDir}\WinDivert64.sys"" >NUL
start """" ""{targetExe}""
rmdir /S /Q ""{workDir}"" >NUL 2>&1
";
        File.WriteAllText(scriptPath, cmd);

        progress?.Report((100, "Applying update and restarting NetLimiter Pro..."));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/C \"{scriptPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
        return (true, "Applying portable update (your rules and traffic data are preserved) and restarting...");
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseProxy = true
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NetLimiterFree", CurrentVersionString));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }
}
