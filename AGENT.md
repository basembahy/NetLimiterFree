# AGENT.md — Developer & AI Agent Guide for NetLimiter Free (`NetLimiterPro`)

This document gives any AI coding agent or human contributor everything needed to understand, modify, test, visually verify, build, push, and publish releases for **NetLimiter Free** (`https://github.com/basembahy/NetLimiterFree`).

---

## 1. Project Overview & Repository Structure

**NetLimiter Free** is a native Windows 10/11 (x64) clone of **NetLimiter 5 Pro** written in C# / WPF (.NET 10) using **SQLite** for long-term storage and the Microsoft-signed **WinDivert 2.2.2** driver for kernel-level per-process packet interception, bandwidth shaping, priority QoS, quotas, and interactive firewalling.

```text
D:\free\net_limiting\
├── NetLimiterPro.sln                          # Full Visual Studio / .NET solution
├── build-release.ps1                          # Local self-contained x64 Portable + ZIP + Setup EXE builder
├── README.md                                  # User-facing README with direct latest-release download links
├── AGENT.md                                   # This agent handbook
├── .gitignore                                 # Excludes bin/, obj/, Release/, Data/, Payload/, *.db, *.zip
├── .github/workflows/release.yml              # Canonical GitHub Actions CI + Release publisher (windows-latest)
├── docs/screenshots/                          # README screenshots (activity-light.png, activity-dark.png, stats.png)
├── native/windivert/WinDivert-2.2.2-A/        # Official WinDivert 2.2.2 headers (windivert.h), LICENSE, x64 DLL & SYS
├── src/
│   ├── NetLimiterPro.Core/                    # Engine, WinDivert P/Invoke, IPHelper, Rules, Quotas, SQLite, Remote API, Updater
│   │   ├── Models/                            # Enums.cs, DomainModels.cs (AppSettings, TrafficRule, Filters, Stats, etc.)
│   │   ├── Native/                            # WinDivertNative.cs (ABI + TLS SNI/HTTP Host), IpHelperNative.cs (TCP/UDP + SCM)
│   │   ├── Engine/                            # NetworkMonitorService.cs, RuleEngine.cs (virtual-clock TokenBucket), WindowsFirewallSync.cs
│   │   ├── Storage/                           # ConfigStore.cs (atomic JSON), StatsDatabase.cs (SQLite WAL: hourly apps/websites/history)
│   │   ├── Tools/                             # NetworkDiagnostics.cs (WHOIS TCP:43, Traceroute, Ping, Windows Service control)
│   │   ├── Remote/                            # RemoteAdminServer.cs (embedded HTTP Web Dashboard + JSON REST API on :9780)
│   │   ├── Updates/                           # GitHubUpdateService.cs (GitHub Releases checker + Setup/Portable self-updater)
│   │   └── Utilities/                         # DataPaths.cs, FormatHelper.cs (CIDR/ports/speeds), StartupManager.cs (Task Scheduler/Run)
│   ├── NetLimiterPro.App/                     # Main WPF desktop app (NetLimiter 5 UI clone)
│   │   ├── App.xaml(.cs)                      # Single-instance mutex, --service, --minimized, --screenshot=<path> --tab=<N> --dark
│   │   ├── MainWindow.xaml(.cs)               # 8 tabs (Activity, Blocker, Rules, Filters, Quotas, Stats, History, Tools) + Info View + Tray
│   │   ├── Controls/                          # TrafficChartControl.cs (live dual-line), StatsBarChartControl.cs (historical paired bars)
│   │   ├── Dialogs/                           # RuleEditorWindow, FilterEditorWindow, BlockerAskWindow, OptionsWindow, UpdateDialog, QuickInputWindow
│   │   ├── Helpers/                           # IconCache.cs (real .exe icons + website badges), ThemeManager.cs (Light/Dark hot-swap)
│   │   ├── Themes/                            # LightTheme.xaml, DarkTheme.xaml, Styles.xaml
│   │   └── ViewModels/                        # ActivityRowItem.cs (hierarchical TreeGrid row model)
│   └── NetLimiterPro.Installer/               # Native WPF Windows Setup & Uninstaller Wizard (NetLimiterPro-Setup.exe)
│       ├── SetupEngine.cs                     # Extracts embedded payload.zip, creates elevated .lnk shortcuts, Task Scheduler autostart, Uninstall registry
│       └── SetupWindow.xaml(.cs)              # 4-step Install + Uninstall GUI + /S silent mode
└── tests/
    └── NetLimiterPro.Tests/                   # Fast standalone console verification suite (42+ tests, zero external test runner deps)
```

