$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$releaseRoot = Join-Path $root "Release"
$appOutDir = Join-Path $releaseRoot "NetLimiterPro-Portable"
$stageDir = Join-Path $root "obj\release-stage\NetLimiterPro-Portable"
$payloadZip = Join-Path $root "src\NetLimiterPro.Installer\Payload\payload.zip"
$installerOut = Join-Path $root "src\NetLimiterPro.Installer\bin\Release\publish"
$localNuget = Join-Path $env:USERPROFILE ".nuget\packages"
$localFeed = Join-Path $root "native\local_feed"

Write-Host "=== 1. Preparing clean staging directory ===" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $releaseRoot | Out-Null
if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
New-Item -ItemType Directory -Force -Path (Split-Path $payloadZip -Parent) | Out-Null

Write-Host "=== 2. Publishing NetLimiterPro.App (Self-Contained Single-File Windows x64) ===" -ForegroundColor Cyan
dotnet publish (Join-Path $root "src\NetLimiterPro.App\NetLimiterPro.App.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:RuntimeFrameworkVersion=10.0.8 `
    -p:TargetLatestRuntimePatch=false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false `
    --source $localNuget --source $localFeed `
    -o $stageDir
if ($LASTEXITCODE -ne 0) { throw "Publish NetLimiterPro.App failed!" }
$scMode = $true

# Ensure WinDivert 2.2.2 signed binaries sit cleanly beside NetLimiterPro.exe
Copy-Item (Join-Path $root "native\windivert\WinDivert-2.2.2-A\x64\WinDivert.dll") $stageDir -Force
Copy-Item (Join-Path $root "native\windivert\WinDivert-2.2.2-A\x64\WinDivert64.sys") $stageDir -Force
Copy-Item (Join-Path $root "native\windivert\WinDivert-2.2.2-A\LICENSE") (Join-Path $stageDir "WinDivert-LICENSE.txt") -Force

# Populate clean default Data folder inside staged package
New-Item -ItemType Directory -Force -Path (Join-Path $stageDir "Data\logs") | Out-Null

# Remove any leftover pdb files
Get-ChildItem $stageDir -Filter *.pdb | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "=== 3. Creating Embedded Installer Payload & Portable Release ZIP ===" -ForegroundColor Cyan
if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
$portableZip = Join-Path $releaseRoot "NetLimiterPro-Portable-win-x64.zip"
if (Test-Path $portableZip) { Remove-Item $portableZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $payloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Copy-Item $payloadZip $portableZip -Force
Write-Host "Payload & Portable ZIP created: $((Get-Item $payloadZip).Length) bytes"

Write-Host "=== 4. Publishing Windows Installer (NetLimiterPro-Setup.exe) ===" -ForegroundColor Cyan
if (Test-Path $installerOut) { Remove-Item $installerOut -Recurse -Force }
if ($scMode) {
    dotnet publish (Join-Path $root "src\NetLimiterPro.Installer\NetLimiterPro.Installer.csproj") `
        -c Release -r win-x64 --self-contained true `
        -p:RuntimeFrameworkVersion=10.0.8 `
        -p:TargetLatestRuntimePatch=false `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none -p:DebugSymbols=false `
        --source $localNuget --source $localFeed `
        -o $installerOut
} else {
    dotnet publish (Join-Path $root "src\NetLimiterPro.Installer\NetLimiterPro.Installer.csproj") `
        -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true `
        -p:DebugType=none -p:DebugSymbols=false `
        --source $localNuget `
        -o $installerOut
}
if ($LASTEXITCODE -ne 0) { throw "Publish NetLimiterPro.Installer failed!" }

Copy-Item (Join-Path $installerOut "NetLimiterPro-Setup.exe") (Join-Path $releaseRoot "NetLimiterPro-Setup.exe") -Force

Write-Host "=== 5. Updating Release\NetLimiterPro-Portable (preserving Data\) ===" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $appOutDir, (Join-Path $appOutDir "Data\logs") | Out-Null
try {
    Get-ChildItem $stageDir -File | ForEach-Object {
        Copy-Item $_.FullName (Join-Path $appOutDir $_.Name) -Force
    }
    Write-Host "Updated $appOutDir successfully." -ForegroundColor Green
} catch {
    Write-Warning "Could not overwrite running files in $appOutDir ($($_.Exception.Message)). NetLimiterPro-Setup.exe and NetLimiterPro-Portable-win-x64.zip are fully up to date."
}

# Preserve existing Data\ from legacy folder if present and target Data is empty
$dataDir = Join-Path $appOutDir "Data"
$legacyData = Join-Path $releaseRoot "NetLimiterPro-App\Data"
if ((Test-Path $legacyData) -and !(Test-Path (Join-Path $dataDir "stats.db"))) {
    Get-ChildItem $legacyData -File -ErrorAction SilentlyContinue | ForEach-Object {
        try { Copy-Item $_.FullName $dataDir -Force } catch {}
    }
}

# Create README.txt in Release folder
@"
NetLimiter Pro 5.7.1 — Windows Desktop Application & Installer
============================================================

CONTENTS OF THIS RELEASE FOLDER:
1. NetLimiterPro-Setup.exe
   -> Standard Windows Setup Wizard (.exe).
      Double-click to install NetLimiter Pro into Program Files, create Desktop &
      Start Menu shortcuts (auto-elevated for kernel packet shaping), configure
      the Data directory, optionally install the Windows Background Service, and
      register an Uninstaller in Windows Settings -> Apps -> Installed apps.

2. NetLimiterPro-App\
   -> Ready-to-run Windows Application folder containing:
      - NetLimiterPro.exe      (Main Desktop Application)
      - WinDivert.dll          (WinDivert 2.2.2 library)
      - WinDivert64.sys        (Microsoft-signed WinDivert 2.2.2 kernel driver)
      - Data\                  (Config, Rules, Filters, Zones, SQLite Stats DB & Logs)

REQUIREMENTS:
- Windows 10 or Windows 11 (64-bit x64)
- Run as Administrator to engage the WinDivert 2.2 kernel packet shaper for live
  per-app / per-connection Bandwidth Limiting, Interactive Blocker "Ask" Firewall,
  Priority QoS, and Data Quota blocking. (Standard user mode supports live monitoring.)

INCLUDED PRO FEATURES:
- Real-Time Activity Monitor (Hierarchical App -> Connection TreeGrid + Live Charts)
- Bandwidth Limiter (Per-App, Per-Connection, Per-Filter & Global DL/UL Speed Caps)
- Interactive Blocker Firewall (Normal / Ask Mode Popups / Block All / Allow All + Windows Firewall Sync)
- Priority QoS Engine (Critical / High / Normal / Low)
- Data Quota Manager (Hourly / Daily / Weekly / Monthly Data Caps with Auto-Block / Fallback Limit)
- Rule Scheduler (Day-of-Week & Time-Window Automation)
- Advanced Filter Editor & Custom Network Zones (CIDR, IP Ranges, Port Ranges, Wildcards)
- Long-Term SQLite Traffic Statistics & Audited Connection History + CSV Export
- Built-in Network Tools: WHOIS Lookup, Traceroute, Ping
- Remote Web Administration Dashboard & JSON REST API (http://localhost:9780)
- User Rights & Admin PIN Access Control Lock + Light / Dark Themes + System Tray
"@ | Set-Content (Join-Path $releaseRoot "README.txt") -Encoding UTF8

Write-Host "`n=== BUILD COMPLETE ===" -ForegroundColor Green
Get-ChildItem $releaseRoot | Select-Object Name, Length
Write-Host "`n--- NetLimiterPro-App contents ---" -ForegroundColor Cyan
Get-ChildItem $appOutDir | Select-Object Name, Length
