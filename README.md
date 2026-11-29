# NetLimiter Free (NetLimiter Pro Clone for Windows)

A native, open-source **Windows Desktop Network Monitor, Per-App Bandwidth Limiter, Priority QoS, Data Quota Manager, and Interactive Firewall** inspired by **NetLimiter 5 Pro** — built with C#, WPF (.NET), SQLite, and the Microsoft-signed **WinDivert 2.2.2** kernel packet driver.

---

## Direct Download (Windows 10 / 11 x64)

No runtime installation required — both downloads are **100% self-contained Windows x64 binaries** with all features unlocked:

| Edition | Download Link | Description |
|---|---|---|
| **Windows Installer** *(Recommended)* | **[Download NetLimiterPro-Setup.exe](https://github.com/basembahy/NetLimiterFree/releases/latest/download/NetLimiterPro-Setup.exe)** | Standard Windows Setup Wizard — installs to Program Files, creates Desktop & Start Menu shortcuts, enables automatic background startup on boot, and registers an Uninstaller in Windows Installed Apps. |
| **Portable Edition (ZIP)** | **[Download NetLimiterPro-Portable-win-x64.zip](https://github.com/basembahy/NetLimiterFree/releases/latest/download/NetLimiterPro-Portable-win-x64.zip)** | Extract anywhere and run `NetLimiterPro.exe` (no installation needed). Automatically registers itself to keep running in the System Tray and start with Windows. |
| **All Releases & Changelog** | **[View GitHub Releases](https://github.com/basembahy/NetLimiterFree/releases)** | Browse all versions and release notes. |

> **Tip:** Run as **Administrator** (or launch via the installer's Desktop/Start Menu shortcut) to activate the **WinDivert 2.2 Kernel Engine** for real-time bandwidth throttling, interactive firewall blocking, Priority QoS, and data quota enforcement. Once launched elevated once, Windows automatically starts it silently in the background tray on every reboot with zero UAC prompts.

---

## Screenshots

### Activity Monitor (Light Theme)
![NetLimiter Activity Monitor — Light Theme](docs/screenshots/activity-light.png)

### Activity Monitor (Dark Theme)
![NetLimiter Activity Monitor — Dark Theme](docs/screenshots/activity-dark.png)

### Traffic Statistics (By Application & By Website / Domain)
![NetLimiter Stats Window](docs/screenshots/stats.png)

---

## Included Features (Full Pro Feature Parity)

* **Real-Time Activity Monitor**: Hierarchical `This Computer -> Applications -> Active Connections` TreeGrid with real Windows `.exe` icons, live Download/Upload rates & proportional bars, inline DL/UL Limit checkboxes & editable speed caps, inline Priority toggles, and inline Blocker switches.
* **Kernel Bandwidth Limiter (Token Bucket & Virtual-Clock Pacer)**: Set exact Download/Upload speed caps per application, per connection, per custom filter, or globally across the entire PC (`B/s`, `KB/s`, `MB/s`, `Kbps`, `Mbps`).
* **Interactive Firewall Blocker**: `Normal`, `Ask Mode` (bottom-right interactive Allow/Deny popup with countdown timer, digital signature status, and rule scope), `Block All`, `Allow All`, event log, and optional Windows Defender Firewall synchronization.
* **Priority QoS**: Prioritize critical traffic (`Critical`, `High`, `Normal`, `Low`) over background downloads.
* **Data Volume Quotas**: Set Hourly, Daily, Weekly, or Monthly data caps per app or filter with automatic Block, Fallback Speed Limit, or Notify actions when exceeded.
* **Rule Scheduler**: Automatically enable/disable limits, blockers, priorities, and quotas by day-of-week and time-of-day windows.
* **Advanced Filter Editor & Custom Network Zones**: Build multi-condition AND/OR traffic filters (App path/wildcard, Windows Service, IP/CIDR/Range, Port Range, Protocol, Direction, Zone, `Ignore Limits`, `Ignore Traffic`) plus custom subnet zones.
* **Long-Term SQLite Traffic Statistics (Auto-Refreshing Every 5s)**:
  * Automatically refreshes immediately on opening the **Stats** tab and updates live every **5 seconds** while open.
  * **By Application**: Real app logos, hidden-by-default Executable Path (toggleable anytime via `Show Paths`), interactive time-series bar chart, and visual `0-100%` Share progress bars.
  * **By Website / Domain**: Real domain tracking via TLS SNI (HTTPS), HTTP `Host:` headers, and Reverse DNS with visual `0-100%` Share bars and WHOIS/Traceroute/Block actions.
  * Press **Ctrl+Shift+S** or click the camera to save a PNG to `Data/screenshots` and copy it to the clipboard. **Print Screen** and **Win+Shift+S** use your Windows capture settings.
* **Built-in GitHub Auto-Updater (`⬆ Check for Updates`)**: Automatically checks GitHub Releases in the background, notifies you when a newer version is available, and offers 1-click download & install right from the top header menu (preserving your `Data\` rules & statistics for both Installed and Portable editions).
* **Audited Connection History**: Searchable SQLite log of past connections with protocol, remote IP/hostname, port, zone, bytes transferred, and firewall status.
* **Built-in Network Tools & Remote Web Administration**:
  * Real **WHOIS** (RFC 3912 with referral following), **Traceroute**, and **Ping** utilities.
  * Embedded **Remote Web Dashboard & JSON REST API** (`http://localhost:9780/`) with optional API Key / Basic Auth.
  * **User Rights & Admin PIN Access Control** lock to protect rule/setting modifications.
* **Always-On Background Tray & Auto-Start**: Closing the window minimizes smoothly to the System Tray and automatically starts silently in the background on Windows boot (configurable in **Options**).

---

## Build from Source

### Prerequisites
* Windows 10/11 (x64)
* [.NET 10 SDK](https://dotnet.microsoft.com/download)

### Commands
```powershell
# Build solution & run verification test suite (38 tests)
dotnet build NetLimiterPro.sln
dotnet run --project tests\NetLimiterPro.Tests\NetLimiterPro.Tests.csproj

# Build self-contained Portable folder, Portable ZIP, and Windows Setup Installer (.exe)
powershell -ExecutionPolicy Bypass -File .\build-release.ps1
```

Outputs are created in `Release\`:
* `Release\NetLimiterPro-Setup.exe`
* `Release\NetLimiterPro-Portable-win-x64.zip`
* `Release\NetLimiterPro-Portable\`

---

## License & Third-Party Components
* Uses [WinDivert 2.2.2](https://reqrypt.org/windivert.html) (LGPL-3.0 / GPL-2.0) for signed Windows kernel packet interception.