---

## 2. Critical Architecture Rules & Gotchas (Read Before Editing!)

1. **WinDivert 2.2 ABI Layout (`WinDivertNative.cs`)**:
   * `WINDIVERT_ADDRESS` MUST remain **exactly 80 bytes** (`[StructLayout(LayoutKind.Explicit, Size = 80)]`, union at offset `16`). Always keep the ABI size assertion in `tests/NetLimiterPro.Tests/Program.cs`.
   * `WinDivert.dll` and `WinDivert64.sys` MUST keep `<ExcludeFromSingleFile>true</ExcludeFromSingleFile>` in `NetLimiterPro.App.csproj` so Windows Service Control Manager can load `WinDivert64.sys` from disk beside `NetLimiterPro.exe`.
   * Always keep `filter = "(ip or ipv6) and !loopback"` and always bypass `pid == _selfPid` and `RemoteAdminPort` so the app can never deadlock localhost or lock out its own UI/API.
   * Always call `WinDivertShutdown` + `WinDivertClose` in `Stop()` / `Dispose()`.

2. **Virtual-Clock Bandwidth Pacing (`RuleEngine.cs` & `NetworkMonitorService.cs`)**:
   * Do **not** replace `TokenBucket.ReservePacket()` with non-reserving `TryConsume()` in `NetworkPacketLoop` — reserving monotonically spaced release ticks prevents burst packets from releasing simultaneously and keeps real TCP speeds tightly aligned to the user's configured KB/s cap.
   * Only count **forwarded** bytes (not dropped excess packets) in `RecordTrafficPacket` so the Activity grid's `DL Rate` matches actual delivered throughput.

3. **WPF + WinForms Interop (`*.csproj`)**:
   * `NetLimiterPro.App` and `NetLimiterPro.Installer` enable `<UseWindowsForms>true</UseWindowsForms>` solely for `NotifyIcon` and `FolderBrowserDialog`.
   * Keep `<Using Remove="System.Drawing" />` and `<Using Remove="System.Windows.Forms" />` in both `.csproj` files so WPF `Application`, `Brush`, `ComboBox`, and `MouseEventArgs` never become ambiguous. Always alias WinForms as `using WinForms = System.Windows.Forms;`.

4. **Numeric Formatting**:
   * Always use standard formats like `F1` / `F2` with `CultureInfo.InvariantCulture` (e.g., `val.ToString("F1", CultureInfo.InvariantCulture)`).
   * **NEVER** use `:0.1` — in .NET custom numeric formats, `1` is a literal character (`52.1` becomes `"521"`!).

5. **Fast UI Startup & Non-Blocking Threads**:
   * Show `MainWindow` immediately on `App.OnStartup`, and run `StartupManager.ApplyAutoStart(...)`, `Monitor.Start()`, `RemoteServer.Start()`, and `sc.exe` diagnostics off the UI thread via `Task.Run(...)`.
   * Do not add synchronous Authenticode full-file certificate hashing (`X509Certificate.CreateFromSignedFile`) inside `ProcessMetadataResolver` — it stalls startup when dozens of large executables are active.

6. **Single-Instance Mutex & Elevation (`App.xaml.cs` & `MainWindow.xaml.cs`)**:
   * The app acquires `Local\NetLimiterPro_SingleInstance_v5` to prevent duplicate instances double-writing SQLite traffic deltas.
   * When elevating via `BtnElevate_Click`, ALWAYS call `((App)Application.Current).ReleaseSingleInstanceMutex()` **before** launching the elevated `runas` process.

7. **Data Persistence & Upgrades**:
   * User data lives in `Data\` (portable) or the path specified in `data_path.txt` (installed, default `C:\ProgramData\NetLimiterPro\Data`).
   * **NEVER** overwrite a user's existing `Data\` files during installer upgrades (`SetupEngine.cs`) or portable auto-updates (`GitHubUpdateService.cs`).

8. **SQLite Schema (`StatsDatabase.cs`)**:
   * Uses WAL mode (`PRAGMA journal_mode=WAL`).
   * Tables: `traffic_hourly`, `website_hourly`, `connection_history`, `quota_usage`, `blocker_log`.
   * Share percentages in `GetTopApps` and `GetTopWebsites` MUST divide by the full range total (`COALESCE(SUM(...), 0)`) and clamp to `[0.0, 100.0]`.

---

## 3. Step-by-Step Build & Verification Workflow

### Step 3.1 — Restore, Build & Run Automated Test Suite
On this machine (if offline or behind corporate CRL-checking firewall, pass the local NuGet cache):

```powershell
Set-Location D:\free\net_limiting

# Fast restore (use --source "$env:USERPROFILE\.nuget\packages" if NuGet TLS revocation is slow)
dotnet restore NetLimiterPro.sln --source "$env:USERPROFILE\.nuget\packages"

# Build entire solution — MUST succeed with 0 Warnings, 0 Errors
dotnet build NetLimiterPro.sln --no-restore

# Run verification suite — ALL tests must pass (currently 42/42)
dotnet run --project tests\NetLimiterPro.Tests\NetLimiterPro.Tests.csproj --no-build
```

> **Whenever you add a new core feature** (rule matcher, filter, stats query, packet parser, updater logic, etc.), add corresponding assertions in `tests/NetLimiterPro.Tests/Program.cs` and confirm `0 failed`.

### Step 3.2 — Build Local Self-Contained Release Binaries
```powershell
powershell -ExecutionPolicy Bypass -File D:\free\net_limiting\build-release.ps1
```
This produces in `D:\free\net_limiting\Release\`:
* `NetLimiterPro-Portable\` — Ready-to-run portable folder (`NetLimiterPro.exe`, `WinDivert.dll`, `WinDivert64.sys`, `Data\`)
* `NetLimiterPro-Portable-win-x64.zip` — Portable distribution archive
* `NetLimiterPro-Setup.exe` — Self-contained Windows Setup Wizard with embedded `payload.zip`

> **Note:** If a previous `NetLimiterPro.exe` is currently open and running out of `Release\NetLimiterPro-Portable\`, close it from the System Tray (*Right-click tray icon -> Exit NetLimiter Pro*) before rebuilding so the `.exe` is not file-locked.

### Step 3.3 — Visual UI Verification (Works Even in Headless / Non-Interactive Sessions!)
Because WPF hardware capture fails in headless/locked Windows sessions (and Windows UIPI blocks non-elevated screenshot tools on elevated windows), `NetLimiterPro.exe` has a built-in diagnostic render flag:

```powershell
$exe = "D:\free\net_limiting\Release\NetLimiterPro-Portable\NetLimiterPro.exe"

# Activity tab (Light mode)
Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) `
  -ArgumentList '--screenshot="D:\free\net_limiting\docs\screenshots\activity-light.png" --tab=0' -Wait

# Activity tab (Dark mode)
Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) `
  -ArgumentList '--screenshot="D:\free\net_limiting\docs\screenshots\activity-dark.png" --tab=0 --dark' -Wait

# Stats tab (tab index 5: 0=Activity, 1=Blocker, 2=Rules, 3=Filters, 4=Quotas, 5=Stats, 6=History, 7=Tools)
Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) `
  -ArgumentList '--screenshot="D:\free\net_limiting\docs\screenshots\stats.png" --tab=5' -Wait
```
Always open and visually inspect the generated PNGs to catch clipping, overlapping toolbar controls, dark-mode contrast issues, or bad number formatting!
*(If you ran `--dark` against the portable `Data\settings.json`, remember to verify `DarkMode` is reset to `false` if you don't want dark mode persisted as default.)*

### Step 3.4 — Live Engine & REST API Smoke Test (Optional When Running Elevated)
If `NetLimiterPro.exe` is running (especially as Administrator with WinDivert active), verify live telemetry via the embedded local API:

```powershell
# Engine mode, live DL/UL rates, active connections & rule counts
Invoke-RestMethod -Uri "http://localhost:9780/api/status"

# Verify WinDivert kernel driver is RUNNING (when elevated)
sc.exe query WinDivert

# Inspect active rules and stats
Invoke-RestMethod -Uri "http://localhost:9780/api/rules"
Invoke-RestMethod -Uri "http://localhost:9780/api/stats"
```
> If testing live Blocker or Bandwidth Limiter rules on `curl.exe` via `POST /api/blocker` or `POST /api/limit`, **always disable/remove your temporary test rule afterward**.

---

## 4. Step-by-Step Version Bump, Git Push & GitHub Release Procedure

Follow these exact steps every time you release a new version (example: bumping `5.6.0` -> `5.7.0`):

### Step 4.1 — Update Version Numbers (6 Places)
Update the version consistently in all of these files:
1. `src/NetLimiterPro.Core/NetLimiterPro.Core.csproj` -> `<Version>5.7.0.0</Version>`
2. `src/NetLimiterPro.App/NetLimiterPro.App.csproj` -> `<Version>`, `<AssemblyVersion>`, `<FileVersion>` (`5.7.0.0`)
3. `src/NetLimiterPro.Installer/NetLimiterPro.Installer.csproj` -> `<Version>5.7.0.0</Version>`
4. `src/NetLimiterPro.Installer/SetupEngine.cs` -> `DisplayName` (`NetLimiter Pro 5.7`) & `DisplayVersion` (`5.7.0`)
5. `src/NetLimiterPro.Installer/SetupWindow.xaml` -> Title, sidebar badge, welcome & launch text (`5.7`)
6. `src/NetLimiterPro.App/MainWindow.xaml` -> Window `Title` (`NetLimiter Pro 5.7 — ...`)
7. Update `.github/workflows/release.yml` release notes section with the changelog for the new version (and update `README.md` if new user-facing features or screenshots were added).

### Step 4.2 — Build, Test & Package Locally
```powershell
Set-Location D:\free\net_limiting
dotnet build NetLimiterPro.sln --no-restore
dotnet run --project tests\NetLimiterPro.Tests\NetLimiterPro.Tests.csproj --no-build
powershell -ExecutionPolicy Bypass -File .\build-release.ps1
```
Confirm:
* `0 Warning(s)`, `0 Error(s)`
* `0 failed` in `NetLimiterPro.Tests`
* `Release\NetLimiterPro-Setup.exe` and `Release\NetLimiterPro-Portable-win-x64.zip` are freshly created.

### Step 4.3 — Check Git Status & Push Code + Version Tag
Make sure `.gitignore` keeps `Release/`, `bin/`, `obj/`, `native/local_feed/`, `Data/`, and `*.db` **out** of Git history (GitHub rejects files >100 MB in git push — release binaries belong ONLY on GitHub Releases!).

```powershell
Set-Location D:\free\net_limiting
git status --short
git add -A
git commit -m "Release v5.7.0: <concise summary of changes>"
git push origin main

# Create and push the semver tag — THIS TRIGGERS GITHUB ACTIONS AUTOMATICALLY!
git tag -f v5.7.0
git push origin v5.7.0
```
*(If a transient OpenSSL/VPN network hiccup occurs on `git push`, simply retry `git push origin main` / `git push origin v5.7.0`.)*

### Step 4.4 — Wait for & Verify GitHub Actions Cloud Release
Pushing any `v*` tag automatically triggers **`.github/workflows/release.yml`** on GitHub's `windows-latest` runner, which:
1. Installs `.NET 10 SDK`
2. Builds Release & runs all `NetLimiterPro.Tests`
3. Publishes self-contained `NetLimiterPro-Portable-win-x64.zip` & `NetLimiterPro-Setup.exe`
4. Publishes the official **Latest GitHub Release** (`draft = false`, `--latest`) with both binaries attached!

> **Why GitHub Actions instead of local upload?** Local corporate VPNs/proxies often drop large direct POST streams to `uploads.github.com`. Building and publishing via `.github/workflows/release.yml` is faster, 100% reproducible from source, and never fails due to local upload firewalls.

Verify the workflow run and public release after ~90 seconds:

```powershell
[System.Net.ServicePointManager]::SecurityProtocol = [System.Net.SecurityProtocolType]::Tls12

# 1. Check latest GitHub Actions run status -> MUST be status=completed, conclusion=success
$runs = Invoke-RestMethod -Uri "https://api.github.com/repos/basembahy/NetLimiterFree/actions/runs?per_page=3" -Headers @{ "User-Agent" = "NetLimiterFree" }
$runs.workflow_runs | Select-Object id, head_branch, status, conclusion, html_url | Format-Table -AutoSize

# 2. Check PUBLIC unauthenticated /releases/latest -> MUST be tag_name=v5.7.0, draft=False, with BOTH assets!
$latest = Invoke-RestMethod -Uri "https://api.github.com/repos/basembahy/NetLimiterFree/releases/latest" -Headers @{ "User-Agent" = "NetLimiterFree" }
Write-Output "Tag: $($latest.tag_name) | Draft: $($latest.draft) | URL: $($latest.html_url)"
$latest.assets | Select-Object name, @{N='SizeMB';E={[math]::Round($_.size/1MB,2)}}, browser_download_url | Format-Table -AutoSize
```

Confirm BOTH direct download links in `README.md` resolve to the newly published version:
* `https://github.com/basembahy/NetLimiterFree/releases/latest/download/NetLimiterPro-Setup.exe`
* `https://github.com/basembahy/NetLimiterFree/releases/latest/download/NetLimiterPro-Portable-win-x64.zip`

---

## 5. Quick Troubleshooting Reference

| Symptom | Cause & Fix |
|---|---|
| `curl.exe` fails with `CRYPT_E_REVOCATION_OFFLINE` on Windows | Pass `--ssl-no-revoke` to `curl.exe`, or use PowerShell `Invoke-RestMethod` with `[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12`. |
| `dotnet restore` times out against `api.nuget.org` | Pass `--source "$env:USERPROFILE\.nuget\packages" --source "D:\free\net_limiting\native\local_feed"` for instant offline restore. |
| `Release\NetLimiterPro-Portable\NetLimiterPro.exe` access denied during build | Close the running NetLimiter Pro app from the System Tray before running `build-release.ps1`. |
| GitHub Release shows `404` on `/releases/latest` after workflow succeeds | Check `/releases` (authenticated) for `draft=True` (happens if a tag was deleted and recreated over an existing draft); publish via `gh release edit <tag> --draft=false --latest` or `PATCH /releases/{id}`. |
| App launches in `MonitorFallback` instead of `WinDivertKernel` | Process is not elevated as Administrator, or `WinDivert.dll` / `WinDivert64.sys` are missing beside `NetLimiterPro.exe`. Click **Restart as Administrator** in the banner. |
