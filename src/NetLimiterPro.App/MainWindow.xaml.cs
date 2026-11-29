using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using System.Windows.Threading;
using NetLimiterPro.App.Dialogs;
using NetLimiterPro.App.Helpers;
using NetLimiterPro.App.ViewModels;
using NetLimiterPro.Core.Engine;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Remote;
using NetLimiterPro.Core.Tools;
using NetLimiterPro.Core.Updates;
using NetLimiterPro.Core.Utilities;
using WinForms = System.Windows.Forms;

namespace NetLimiterPro.App;

public partial class MainWindow : Window
{
    private readonly NetworkMonitorService _monitor;
    private readonly RemoteAdminServer _remoteServer;
    private readonly GitHubUpdateService _updater = new();
    private readonly DispatcherTimer _statsAutoRefreshTimer;
    private readonly DispatcherTimer _backgroundUpdateTimer;
    private readonly ObservableCollection<ActivityRowItem> _activityRows = new();
    private readonly Dictionary<string, ActivityRowItem> _rowLookup = new();
    private readonly HashSet<string> _expandedAppKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<StatsAppDisplayRow> _statsAppRows = new();
    private readonly ObservableCollection<StatsWebsiteDisplayRow> _statsWebsiteRows = new();
    private readonly Dictionary<string, StatsAppDisplayRow> _statsAppRowMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StatsWebsiteDisplayRow> _statsWebsiteRowMap = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastStatsRefreshUtc = DateTime.MinValue;

    private WinForms.NotifyIcon? _trayIcon;
    private SystemActivitySnapshot _lastSnapshot = new();
    private string _selectedRowId = "ROOT_COMPUTER";
    private string _activityChipMode = "All";
    private string? _activityCustomFilterId;
    private string _searchText = "";
    private bool _isUiLocked;
    private bool _isInitializing = true;
    private bool _forceRealExit;
    private bool _isCheckingUpdates;
    private string? _notifiedUpdateTag;
    private UpdateCheckResult? _cachedAvailableUpdate;
    private string? _activeStatsAppFilter;
    private string? _activeStatsWebFilter;
    private string? _activeStatsFilterDisplay;

    // Display helper projections for secondary grids
    private sealed class RuleDisplayRow
    {
        public TrafficRule Raw { get; init; } = null!;
        public string Id => Raw.Id;
        public bool IsEnabled => Raw.IsEnabled;
        public string Name => Raw.Name;
        public RuleType RuleType => Raw.RuleType;
        public TrafficDirection Direction => Raw.Direction;
        public string AppName => Raw.IsGlobalComputerRule ? "This Computer (All)" : (Raw.AppName ?? Raw.AppPath ?? "(Filter)");
        public string Zone => Raw.Zone == NetworkZone.Custom ? (Raw.CustomZoneName ?? "Custom") : Raw.Zone.ToString();
        public string ValueSummary => Raw.RuleType switch
        {
            RuleType.Limit => FormatHelper.FormatSpeed(Raw.LimitBytesPerSec),
            RuleType.Blocker => Raw.BlockerAction.ToString(),
            RuleType.Priority => Raw.PriorityLevel.ToString(),
            RuleType.Quota => $"{FormatHelper.FormatBytes(Raw.QuotaLimitBytes)} / {Raw.QuotaPeriod}",
            _ => ""
        };
        public string ScheduleSummary => Raw.Schedule.Summary;
        public string ActiveStatus => !Raw.IsEnabled ? "Disabled" : Raw.IsCurrentlyScheduledActive ? "Active" : "Scheduled Off";
        public long HitCount => Raw.HitCount;
    }

    private sealed class QuotaDisplayRow
    {
        public QuotaStatus Raw { get; init; } = null!;
        public string RuleId => Raw.RuleId;
        public string RuleName => Raw.RuleName;
        public string TargetDisplay => Raw.TargetDisplay;
        public QuotaPeriod Period => Raw.Period;
        public TrafficDirection Direction => Raw.Direction;
        public double Percent => Raw.Percent;
        public string UsageText => $"{FormatHelper.FormatBytes(Raw.UsedBytes)} / {FormatHelper.FormatBytes(Raw.LimitBytes)} ({Raw.Percent:0.0}%)";
        public Brush ProgressBrush => Raw.Percent >= 100 ? Brushes.Crimson : Raw.Percent >= 75 ? Brushes.DarkOrange : Brushes.ForestGreen;
        public QuotaExceedAction ExceedAction => Raw.ExceedAction;
        public string ResetsInText
        {
            get
            {
                var rem = Raw.PeriodEndUtc - DateTime.UtcNow;
                if (rem.TotalHours >= 24) return $"{(int)rem.TotalDays}d {rem.Hours}h";
                if (rem.TotalMinutes >= 60) return $"{(int)rem.TotalHours}h {rem.Minutes}m";
                return $"{Math.Max(1, (int)rem.TotalMinutes)}m";
            }
        }
    }

    private sealed class ZoneDisplayRow
    {
        public CustomZone Raw { get; init; } = null!;
        public string Name => Raw.Name;
        public string CidrsText => string.Join(", ", Raw.Cidrs);
        public string Description => Raw.Description;
        public bool IsTrusted => Raw.IsTrusted;
    }

    private sealed class StatsAppDisplayRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string RowKey { get; init; } = "";
        public AppStatsSummary Raw { get; private set; } = null!;
        public ImageSource Icon { get; private set; } = null!;
        public string AppName => Raw.AppName;
        public string AppPath => Raw.AppPath;
        public string DlFormatted => FormatHelper.FormatBytes(Raw.DownloadBytes);
        public string UlFormatted => FormatHelper.FormatBytes(Raw.UploadBytes);
        public string TotalFormatted => FormatHelper.FormatBytes(Raw.TotalBytes);
        public double SharePercent => Math.Clamp(Raw.SharePercent, 0.0, 100.0);
        public string ShareFormatted => $"{SharePercent.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}%";

        public void UpdateFrom(AppStatsSummary raw)
        {
            bool pathChanged = Raw == null || !string.Equals(Raw.AppPath, raw.AppPath, StringComparison.OrdinalIgnoreCase);
            Raw = raw;
            if (pathChanged || Icon == null)
            {
                Icon = IconCache.GetExecutableIcon(raw.AppPath);
                OnChanged(nameof(Icon));
            }
            OnChanged(nameof(AppName));
            OnChanged(nameof(AppPath));
            OnChanged(nameof(DlFormatted));
            OnChanged(nameof(UlFormatted));
            OnChanged(nameof(TotalFormatted));
            OnChanged(nameof(SharePercent));
            OnChanged(nameof(ShareFormatted));
        }

        private void OnChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    private sealed class StatsWebsiteDisplayRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string RowKey { get; init; } = "";
        public WebsiteStatsSummary Raw { get; private set; } = null!;
        public ImageSource Icon { get; private set; } = null!;
        public string HostKey => Raw.HostKey;
        public string DisplayHost => Raw.DisplayHost;
        public string SampleIp => Raw.SampleIp;
        public string IpHint => !string.IsNullOrEmpty(Raw.SampleIp) && !Raw.SampleIp.Equals(Raw.DisplayHost, StringComparison.OrdinalIgnoreCase)
            ? $"({Raw.SampleIp})" : "";
        public string DlFormatted => FormatHelper.FormatBytes(Raw.DownloadBytes);
        public string UlFormatted => FormatHelper.FormatBytes(Raw.UploadBytes);
        public string TotalFormatted => FormatHelper.FormatBytes(Raw.TotalBytes);
        public double SharePercent => Math.Clamp(Raw.SharePercent, 0.0, 100.0);
        public string ShareFormatted => $"{SharePercent.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}%";

        public void UpdateFrom(WebsiteStatsSummary raw)
        {
            bool hostChanged = Raw == null || !string.Equals(Raw.DisplayHost, raw.DisplayHost, StringComparison.OrdinalIgnoreCase);
            Raw = raw;
            if (hostChanged || Icon == null)
            {
                Icon = IconCache.GetWebsiteBadgeIcon(raw.DisplayHost);
                OnChanged(nameof(Icon));
            }
            OnChanged(nameof(DisplayHost));
            OnChanged(nameof(SampleIp));
            OnChanged(nameof(IpHint));
            OnChanged(nameof(DlFormatted));
            OnChanged(nameof(UlFormatted));
            OnChanged(nameof(TotalFormatted));
            OnChanged(nameof(SharePercent));
            OnChanged(nameof(ShareFormatted));
        }

        private void OnChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    private sealed class HistoryDisplayRow
    {
        public ConnectionHistoryRecord Raw { get; init; } = null!;
        public string EndTimeLocal => Raw.EndTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        public string AppName => Raw.AppName;
        public string Protocol => Raw.Protocol;
        public string RemoteIp => Raw.RemoteIp;
        public string RemoteHost => Raw.RemoteHost;
        public int RemotePort => Raw.RemotePort;
        public string Zone => Raw.Zone;
        public string DlFormatted => FormatHelper.FormatBytes(Raw.DownloadBytes);
        public string UlFormatted => FormatHelper.FormatBytes(Raw.UploadBytes);
        public string Action => Raw.Action;
    }

    public MainWindow(NetworkMonitorService monitor, RemoteAdminServer remoteServer)
    {
        InitializeComponent();
        _monitor = monitor;
        _remoteServer = remoteServer;

        GridActivity.ItemsSource = _activityRows;
        GridStatsApps.ItemsSource = _statsAppRows;
        GridStatsWebsites.ItemsSource = _statsWebsiteRows;
        InitializeUiFromSettings();
        SetupSystemTray();

        _monitor.SnapshotUpdated += OnSnapshotUpdated;
        _monitor.BlockerAskRequested += OnBlockerAskRequested;
        _monitor.BlockerEventLogged += _ => Dispatcher.BeginInvoke(RefreshBlockerTab);
        _monitor.QuotaExceeded += q => Dispatcher.BeginInvoke(() => ShowTrayBalloon("Quota Exceeded", $"{q.RuleName}: reached {FormatHelper.FormatBytes(q.LimitBytes)} ({q.ExceedAction})"));
        _monitor.Config.ConfigChanged += () => Dispatcher.BeginInvoke(RefreshAllSecondaryTabs);

        _isInitializing = false;

        // Live 5-second auto-refresh timer for the Stats tab.
        // Never stops itself when minimized/hidden; skips inactive ticks and resumes automatically on restore.
        _statsAutoRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _statsAutoRefreshTimer.Tick += (_, _) =>
        {
            if (MainTabs.SelectedIndex == 5 && IsVisible && WindowState != WindowState.Minimized)
                RefreshStatsTab();
        };
        _statsAutoRefreshTimer.Start();

        StateChanged += (_, _) => EnsureStatsLiveRefreshIfOpen();
        IsVisibleChanged += (_, _) => EnsureStatsLiveRefreshIfOpen();
        Activated += (_, _) =>
        {
            if (!_isInitializing && MainTabs.SelectedIndex == 5 && (DateTime.UtcNow - _lastStatsRefreshUtc).TotalSeconds >= 2.0)
                RefreshStatsTab();
        };

        // Periodic background GitHub update check (every 12 hours + once ~6s after startup)
        _backgroundUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        _backgroundUpdateTimer.Tick += async (_, _) => await CheckForUpdatesInteractiveAsync(userInitiated: false);
        _backgroundUpdateTimer.Start();

        Loaded += async (_, _) =>
        {
            if (_monitor.Config.Settings.AutoCheckUpdates)
            {
                await Task.Delay(6000);
                await CheckForUpdatesInteractiveAsync(userInitiated: false);
            }
        };

        // Render initial snapshot & populate all tabs immediately
        ApplySnapshotToUi(_monitor.LatestSnapshot);
        RefreshAllSecondaryTabs();
        RefreshStatsTab();
        RefreshHistoryTab();
        RefreshToolsRemoteAndDiagnostics();
    }

    private void InitializeUiFromSettings()
    {
        var s = _monitor.Config.Settings;
        TxtMachineName.Text = Environment.MachineName;

        TglBlocker.IsChecked = s.BlockerEnabled;
        TglLimiter.IsChecked = s.LimiterEnabled;
        TglPriority.IsChecked = s.PriorityEnabled;
        TglQuotas.IsChecked = s.QuotasEnabled;
        TglScheduler.IsChecked = s.SchedulerEnabled;
        MenuDarkMode.IsChecked = s.DarkMode;
        MenuShowInfo.IsChecked = s.ShowInfoPanel;
        MenuShowOffline.IsChecked = s.ShowOfflineApps;
        BtnTheme.Content = s.DarkMode ? "☀" : "🌙";

        SelectComboByTag(CmbSpeedUnit, s.SpeedUnit.ToString());
        SelectComboByTag(CmbBlockerMode, s.BlockerMode.ToString());

        SetInfoPanelVisible(s.ShowInfoPanel);
        _isUiLocked = s.AccessControlEnabled && !string.IsNullOrEmpty(s.AdminPinHash);
        UpdateLockButtonVisual();
        PopulateActivityCustomFilters();
    }

    private void SetupSystemTray()
    {
        try
        {
            _trayIcon = new WinForms.NotifyIcon
            {
                Text = "NetLimiter Pro 5.7",
                Visible = true
            };

            string exePath = Environment.ProcessPath ?? "";
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            else
                _trayIcon.Icon = System.Drawing.SystemIcons.Shield;

            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("Open NetLimiter Pro", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
            menu.Items.Add("Check for Updates...", null, (_, _) => Dispatcher.Invoke(() => { RestoreFromTray(); _ = CheckForUpdatesInteractiveAsync(userInitiated: true); }));
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("Toggle Blocker", null, (_, _) => Dispatcher.Invoke(() => { TglBlocker.IsChecked = !(TglBlocker.IsChecked == true); MasterToggle_Changed(this, new RoutedEventArgs()); }));
            menu.Items.Add("Toggle Limiter", null, (_, _) => Dispatcher.Invoke(() => { TglLimiter.IsChecked = !(TglLimiter.IsChecked == true); MasterToggle_Changed(this, new RoutedEventArgs()); }));
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("Exit NetLimiter Pro", null, (_, _) => Dispatcher.Invoke(ExitCompletely));

            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
        }
        catch { }
    }

    private void ShowTrayBalloon(string title, string text)
    {
        try { _trayIcon?.ShowBalloonTip(4000, title, text, WinForms.ToolTipIcon.Info); } catch { }
    }

    private void RestoreFromTray()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Activate();
        EnsureStatsLiveRefreshIfOpen();
    }

    private void EnsureStatsLiveRefreshIfOpen()
    {
        if (!_isInitializing && MainTabs.SelectedIndex == 5 && IsVisible && WindowState != WindowState.Minimized)
        {
            if (!_statsAutoRefreshTimer.IsEnabled)
                _statsAutoRefreshTimer.Start();
            RefreshStatsTab();
        }
    }

    private void ExitCompletely()
    {
        _forceRealExit = true;
        _statsAutoRefreshTimer.Stop();
        _backgroundUpdateTimer.Stop();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        ((App)Application.Current).ShutdownCleanly();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (!_forceRealExit && _monitor.Config.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            ShowTrayBalloon("NetLimiter Pro", "Still protecting and monitoring your network in the System Tray.");
            return;
        }
        ExitCompletely();
    }

    private void OnSnapshotUpdated(SystemActivitySnapshot snapshot)
    {
        Dispatcher.BeginInvoke(() => ApplySnapshotToUi(snapshot));
    }

    private void OnBlockerAskRequested(BlockerAskRequest req)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var popup = new BlockerAskWindow(req, (r, dec) => _monitor.ResolveBlockerAsk(r, dec));
            popup.Show();
        });
    }

    private void ApplySnapshotToUi(SystemActivitySnapshot snap)
    {
        _lastSnapshot = snap;
        var s = _monitor.Config.Settings;
        var unit = s.SpeedUnit;

        // Top engine badge & elevation banner
        bool isKernel = snap.EngineMode == EngineMode.WinDivertKernel;
        TxtEngineBadge.Text = isKernel ? "WinDivert Kernel Active" : "Standard Monitor Mode";
        BannerElevation.Visibility = isKernel ? Visibility.Collapsed : Visibility.Visible;
        StatusEngineDot.Fill = isKernel ? Brushes.LimeGreen : Brushes.Orange;
        StatusEngineText.Text = isKernel ? "WinDivert 2.2 Kernel Engine" : "Monitor Mode (Elevate for Kernel Shaper)";

        string gDl = FormatHelper.FormatSpeed(snap.TotalDownloadBytesPerSec, unit);
        string gUl = FormatHelper.FormatSpeed(snap.TotalUploadBytesPerSec, unit);
        StatusGlobalDl.Text = $"▼ DL: {gDl}";
        StatusGlobalUl.Text = $"▲ UL: {gUl}";
        StatusCounts.Text = $"Conns: {snap.TotalConnections} | Rules: {snap.ActiveRulesCount} | Blocked: {snap.BlockedPacketsCount} | Throttled: {snap.ThrottledPacketsCount}";
        StatusRemote.Text = _remoteServer.IsRunning ? $"Remote Web UI: {_remoteServer.ListenUrl}" : "Remote API: Off";

        if (_trayIcon != null)
        {
            string tip = $"NetLimiter Pro\nDL: {gDl} | UL: {gUl}";
            _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        }

        // Build filtered list of rows in order
        double maxSpeed = Math.Max(10 * 1024, Math.Max(snap.TotalDownloadBytesPerSec, snap.TotalUploadBytesPerSec));
        var desiredOrder = new List<ActivityRowItem>();

        // Root Row: This Computer
        var rootRow = GetOrCreateRow("ROOT_COMPUTER", ActivityRowKind.Computer);
        rootRow.Icon = IconCache.ComputerIcon;
        rootRow.DisplayName = $"{snap.MachineName} (This Computer)";
        rootRow.Subtitle = $"{snap.Apps.Count} apps · {snap.TotalConnections} connections";
        rootRow.HasChildren = false;
        rootRow.DlRateText = gDl;
        rootRow.UlRateText = gUl;
        rootRow.DlBarWidth = Math.Min(82, snap.TotalDownloadBytesPerSec / maxSpeed * 82);
        rootRow.UlBarWidth = Math.Min(82, snap.TotalUploadBytesPerSec / maxSpeed * 82);
        rootRow.DlLimitEnabled = snap.GlobalDlLimitEnabled;
        rootRow.DlLimitBps = snap.GlobalDlLimitBps;
        rootRow.DlLimitText = snap.GlobalDlLimitBps > 0 ? FormatHelper.FormatSpeed(snap.GlobalDlLimitBps, unit) : "Unlimited";
        rootRow.UlLimitEnabled = snap.GlobalUlLimitEnabled;
        rootRow.UlLimitBps = snap.GlobalUlLimitBps;
        rootRow.UlLimitText = snap.GlobalUlLimitBps > 0 ? FormatHelper.FormatSpeed(snap.GlobalUlLimitBps, unit) : "Unlimited";
        rootRow.DlTotalText = FormatHelper.FormatBytes(snap.TodayTotalDownloadBytes);
        rootRow.UlTotalText = FormatHelper.FormatBytes(snap.TodayTotalUploadBytes);
        rootRow.ZoneText = "All Zones";
        desiredOrder.Add(rootRow);

        TrafficFilter? activeCustomFilter = !string.IsNullOrEmpty(_activityCustomFilterId)
            ? _monitor.Config.GetFiltersSnapshot().FirstOrDefault(f => f.Id == _activityCustomFilterId)
            : null;

        int visibleAppCount = 0;
        foreach (var app in snap.Apps)
        {
            if (!MatchesActivityFilter(app, activeCustomFilter))
                continue;

            visibleAppCount++;
            string appRowId = $"APP|{app.AppKey}";
            var appRow = GetOrCreateRow(appRowId, ActivityRowKind.Application);
            appRow.AppKey = app.AppKey;
            appRow.AppPath = app.ExePath;
            appRow.AppName = app.DisplayName;
            appRow.PrimaryPid = app.PrimaryPid;
            appRow.AppSnapshot = app;
            appRow.Icon = IconCache.GetExecutableIcon(app.ExePath);
            appRow.DisplayName = app.DisplayName;
            appRow.Subtitle = app.Connections.Count > 0 ? $"({app.Connections.Count})" : (app.IsOnline ? "" : "[offline]");
            appRow.HasChildren = app.Connections.Count > 0;
            appRow.IsExpanded = _expandedAppKeys.Contains(app.AppKey);

            appRow.DlRateText = FormatHelper.FormatSpeed(app.DownloadBytesPerSec, unit);
            appRow.UlRateText = FormatHelper.FormatSpeed(app.UploadBytesPerSec, unit);
            appRow.DlBarWidth = Math.Min(82, app.DownloadBytesPerSec / maxSpeed * 82);
            appRow.UlBarWidth = Math.Min(82, app.UploadBytesPerSec / maxSpeed * 82);

            appRow.DlLimitEnabled = app.DownloadLimitEnabled;
            appRow.DlLimitBps = app.DownloadLimitBps;
            appRow.DlLimitText = app.DownloadLimitBps > 0 ? FormatHelper.FormatSpeed(app.DownloadLimitBps, unit) : "—";
            appRow.UlLimitEnabled = app.UploadLimitEnabled;
            appRow.UlLimitBps = app.UploadLimitBps;
            appRow.UlLimitText = app.UploadLimitBps > 0 ? FormatHelper.FormatSpeed(app.UploadLimitBps, unit) : "—";

            appRow.PriorityEnabled = app.PriorityEnabled;
            appRow.PriorityLevel = app.PriorityLevel;
            appRow.PriorityLabel = app.PriorityLevel.ToString();

            appRow.BlockerEnabled = app.BlockerEnabled;
            appRow.BlockerAction = app.BlockerAction;
            UpdateBlockerCellVisual(appRow, app.BlockerEnabled, app.BlockerAction);

            appRow.DlTotalText = FormatHelper.FormatBytes(app.TodayDownloadBytes);
            appRow.UlTotalText = FormatHelper.FormatBytes(app.TodayUploadBytes);
            appRow.ZoneText = app.PrimaryZone.ToString();

            desiredOrder.Add(appRow);

            if (appRow.IsExpanded && app.Connections.Count > 0)
            {
                foreach (var conn in app.Connections)
                {
                    string cId = $"CONN|{conn.Key}";
                    var cRow = GetOrCreateRow(cId, ActivityRowKind.Connection);
                    cRow.AppKey = app.AppKey;
                    cRow.AppPath = app.ExePath;
                    cRow.AppName = app.DisplayName;
                    cRow.RemoteIp = conn.RemoteIp;
                    cRow.RemotePort = conn.RemotePort;
                    cRow.PrimaryPid = conn.Pid;
                    cRow.AppSnapshot = app;
                    cRow.ConnectionSnapshot = conn;
                    cRow.Icon = IconCache.ConnectionIcon;
                    cRow.DisplayName = string.IsNullOrEmpty(conn.RemoteHost)
                        ? $"{conn.RemoteIp}:{conn.RemotePort}"
                        : $"{conn.RemoteHost} ({conn.RemoteIp}:{conn.RemotePort})";
                    cRow.Subtitle = $"{conn.Protocol} · :{conn.LocalPort} · {conn.State}";
                    cRow.HasChildren = false;
                    cRow.DlRateText = FormatHelper.FormatSpeed(conn.DownloadBytesPerSec, unit);
                    cRow.UlRateText = FormatHelper.FormatSpeed(conn.UploadBytesPerSec, unit);
                    cRow.DlBarWidth = Math.Min(82, conn.DownloadBytesPerSec / maxSpeed * 82);
                    cRow.UlBarWidth = Math.Min(82, conn.UploadBytesPerSec / maxSpeed * 82);
                    cRow.DlLimitEnabled = conn.HasDownloadLimit;
                    cRow.DlLimitBps = conn.DownloadLimitBps;
                    cRow.DlLimitText = conn.DownloadLimitBps > 0 ? FormatHelper.FormatSpeed(conn.DownloadLimitBps, unit) : "—";
                    cRow.UlLimitEnabled = conn.HasUploadLimit;
                    cRow.UlLimitBps = conn.UploadLimitBps;
                    cRow.UlLimitText = conn.UploadLimitBps > 0 ? FormatHelper.FormatSpeed(conn.UploadLimitBps, unit) : "—";
                    cRow.BlockerEnabled = conn.IsBlocked;
                    cRow.BlockerAction = conn.IsBlocked ? BlockerAction.Deny : null;
                    UpdateBlockerCellVisual(cRow, conn.IsBlocked, conn.IsBlocked ? BlockerAction.Deny : null);
                    cRow.DlTotalText = FormatHelper.FormatBytes(conn.TotalDownloadBytes);
                    cRow.UlTotalText = FormatHelper.FormatBytes(conn.TotalUploadBytes);
                    cRow.ZoneText = conn.ZoneLabel;

                    desiredOrder.Add(cRow);
                }
            }
        }

        TxtActivityCount.Text = $"{visibleAppCount} apps · {snap.TotalConnections} active connections";
        SyncObservableCollection(_activityRows, desiredOrder);

        // Restore selection if needed & refresh Right Info View panel
        UpdateInfoPanel(snap);

        // Live refresh Quotas tab if selected
        if (MainTabs.SelectedIndex == 4) RefreshQuotasTab();

        // Watchdog: guarantee Stats tab refreshes every 5s while visible (even after taskbar/tray restore)
        if (MainTabs.SelectedIndex == 5 && IsVisible && WindowState != WindowState.Minimized &&
            (DateTime.UtcNow - _lastStatsRefreshUtc).TotalSeconds >= 5.0)
        {
            RefreshStatsTab();
        }
    }

    private ActivityRowItem GetOrCreateRow(string rowId, ActivityRowKind kind)
    {
        if (_rowLookup.TryGetValue(rowId, out var existing)) return existing;
        var item = new ActivityRowItem { RowId = rowId, Kind = kind };
        _rowLookup[rowId] = item;
        return item;
    }

    private static void SyncObservableCollection(ObservableCollection<ActivityRowItem> target, List<ActivityRowItem> desired)
    {
        var desiredSet = new HashSet<string>(desired.Select(d => d.RowId));
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(target[i].RowId))
                target.RemoveAt(i);
        }
        for (int i = 0; i < desired.Count; i++)
        {
            if (i < target.Count && target[i].RowId == desired[i].RowId) continue;
            int existingIdx = -1;
            for (int j = i + 1; j < target.Count; j++)
            {
                if (target[j].RowId == desired[i].RowId) { existingIdx = j; break; }
            }
            if (existingIdx >= 0) target.Move(existingIdx, i);
            else target.Insert(i, desired[i]);
        }
    }

    private bool MatchesActivityFilter(AppActivitySnapshot app, TrafficFilter? customFilter)
    {
        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            bool matchApp = app.DisplayName.Contains(_searchText, StringComparison.OrdinalIgnoreCase) ||
                            app.ProcessName.Contains(_searchText, StringComparison.OrdinalIgnoreCase) ||
                            app.ExePath.Contains(_searchText, StringComparison.OrdinalIgnoreCase) ||
                            app.Connections.Any(c => c.RemoteIp.Contains(_searchText, StringComparison.OrdinalIgnoreCase) ||
                                                     c.RemoteHost.Contains(_searchText, StringComparison.OrdinalIgnoreCase) ||
                                                     c.RemotePort.ToString().Contains(_searchText));
            if (!matchApp) return false;
        }

        switch (_activityChipMode)
        {
            case "Active":
                if (app.DownloadBytesPerSec < 1 && app.UploadBytesPerSec < 1 && app.Connections.Count == 0) return false;
                break;
            case "Internet":
                if (app.PrimaryZone != NetworkZone.Internet && !app.Connections.Any(c => c.Zone == NetworkZone.Internet)) return false;
                break;
            case "Local":
                if (app.PrimaryZone != NetworkZone.LocalNetwork && !app.Connections.Any(c => c.Zone == NetworkZone.LocalNetwork)) return false;
                break;
            case "Limited":
                if (!app.DownloadLimitEnabled && !app.UploadLimitEnabled) return false;
                break;
            case "Blocked":
                if (!(app.BlockerEnabled && app.BlockerAction == BlockerAction.Deny)) return false;
                break;
        }

        if (customFilter != null)
        {
            bool matched = app.Connections.Any(c =>
            {
                if (!System.Net.IPAddress.TryParse(c.RemoteIp, out var rip)) rip = System.Net.IPAddress.Any;
                if (!System.Net.IPAddress.TryParse(c.LocalIp, out var lip)) lip = System.Net.IPAddress.Any;
                var ctx = new PacketContext
                {
                    Pid = c.Pid,
                    AppPath = app.ExePath,
                    AppName = app.ProcessName,
                    ServiceName = app.ServiceName,
                    LocalIp = lip,
                    LocalPort = c.LocalPort,
                    RemoteIp = rip,
                    RemotePort = c.RemotePort,
                    Protocol = c.Protocol,
                    Direction = TrafficDirection.Outbound,
                    Zone = c.Zone,
                    ZoneLabel = c.ZoneLabel
                };
                return RuleEngine.MatchesFilter(customFilter, ctx);
            });
            if (!matched) return false;
        }

        return true;
    }

    private void UpdateBlockerCellVisual(ActivityRowItem row, bool enabled, BlockerAction? action)
    {
        if (!enabled || action == null)
        {
            row.BlockerLabel = "—";
            row.BlockerBrush = TryFindResource("TextMutedBrush") as Brush ?? Brushes.Gray;
        }
        else if (action == BlockerAction.Deny)
        {
            row.BlockerLabel = "✕ Block";
            row.BlockerBrush = TryFindResource("DangerRedBrush") as Brush ?? Brushes.Red;
        }
        else if (action == BlockerAction.Ask)
        {
            row.BlockerLabel = "? Ask";
            row.BlockerBrush = TryFindResource("WarnAmberBrush") as Brush ?? Brushes.DarkOrange;
        }
        else
        {
            row.BlockerLabel = "✓ Allow";
            row.BlockerBrush = TryFindResource("SuccessGreenBrush") as Brush ?? Brushes.Green;
        }
    }

    // === DOCKED RIGHT INFO VIEW PANEL ===
    private void UpdateInfoPanel(SystemActivitySnapshot snap)
    {
        if (InfoPanelRoot.Visibility != Visibility.Visible) return;
        var unit = _monitor.Config.Settings.SpeedUnit;
        var selected = _rowLookup.TryGetValue(_selectedRowId, out var r) ? r : null;

        if (selected == null || selected.Kind == ActivityRowKind.Computer)
        {
            InfoIcon.Source = IconCache.ComputerIcon;
            InfoTitle.Text = $"{snap.MachineName} (This Computer)";
            InfoSubtitle.Text = snap.EngineStatusMessage;
            InfoDlRate.Text = FormatHelper.FormatSpeed(snap.TotalDownloadBytesPerSec, unit);
            InfoUlRate.Text = FormatHelper.FormatSpeed(snap.TotalUploadBytesPerSec, unit);
            InfoDlTotal.Text = $"Today: {FormatHelper.FormatBytes(snap.TodayTotalDownloadBytes)}";
            InfoUlTotal.Text = $"Today: {FormatHelper.FormatBytes(snap.TodayTotalUploadBytes)}";
            InfoLiveChart.UpdateSeries(snap.GlobalDlHistory, snap.GlobalUlHistory, unit,
                snap.GlobalDlLimitEnabled ? snap.GlobalDlLimitBps : 0,
                snap.GlobalUlLimitEnabled ? snap.GlobalUlLimitBps : 0);

            InfoDetailsText.Text =
                $"Machine: {snap.MachineName}\n" +
                $"Engine Mode: {snap.EngineMode}\n" +
                $"Administrator: {(snap.IsElevated ? "Yes (Elevated)" : "No (Standard User)")}\n" +
                $"Active Apps: {snap.Apps.Count}\n" +
                $"Active Connections: {snap.TotalConnections}\n" +
                $"Session Downloaded: {FormatHelper.FormatBytes(snap.SessionTotalDownloadBytes)}\n" +
                $"Session Uploaded: {FormatHelper.FormatBytes(snap.SessionTotalUploadBytes)}\n" +
                $"Blocked Packets: {snap.BlockedPacketsCount}\n" +
                $"Throttled Packets: {snap.ThrottledPacketsCount}\n" +
                $"Data Folder: {DataPaths.DataDirectory}";

            InfoRulesList.ItemsSource = _monitor.Config.GetRulesSnapshot()
                .Where(x => x.IsGlobalComputerRule)
                .Select(x => $"{(x.IsEnabled ? "●" : "○")} [{x.RuleType}] {x.Name}").ToList();
            InfoConnsList.ItemsSource = snap.Apps.SelectMany(a => a.Connections).Take(50)
                .Select(c => $"{c.Protocol,-3} {c.RemoteIp}:{c.RemotePort} ({c.AppName})").ToList();
            return;
        }

        var app = selected.AppSnapshot;
        if (app == null) return;

        InfoIcon.Source = IconCache.GetExecutableIcon(app.ExePath);
        InfoTitle.Text = selected.Kind == ActivityRowKind.Connection && selected.ConnectionSnapshot != null
            ? $"{app.DisplayName} → {selected.ConnectionSnapshot.RemoteIp}:{selected.ConnectionSnapshot.RemotePort}"
            : app.DisplayName;
        InfoSubtitle.Text = string.IsNullOrEmpty(app.Publisher) ? app.ProcessName : app.Publisher;

        if (selected.Kind == ActivityRowKind.Connection && selected.ConnectionSnapshot != null)
        {
            var c = selected.ConnectionSnapshot;
            InfoDlRate.Text = FormatHelper.FormatSpeed(c.DownloadBytesPerSec, unit);
            InfoUlRate.Text = FormatHelper.FormatSpeed(c.UploadBytesPerSec, unit);
            InfoDlTotal.Text = $"Conn DL: {FormatHelper.FormatBytes(c.TotalDownloadBytes)}";
            InfoUlTotal.Text = $"Conn UL: {FormatHelper.FormatBytes(c.TotalUploadBytes)}";
            InfoDetailsText.Text =
                $"Application: {app.DisplayName}\n" +
                $"Executable: {app.ExePath}\n" +
                $"Process ID: {c.Pid}\n" +
                $"Protocol / State: {c.Protocol} / {c.State}\n" +
                $"Local Endpoint: {c.LocalIp}:{c.LocalPort}\n" +
                $"Remote IP: {c.RemoteIp}:{c.RemotePort}\n" +
                $"Remote Host: {(string.IsNullOrEmpty(c.RemoteHost) ? "(resolving / none)" : c.RemoteHost)}\n" +
                $"Network Zone: {c.ZoneLabel}\n" +
                $"Firewall Status: {c.FirewallState}";
        }
        else
        {
            InfoDlRate.Text = FormatHelper.FormatSpeed(app.DownloadBytesPerSec, unit);
            InfoUlRate.Text = FormatHelper.FormatSpeed(app.UploadBytesPerSec, unit);
            InfoDlTotal.Text = $"Today: {FormatHelper.FormatBytes(app.TodayDownloadBytes)}";
            InfoUlTotal.Text = $"Today: {FormatHelper.FormatBytes(app.TodayUploadBytes)}";
            InfoDetailsText.Text =
                $"Display Name: {app.DisplayName}\n" +
                $"Process: {app.ProcessName} (PIDs: {string.Join(", ", app.Pids.Take(6))})\n" +
                $"Path: {(string.IsNullOrEmpty(app.ExePath) ? "System / Protected" : app.ExePath)}\n" +
                $"Publisher: {(string.IsNullOrEmpty(app.Publisher) ? "Unknown" : app.Publisher)}\n" +
                $"Signature: {(app.IsSigned ? "✓ Digitally Signed" : "Unsigned / N/A")}\n" +
                $"Version: {app.FileVersion}\n" +
                $"Windows Service: {(string.IsNullOrEmpty(app.ServiceName) ? "None" : app.ServiceName)}\n" +
                $"Active Connections: {app.Connections.Count}\n" +
                $"Session DL / UL: {FormatHelper.FormatBytes(app.SessionDownloadBytes)} / {FormatHelper.FormatBytes(app.SessionUploadBytes)}";
        }

        InfoLiveChart.UpdateSeries(app.RecentDlHistory, app.RecentUlHistory, unit,
            app.DownloadLimitEnabled ? app.DownloadLimitBps : 0,
            app.UploadLimitEnabled ? app.UploadLimitBps : 0);

        InfoRulesList.ItemsSource = _monitor.Config.GetRulesSnapshot()
            .Where(x => (!string.IsNullOrEmpty(x.AppPath) && x.AppPath.Equals(app.ExePath, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(x.AppName) && x.AppName.Equals(app.DisplayName, StringComparison.OrdinalIgnoreCase)))
            .Select(x => $"{(x.IsEnabled ? "●" : "○")} [{x.RuleType} {x.Direction}] {x.Name}").ToList();

        InfoConnsList.ItemsSource = app.Connections
            .Select(c => $"{c.Protocol,-3} {c.RemoteIp}:{c.RemotePort} [{c.State}] ({c.ZoneLabel})").ToList();
    }

    private void RefreshMiniStatsForSelection()
    {
        var selected = _rowLookup.TryGetValue(_selectedRowId, out var r) ? r : null;
        string? appFilter = selected?.Kind == ActivityRowKind.Computer ? null : selected?.AppPath;
        var series = _monitor.StatsDb.GetTrafficSeries(DateTime.UtcNow.AddDays(-6), DateTime.UtcNow, true, appFilter);
        InfoMiniStatsChart.SetBuckets(series);
    }

    // === USER ACCESS CONTROL GUARD ===
    private bool EnsureUnlocked()
    {
        if (!_isUiLocked) return true;
        var dlg = new QuickInputWindow("NetLimiter Pro — Access Control", "Enter Admin PIN/Password to unlock editing:", "", "Editing is locked by User Rights settings.", true) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            if (FormatHelper.VerifySecret(dlg.ResultText, _monitor.Config.Settings.AdminPinHash))
            {
                _isUiLocked = false;
                UpdateLockButtonVisual();
                return true;
            }
            MessageBox.Show("Incorrect Admin PIN/Password.", "Access Denied", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        return false;
    }

    private void UpdateLockButtonVisual()
    {
        BtnLockUi.Content = _isUiLocked ? "🔒" : "🔓";
        BtnLockUi.ToolTip = _isUiLocked ? "UI Locked — Click to unlock with Admin PIN" : "UI Unlocked — Click to lock editing";
    }

    private void BtnLockUi_Click(object sender, RoutedEventArgs e)
    {
        if (_isUiLocked)
        {
            EnsureUnlocked();
            return;
        }
        if (string.IsNullOrEmpty(_monitor.Config.Settings.AdminPinHash))
        {
            var dlg = new QuickInputWindow("Set Admin Lock PIN", "Set a PIN/Password to protect NetLimiter Pro rules & settings:", "", "Leave blank to cancel.", true) { Owner = this };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.ResultText))
            {
                _monitor.Config.Settings.AccessControlEnabled = true;
                _monitor.Config.Settings.AdminPinHash = FormatHelper.HashSecret(dlg.ResultText);
                _monitor.Config.SaveSettings();
                _isUiLocked = true;
                UpdateLockButtonVisual();
            }
        }
        else
        {
            _isUiLocked = true;
            UpdateLockButtonVisual();
        }
    }

    // === INLINE ACTIVITY GRID CONTROLS (Signature NetLimiter 5 UX!) ===
    private void BtnExpandRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ActivityRowItem row && row.Kind == ActivityRowKind.Application)
        {
            if (_expandedAppKeys.Contains(row.AppKey)) _expandedAppKeys.Remove(row.AppKey);
            else _expandedAppKeys.Add(row.AppKey);
            ApplySnapshotToUi(_lastSnapshot);
        }
    }

    private void GridActivity_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridActivity.SelectedItem is ActivityRowItem row)
        {
            _selectedRowId = row.RowId;
            UpdateInfoPanel(_lastSnapshot);
            RefreshMiniStatsForSelection();
        }
    }

    private void GridActivity_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GridActivity.SelectedItem is ActivityRowItem row && row.Kind == ActivityRowKind.Application && row.HasChildren)
        {
            if (_expandedAppKeys.Contains(row.AppKey)) _expandedAppKeys.Remove(row.AppKey);
            else _expandedAppKeys.Add(row.AppKey);
            ApplySnapshotToUi(_lastSnapshot);
        }
    }

    private void ChkInlineDlLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) { ApplySnapshotToUi(_lastSnapshot); return; }
        if ((sender as FrameworkElement)?.DataContext is not ActivityRowItem row) return;
        bool newState = !row.DlLimitEnabled;
        long bps = row.DlLimitBps > 0 ? row.DlLimitBps : 512 * 1024;
        ApplyInlineLimit(row, TrafficDirection.Inbound, newState, bps);
    }

    private void ChkInlineUlLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) { ApplySnapshotToUi(_lastSnapshot); return; }
        if ((sender as FrameworkElement)?.DataContext is not ActivityRowItem row) return;
        bool newState = !row.UlLimitEnabled;
        long bps = row.UlLimitBps > 0 ? row.UlLimitBps : 256 * 1024;
        ApplyInlineLimit(row, TrafficDirection.Outbound, newState, bps);
    }

    private void BtnInlineDlLimitEdit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if ((sender as FrameworkElement)?.DataContext is ActivityRowItem row)
            PromptAndSetLimit(row, TrafficDirection.Inbound);
    }

    private void BtnInlineUlLimitEdit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if ((sender as FrameworkElement)?.DataContext is ActivityRowItem row)
            PromptAndSetLimit(row, TrafficDirection.Outbound);
    }

    private void PromptAndSetLimit(ActivityRowItem row, TrafficDirection dir)
    {
        long current = dir == TrafficDirection.Inbound ? row.DlLimitBps : row.UlLimitBps;
        string def = current > 0 ? FormatHelper.FormatSpeed(current) : "500 KB/s";
        var dlg = new QuickInputWindow(
            $"Set {(dir == TrafficDirection.Inbound ? "Download" : "Upload")} Limit",
            $"Enter max {(dir == TrafficDirection.Inbound ? "download" : "upload")} speed for {row.DisplayName}:",
            def,
            "Examples: 500 KB/s, 2.5 MB/s, 10 Mbps, or 0 to disable") { Owner = this };

        if (dlg.ShowDialog() == true)
        {
            if (dlg.ResultText == "0" || string.IsNullOrWhiteSpace(dlg.ResultText))
            {
                ApplyInlineLimit(row, dir, false, current);
            }
            else if (FormatHelper.TryParseSpeedToBytesPerSec(dlg.ResultText, out long bps))
            {
                ApplyInlineLimit(row, dir, true, bps);
            }
            else
            {
                MessageBox.Show("Invalid speed format. Try e.g. '500 KB/s' or '2 MB/s'.", "Invalid Speed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void ApplyInlineLimit(ActivityRowItem row, TrafficDirection dir, bool enabled, long bps)
    {
        if (row.Kind == ActivityRowKind.Computer)
            _monitor.SetGlobalLimit(dir, enabled, bps);
        else if (row.Kind == ActivityRowKind.Connection)
            _monitor.SetConnectionRule(row.AppPath, row.AppName, row.RemoteIp, row.RemotePort, RuleType.Limit, dir, enabled, bps);
        else
            _monitor.SetAppLimit(row.AppPath, row.AppName, dir, enabled, bps);

        RefreshAllSecondaryTabs();
    }

    private void ChkInlinePriority_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) { ApplySnapshotToUi(_lastSnapshot); return; }
        if ((sender as FrameworkElement)?.DataContext is ActivityRowItem row && row.Kind == ActivityRowKind.Application)
            _monitor.SetAppPriority(row.AppPath, row.AppName, !row.PriorityEnabled, row.PriorityLevel);
    }

    private void BtnInlinePriorityCycle_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if ((sender as FrameworkElement)?.DataContext is ActivityRowItem row && row.Kind == ActivityRowKind.Application)
        {
            var next = (PriorityLevel)(((int)row.PriorityLevel + 1) % 4);
            _monitor.SetAppPriority(row.AppPath, row.AppName, true, next);
        }
    }

    private void BtnInlineBlockerToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if ((sender as FrameworkElement)?.DataContext is not ActivityRowItem row) return;

        // Cycle: None -> Block (Deny) -> Ask -> Allow -> None
        bool nextEnabled;
        BlockerAction nextAction;
        if (!row.BlockerEnabled) { nextEnabled = true; nextAction = BlockerAction.Deny; }
        else if (row.BlockerAction == BlockerAction.Deny) { nextEnabled = true; nextAction = BlockerAction.Ask; }
        else if (row.BlockerAction == BlockerAction.Ask) { nextEnabled = true; nextAction = BlockerAction.Allow; }
        else { nextEnabled = false; nextAction = BlockerAction.Allow; }

        if (row.Kind == ActivityRowKind.Connection)
            _monitor.SetConnectionRule(row.AppPath, row.AppName, row.RemoteIp, row.RemotePort, RuleType.Blocker, TrafficDirection.Both, nextEnabled, 0, nextAction);
        else
            _monitor.SetAppBlocker(row.AppPath, row.AppName, nextEnabled, nextAction);
    }

    // === MASTER TOOLBAR & FILTER EVENTS ===
    private void MasterToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (!EnsureUnlocked()) { InitializeUiFromSettings(); return; }
        var s = _monitor.Config.Settings;
        s.BlockerEnabled = TglBlocker.IsChecked == true;
        s.LimiterEnabled = TglLimiter.IsChecked == true;
        s.PriorityEnabled = TglPriority.IsChecked == true;
        s.QuotasEnabled = TglQuotas.IsChecked == true;
        s.SchedulerEnabled = TglScheduler.IsChecked == true;
        _monitor.Config.SaveSettings();
    }

    private void CmbBlockerMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        string tag = (CmbBlockerMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Normal";
        if (Enum.TryParse<BlockerMode>(tag, out var mode))
        {
            _monitor.Config.Settings.BlockerMode = mode;
            _monitor.Config.SaveSettings();
        }
    }

    private void CmbSpeedUnit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        string tag = (CmbSpeedUnit.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        if (Enum.TryParse<SpeedUnit>(tag, out var unit))
        {
            _monitor.Config.Settings.SpeedUnit = unit;
            _monitor.Config.SaveSettings();
            ApplySnapshotToUi(_lastSnapshot);
        }
    }

    private void TxtGlobalSearch_Changed(object sender, TextChangedEventArgs e)
    {
        _searchText = TxtGlobalSearch.Text.Trim();
        ApplySnapshotToUi(_lastSnapshot);
    }

    private void ActivityFilterChip_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        if (ChipAll.IsChecked == true) _activityChipMode = "All";
        else if (ChipActive.IsChecked == true) _activityChipMode = "Active";
        else if (ChipInternet.IsChecked == true) _activityChipMode = "Internet";
        else if (ChipLocal.IsChecked == true) _activityChipMode = "Local";
        else if (ChipLimited.IsChecked == true) _activityChipMode = "Limited";
        else if (ChipBlocked.IsChecked == true) _activityChipMode = "Blocked";
        ApplySnapshotToUi(_lastSnapshot);
    }

    private void PopulateActivityCustomFilters()
    {
        CmbActivityCustomFilter.Items.Clear();
        CmbActivityCustomFilter.Items.Add(new ComboBoxItem { Content = "Custom Filter: All", Tag = "", IsSelected = true });
        foreach (var f in _monitor.Config.GetFiltersSnapshot())
            CmbActivityCustomFilter.Items.Add(new ComboBoxItem { Content = $"Filter: {f.Name}", Tag = f.Id });
    }

    private void CmbActivityCustomFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        string tag = (CmbActivityCustomFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        _activityCustomFilterId = string.IsNullOrEmpty(tag) ? null : tag;
        ApplySnapshotToUi(_lastSnapshot);
    }

    // === CONTEXT MENU ACTIONS ===
    private ActivityRowItem? SelectedActivityRow => GridActivity.SelectedItem as ActivityRowItem
        ?? (_rowLookup.TryGetValue(_selectedRowId, out var r) ? r : null);

    private void CtxSetDlLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (SelectedActivityRow is { } row) PromptAndSetLimit(row, TrafficDirection.Inbound);
    }

    private void CtxSetUlLimit_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (SelectedActivityRow is { } row) PromptAndSetLimit(row, TrafficDirection.Outbound);
    }

    private void CtxAddRule_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        var row = SelectedActivityRow;
        var rule = new TrafficRule
        {
            IsGlobalComputerRule = row?.Kind == ActivityRowKind.Computer,
            AppPath = row?.AppPath,
            AppName = row?.AppName,
            RemoteIp = row?.Kind == ActivityRowKind.Connection ? row.RemoteIp : null,
            RemotePort = row?.Kind == ActivityRowKind.Connection ? row.RemotePort : null
        };
        OpenRuleEditor(rule);
    }

    private void CtxAddQuota_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        var row = SelectedActivityRow;
        var rule = new TrafficRule
        {
            RuleType = RuleType.Quota,
            Direction = TrafficDirection.Both,
            IsGlobalComputerRule = row?.Kind == ActivityRowKind.Computer,
            AppPath = row?.AppPath,
            AppName = row?.AppName ?? "Application",
            Name = $"Quota - {row?.DisplayName ?? "App"}",
            QuotaLimitBytes = 5L * 1024 * 1024 * 1024,
            QuotaPeriod = QuotaPeriod.Daily
        };
        OpenRuleEditor(rule);
    }

    private void CtxBlockItem_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (SelectedActivityRow is not { } row || row.Kind == ActivityRowKind.Computer) return;
        if (row.Kind == ActivityRowKind.Connection)
            _monitor.SetConnectionRule(row.AppPath, row.AppName, row.RemoteIp, row.RemotePort, RuleType.Blocker, TrafficDirection.Both, true, 0, BlockerAction.Deny);
        else
            _monitor.SetAppBlocker(row.AppPath, row.AppName, true, BlockerAction.Deny);
    }

    private void CtxAllowItem_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (SelectedActivityRow is not { } row || row.Kind == ActivityRowKind.Computer) return;
        if (row.Kind == ActivityRowKind.Connection)
            _monitor.SetConnectionRule(row.AppPath, row.AppName, row.RemoteIp, row.RemotePort, RuleType.Blocker, TrafficDirection.Both, true, 0, BlockerAction.Allow);
        else
            _monitor.SetAppBlocker(row.AppPath, row.AppName, true, BlockerAction.Allow);
    }

    private string ResolveTargetIpFromSelection()
    {
        var row = SelectedActivityRow;
        if (row?.Kind == ActivityRowKind.Connection && !string.IsNullOrEmpty(row.RemoteIp))
            return row.RemoteIp;
        var firstConn = row?.AppSnapshot?.Connections.FirstOrDefault(c => c.Zone == NetworkZone.Internet)
                        ?? row?.AppSnapshot?.Connections.FirstOrDefault();
        return firstConn?.RemoteIp ?? "8.8.8.8";
    }

    private void CtxWhois_Click(object sender, RoutedEventArgs e)
    {
        TxtToolTarget.Text = ResolveTargetIpFromSelection();
        MainTabs.SelectedIndex = 7;
        BtnRunWhois_Click(sender, e);
    }

    private void CtxTraceroute_Click(object sender, RoutedEventArgs e)
    {
        TxtToolTarget.Text = ResolveTargetIpFromSelection();
        MainTabs.SelectedIndex = 7;
        BtnRunTrace_Click(sender, e);
    }

    private void CtxPing_Click(object sender, RoutedEventArgs e)
    {
        TxtToolTarget.Text = ResolveTargetIpFromSelection();
        MainTabs.SelectedIndex = 7;
        BtnRunPing_Click(sender, e);
    }

    private void CtxOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = SelectedActivityRow?.AppPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    private void CtxCopyInfo_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedActivityRow;
        if (row == null) return;
        string txt = row.Kind == ActivityRowKind.Connection ? $"{row.RemoteIp}:{row.RemotePort}" : (row.AppPath ?? row.DisplayName);
        Clipboard.SetText(txt);
    }

    private void CtxKillProcess_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        var row = SelectedActivityRow;
        if (row == null || row.PrimaryPid <= 4) return;
        if (MessageBox.Show($"Terminate process '{row.AppName}' (PID {row.PrimaryPid})?", "Terminate Process",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
        {
            try { Process.GetProcessById(row.PrimaryPid).Kill(); }
            catch (Exception ex) { MessageBox.Show($"Could not terminate process: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }

    // === SECONDARY TABS REFRESH & CRUD ===
    private void RefreshAllSecondaryTabs()
    {
        RefreshBlockerTab();
        RefreshRulesTab();
        RefreshFiltersAndZonesTab();
        RefreshQuotasTab();
        PopulateActivityCustomFilters();
    }

    private void RefreshBlockerTab()
    {
        GridBlockerRules.ItemsSource = _monitor.Config.GetRulesSnapshot()
            .Where(r => r.RuleType == RuleType.Blocker).ToList();
        GridBlockerEvents.ItemsSource = _monitor.GetRecentBlockerEvents();
    }

    private void RefreshRulesTab()
    {
        string typeFilter = (CmbRuleTypeFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";
        var rules = _monitor.Config.GetRulesSnapshot();
        if (typeFilter != "All" && Enum.TryParse<RuleType>(typeFilter, out var rt))
            rules = rules.Where(r => r.RuleType == rt).ToList();

        GridAllRules.ItemsSource = rules.Select(r => new RuleDisplayRow { Raw = r }).ToList();
    }

    private void RefreshFiltersAndZonesTab()
    {
        GridFilters.ItemsSource = _monitor.Config.GetFiltersSnapshot();
        GridZones.ItemsSource = _monitor.Config.GetZonesSnapshot().Select(z => new ZoneDisplayRow { Raw = z }).ToList();
    }

    private void RefreshQuotasTab()
    {
        GridQuotas.ItemsSource = _monitor.Rules.GetAllQuotaStatuses().Select(q => new QuotaDisplayRow { Raw = q }).ToList();
    }

    private (DateTime FromUtc, DateTime ToUtc, bool GroupByDay, string ZoneFilter) GetStatsQueryWindow()
    {
        string rangeTag = (CmbStatsRange.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "24h";
        string zoneFilter = (CmbStatsZone.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All";

        DateTime toUtc = DateTime.UtcNow;
        (DateTime fromUtc, bool byDay) = rangeTag switch
        {
            "24h" => (toUtc.AddHours(-23), false),
            "7d" => (toUtc.AddDays(-6), true),
            "30d" => (toUtc.AddDays(-29), true),
            "month" => (new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1).ToUniversalTime(), true),
            _ => (toUtc.AddDays(-364), true)
        };
        return (fromUtc, toUtc, byDay, zoneFilter);
    }

    private void RefreshStatsTab(string? appPathFilter = null, string? websiteHostFilter = null, string? filterDisplayName = null)
    {
        _lastStatsRefreshUtc = DateTime.UtcNow;
        _monitor.FlushStatsAndHistoryToDatabase();
        var (fromUtc, toUtc, byDay, zoneFilter) = GetStatsQueryWindow();

        // Always update both App and Website tables in-place so live 5s refreshes update smoothly
        // without destroying selection, scroll position, or active bindings
        var topApps = _monitor.StatsDb.GetTopApps(fromUtc, toUtc, zoneFilter, 100);
        var topWebsites = _monitor.StatsDb.GetTopWebsites(fromUtc, toUtc, zoneFilter, 100);

        bool prevInit = _isInitializing;
        _isInitializing = true;
        try
        {
            var desiredApps = new List<StatsAppDisplayRow>(topApps.Count);
            foreach (var a in topApps)
            {
                string key = string.IsNullOrEmpty(a.AppPath) ? a.AppName : a.AppPath;
                if (!_statsAppRowMap.TryGetValue(key, out var row))
                {
                    row = new StatsAppDisplayRow { RowKey = key };
                    _statsAppRowMap[key] = row;
                }
                row.UpdateFrom(a);
                desiredApps.Add(row);
            }
            SyncStatsCollection(_statsAppRows, desiredApps, r => r.RowKey);

            var desiredWebs = new List<StatsWebsiteDisplayRow>(topWebsites.Count);
            foreach (var w in topWebsites)
            {
                string key = string.IsNullOrEmpty(w.HostKey) ? w.DisplayHost : w.HostKey;
                if (!_statsWebsiteRowMap.TryGetValue(key, out var row))
                {
                    row = new StatsWebsiteDisplayRow { RowKey = key };
                    _statsWebsiteRowMap[key] = row;
                }
                row.UpdateFrom(w);
                desiredWebs.Add(row);
            }
            SyncStatsCollection(_statsWebsiteRows, desiredWebs, r => r.RowKey);
        }
        finally
        {
            _isInitializing = prevInit;
        }

        long dl = topApps.Sum(a => a.DownloadBytes);
        long ul = topApps.Sum(a => a.UploadBytes);
        TxtStatsSummary.Text = $"DL: {FormatHelper.FormatBytes(dl)}  |  UL: {FormatHelper.FormatBytes(ul)}  |  Total: {FormatHelper.FormatBytes(dl + ul)}";
        if (TxtStatsAutoRefresh != null)
            TxtStatsAutoRefresh.Text = $"● Live (auto-refresh 5s) · Updated {DateTime.Now:HH:mm:ss}";

        string? effWeb = websiteHostFilter ?? _activeStatsWebFilter;
        string? effApp = appPathFilter ?? _activeStatsAppFilter;
        string? effLabel = filterDisplayName ?? _activeStatsFilterDisplay;

        if (!string.IsNullOrWhiteSpace(effWeb))
        {
            var webSeries = _monitor.StatsDb.GetWebsiteTrafficSeries(fromUtc, toUtc, byDay, effWeb, zoneFilter);
            StatsBarChart.SetBuckets(webSeries);
            TxtStatsChartTitle.Text = $"Website Traffic: {effLabel ?? effWeb}";
            BtnClearStatsChartFilter.Visibility = Visibility.Visible;
            return;
        }

        var series = _monitor.StatsDb.GetTrafficSeries(fromUtc, toUtc, byDay, effApp, zoneFilter);
        StatsBarChart.SetBuckets(series);

        if (!string.IsNullOrWhiteSpace(effApp))
        {
            TxtStatsChartTitle.Text = $"Application Traffic: {effLabel ?? effApp}";
            BtnClearStatsChartFilter.Visibility = Visibility.Visible;
            return;
        }

        TxtStatsChartTitle.Text = "Traffic Volume Over Time (Hover bars for exact bytes)";
        BtnClearStatsChartFilter.Visibility = Visibility.Collapsed;
    }

    private static void SyncStatsCollection<T>(ObservableCollection<T> target, List<T> desired, Func<T, string> keySelector)
    {
        var desiredKeys = new HashSet<string>(desired.Select(keySelector), StringComparer.OrdinalIgnoreCase);
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(keySelector(target[i])))
                target.RemoveAt(i);
        }
        for (int i = 0; i < desired.Count; i++)
        {
            string wantKey = keySelector(desired[i]);
            if (i < target.Count && string.Equals(keySelector(target[i]), wantKey, StringComparison.OrdinalIgnoreCase))
                continue;

            int existingIdx = -1;
            for (int j = i + 1; j < target.Count; j++)
            {
                if (string.Equals(keySelector(target[j]), wantKey, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = j;
                    break;
                }
            }
            if (existingIdx >= 0) target.Move(existingIdx, i);
            else target.Insert(i, desired[i]);
        }
    }

    private void RefreshHistoryTab()
    {
        _monitor.FlushStatsAndHistoryToDatabase();
        string q = TxtHistorySearch.Text.Trim();
        string act = (CmbHistoryAction.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All";
        var recs = _monitor.StatsDb.QueryConnectionHistory(q, act, 500);
        GridHistory.ItemsSource = recs.Select(r => new HistoryDisplayRow { Raw = r }).ToList();
    }

    private void RefreshToolsRemoteAndDiagnostics()
    {
        var s = _monitor.Config.Settings;
        TxtRemoteStatus.Text = _remoteServer.IsRunning
            ? $"Status: Running ({_remoteServer.ListenUrl})"
            : $"Status: Stopped {(_remoteServer.LastError != "" ? $"({_remoteServer.LastError})" : "")}";
        TxtRemoteUrl.Text = $"Dashboard URL: http://localhost:{s.RemoteAdminPort}/   (LAN: {(s.RemoteAdminAllowLan ? "Enabled" : "Localhost Only")})";
        TxtRemoteApiKeyDisplay.Text = $"REST API Key: {s.RemoteApiKey}   |   Auth Required: {(s.RemoteRequireAuth ? "Yes" : "No")}";

        Task.Run(() =>
        {
            var diag = NetworkDiagnostics.GetSystemDiagnostics();
            string info =
                $"Executable Path:          {Environment.ProcessPath}\n" +
                $"Data Directory:           {DataPaths.DataDirectory}\n" +
                $"Administrator Elevated:   {(diag.IsAdmin ? "YES" : "NO (Standard User)")}\n" +
                $"WinDivert Binaries Found: {(diag.DriverFilesPresent ? "YES (WinDivert.dll + WinDivert64.sys)" : "NO")}\n" +
                $"WinDivert Kernel Service: {diag.WinDivertServiceStatus}\n" +
                $"NetLimiterPro Service:    {diag.AppServiceStatus}\n" +
                $"Active Traffic Engine:    {_monitor.Mode} — {_monitor.EngineStatusMessage}";
            Dispatcher.BeginInvoke(() => TxtDiagInfo.Text = info);
        });
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || e.Source != MainTabs) return;

        if (MainTabs.SelectedIndex == 5 && !_statsAutoRefreshTimer.IsEnabled)
            _statsAutoRefreshTimer.Start();

        switch (MainTabs.SelectedIndex)
        {
            case 1: RefreshBlockerTab(); break;
            case 2: RefreshRulesTab(); break;
            case 3: RefreshFiltersAndZonesTab(); break;
            case 4: RefreshQuotasTab(); break;
            case 5: RefreshStatsTab(); break;
            case 6: RefreshHistoryTab(); break;
            case 7: RefreshToolsRemoteAndDiagnostics(); break;
        }
    }

    // === RULE / BLOCKER / FILTER / ZONE / QUOTA BUTTON HANDLERS ===
    private void OpenRuleEditor(TrafficRule? rule)
    {
        var dlg = new RuleEditorWindow(rule, _monitor.Config.GetFiltersSnapshot(), _monitor.Config.GetZonesSnapshot()) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _monitor.Config.AddOrUpdateRule(dlg.Rule);
            RefreshAllSecondaryTabs();
        }
    }

    private void BtnNewRule_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        OpenRuleEditor(null);
    }

    private void BtnAddBlockerRule_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        OpenRuleEditor(new TrafficRule { RuleType = RuleType.Blocker, Direction = TrafficDirection.Both, BlockerAction = BlockerAction.Deny });
    }

    private void BtnNewQuota_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        OpenRuleEditor(new TrafficRule { RuleType = RuleType.Quota, Direction = TrafficDirection.Both, QuotaLimitBytes = 5L * 1024 * 1024 * 1024 });
    }

    private void BtnEditRule_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridAllRules.SelectedItem is RuleDisplayRow row) OpenRuleEditor(row.Raw);
    }

    private void BtnDuplicateRule_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridAllRules.SelectedItem is RuleDisplayRow row)
        {
            var copy = System.Text.Json.JsonSerializer.Deserialize<TrafficRule>(System.Text.Json.JsonSerializer.Serialize(row.Raw));
            if (copy != null)
            {
                copy.Id = Guid.NewGuid().ToString("N");
                copy.Name += " (Copy)";
                _monitor.Config.AddOrUpdateRule(copy);
                RefreshAllSecondaryTabs();
            }
        }
    }

    private void BtnDeleteRule_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridAllRules.SelectedItem is RuleDisplayRow row)
        {
            _monitor.Config.RemoveRule(row.Id);
            WindowsFirewallSync.RemoveRuleFromWindowsFirewall(row.Id);
            RefreshAllSecondaryTabs();
        }
    }

    private void BtnRuleUp_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridAllRules.SelectedItem is RuleDisplayRow row) _monitor.Config.MoveRuleOrder(row.Id, -1);
    }

    private void BtnRuleDown_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridAllRules.SelectedItem is RuleDisplayRow row) _monitor.Config.MoveRuleOrder(row.Id, 1);
    }

    private void CmbRuleTypeFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializing) RefreshRulesTab();
    }

    private void ChkRuleRowEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) { RefreshAllSecondaryTabs(); return; }
        TrafficRule? rule = (sender as FrameworkElement)?.DataContext switch
        {
            RuleDisplayRow r => r.Raw,
            TrafficRule t => t,
            _ => null
        };
        if (rule != null)
        {
            rule.IsEnabled = !rule.IsEnabled;
            _monitor.Config.AddOrUpdateRule(rule);
        }
    }

    private void BtnBlockerModePreset_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        string tag = (sender as FrameworkElement)?.Tag?.ToString() ?? "Normal";
        SelectComboByTag(CmbBlockerMode, tag);
    }

    private void BtnEditSelectedBlockerRule_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridBlockerRules.SelectedItem is TrafficRule r) OpenRuleEditor(r);
    }

    private void BtnDeleteSelectedBlockerRule_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridBlockerRules.SelectedItem is TrafficRule r)
        {
            _monitor.Config.RemoveRule(r.Id);
            WindowsFirewallSync.RemoveRuleFromWindowsFirewall(r.Id);
        }
    }

    private void BtnSyncWinFw_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = WindowsFirewallSync.SyncBlockerRules(_monitor.Config.GetRulesSnapshot());
        MessageBox.Show(msg, "Windows Defender Firewall Sync", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnTestAskPopup_Click(object sender, RoutedEventArgs e)
    {
        var demoReq = new BlockerAskRequest
        {
            FlowSignature = "demo_" + Guid.NewGuid().ToString("N"),
            AppName = "SampleApp.exe (Interactive Ask Test)",
            AppPath = Environment.ProcessPath ?? @"C:\Windows\System32\notepad.exe",
            Publisher = "NetLimiter Pro Firewall Test",
            IsSigned = true,
            Pid = Environment.ProcessId,
            RemoteIp = "93.184.216.34",
            RemoteHost = "example.com",
            RemotePort = 443,
            LocalPort = 54321,
            Protocol = ProtocolType.TCP,
            Direction = TrafficDirection.Outbound,
            Zone = NetworkZone.Internet,
            TimeoutSeconds = 30
        };
        var popup = new BlockerAskWindow(demoReq, (r, dec) =>
        {
            MessageBox.Show($"Firewall Ask Decision recorded: {dec.Action} (Remember={dec.RememberPermanently}, Scope={dec.Scope})",
                "Blocker Ask Test", MessageBoxButton.OK, MessageBoxImage.Information);
        });
        popup.Show();
    }

    private void BtnNewFilter_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        var dlg = new FilterEditorWindow(null) { Owner = this };
        if (dlg.ShowDialog() == true)
            _monitor.Config.AddOrUpdateFilter(dlg.Filter);
    }

    private void BtnEditFilter_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridFilters.SelectedItem is TrafficFilter f)
        {
            var dlg = new FilterEditorWindow(f) { Owner = this };
            if (dlg.ShowDialog() == true)
                _monitor.Config.AddOrUpdateFilter(dlg.Filter);
        }
    }

    private void BtnDeleteFilter_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridFilters.SelectedItem is TrafficFilter f)
        {
            if (f.IsBuiltIn)
                MessageBox.Show("Built-in NetLimiter filters cannot be deleted.", "Filters", MessageBoxButton.OK, MessageBoxImage.Information);
            else
                _monitor.Config.RemoveFilter(f.Id);
        }
    }

    private void BtnAddZone_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        var nameDlg = new QuickInputWindow("Add Custom Network Zone", "Zone Name (e.g. Office VPN, Home NAS):", "My Custom Zone") { Owner = this };
        if (nameDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(nameDlg.ResultText)) return;

        var cidrDlg = new QuickInputWindow("Zone Subnets", $"Enter comma-separated CIDRs or IP ranges for '{nameDlg.ResultText}':", "10.8.0.0/24, 192.168.50.0/24") { Owner = this };
        if (cidrDlg.ShowDialog() != true || string.IsNullOrWhiteSpace(cidrDlg.ResultText)) return;

        _monitor.Config.AddOrUpdateZone(new CustomZone
        {
            Name = nameDlg.ResultText,
            Cidrs = cidrDlg.ResultText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            Description = "User-defined custom zone",
            IsTrusted = true
        });
    }

    private void BtnDeleteZone_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridZones.SelectedItem is ZoneDisplayRow row)
            _monitor.Config.RemoveZone(row.Raw.Id);
    }

    private void BtnResetQuota_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridQuotas.SelectedItem is QuotaDisplayRow row)
        {
            _monitor.Rules.ResetQuota(row.RuleId);
            RefreshQuotasTab();
        }
    }

    private void BtnDeleteQuota_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridQuotas.SelectedItem is QuotaDisplayRow row)
        {
            _monitor.Rules.ResetQuota(row.RuleId);
            _monitor.Config.RemoveRule(row.RuleId);
        }
    }

    // === STATS & HISTORY HANDLERS ===
    private void CmbStatsRange_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitializing) RefreshStatsTab();
    }

    private void BtnRefreshStats_Click(object sender, RoutedEventArgs e) => RefreshStatsTab();

    private void ChkStatsShowPaths_Changed(object sender, RoutedEventArgs e)
    {
        if (ColStatsAppPath != null)
            ColStatsAppPath.Visibility = ChkStatsShowPaths.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StatsSubTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || e.Source != StatsSubTabs) return;
        RefreshStatsTab();
    }

    private void BtnClearStatsChartFilter_Click(object sender, RoutedEventArgs e)
    {
        _activeStatsAppFilter = null;
        _activeStatsWebFilter = null;
        _activeStatsFilterDisplay = null;
        GridStatsApps.SelectedItem = null;
        GridStatsWebsites.SelectedItem = null;
        RefreshStatsTab();
    }

    private void GridStatsApps_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (GridStatsApps.SelectedItem is StatsAppDisplayRow row)
        {
            _activeStatsWebFilter = null;
            _activeStatsAppFilter = row.AppPath;
            _activeStatsFilterDisplay = row.AppName;
            RefreshStatsTab(appPathFilter: row.AppPath, filterDisplayName: row.AppName);
        }
    }

    private void GridStatsWebsites_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (GridStatsWebsites.SelectedItem is StatsWebsiteDisplayRow row)
        {
            _activeStatsAppFilter = null;
            _activeStatsWebFilter = row.HostKey;
            _activeStatsFilterDisplay = row.DisplayHost;
            RefreshStatsTab(websiteHostFilter: row.HostKey, filterDisplayName: row.DisplayHost);
        }
    }

    private void CtxStatsOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (GridStatsApps.SelectedItem is StatsAppDisplayRow row && !string.IsNullOrWhiteSpace(row.AppPath) && File.Exists(row.AppPath))
            Process.Start("explorer.exe", $"/select,\"{row.AppPath}\"");
    }

    private void CtxStatsCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (GridStatsApps.SelectedItem is StatsAppDisplayRow row && !string.IsNullOrWhiteSpace(row.AppPath))
            Clipboard.SetText(row.AppPath);
    }

    private void CtxStatsTogglePathCol_Click(object sender, RoutedEventArgs e)
    {
        ChkStatsShowPaths.IsChecked = !(ChkStatsShowPaths.IsChecked == true);
    }

    private void CtxStatsWebWhois_Click(object sender, RoutedEventArgs e)
    {
        if (GridStatsWebsites.SelectedItem is not StatsWebsiteDisplayRow row) return;
        TxtToolTarget.Text = !string.IsNullOrEmpty(row.SampleIp) ? row.SampleIp : row.DisplayHost;
        MainTabs.SelectedIndex = 7;
        BtnRunWhois_Click(sender, e);
    }

    private void CtxStatsWebTrace_Click(object sender, RoutedEventArgs e)
    {
        if (GridStatsWebsites.SelectedItem is not StatsWebsiteDisplayRow row) return;
        TxtToolTarget.Text = !string.IsNullOrEmpty(row.SampleIp) ? row.SampleIp : row.DisplayHost;
        MainTabs.SelectedIndex = 7;
        BtnRunTrace_Click(sender, e);
    }

    private void CtxStatsWebPing_Click(object sender, RoutedEventArgs e)
    {
        if (GridStatsWebsites.SelectedItem is not StatsWebsiteDisplayRow row) return;
        TxtToolTarget.Text = !string.IsNullOrEmpty(row.SampleIp) ? row.SampleIp : row.DisplayHost;
        MainTabs.SelectedIndex = 7;
        BtnRunPing_Click(sender, e);
    }

    private void CtxStatsWebCopy_Click(object sender, RoutedEventArgs e)
    {
        if (GridStatsWebsites.SelectedItem is StatsWebsiteDisplayRow row)
            Clipboard.SetText(string.IsNullOrEmpty(row.SampleIp) ? row.DisplayHost : $"{row.DisplayHost} ({row.SampleIp})");
    }

    private void CtxStatsWebBlock_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (GridStatsWebsites.SelectedItem is not StatsWebsiteDisplayRow row) return;
        string ip = !string.IsNullOrEmpty(row.SampleIp) ? row.SampleIp : row.DisplayHost;
        _monitor.Config.AddOrUpdateRule(new TrafficRule
        {
            Name = $"Block Website - {row.DisplayHost}",
            IsEnabled = true,
            RuleType = RuleType.Blocker,
            BlockerAction = BlockerAction.Deny,
            Direction = TrafficDirection.Both,
            IsGlobalComputerRule = true,
            RemoteIp = ip
        });
        RefreshAllSecondaryTabs();
        MessageBox.Show($"Created Blocker rule for {row.DisplayHost} ({ip}).", "Website Blocked", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Snapshot || (e.Key == Key.S && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
        {
            e.Handled = true;
            CaptureAndSaveScreenshot(promptSave: false);
        }
    }

    private void BtnCaptureScreenshot_Click(object sender, RoutedEventArgs e) => CaptureAndSaveScreenshot(promptSave: false);

    private void CaptureAndSaveScreenshot(bool promptSave)
    {
        try
        {
            var visual = (Visual)Content;
            int w = Math.Max(1, (int)ActualWidth);
            int h = Math.Max(1, (int)ActualHeight);
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);

            // Copy directly to Clipboard so user can Ctrl+V immediately (works even when elevated!)
            Clipboard.SetImage(rtb);

            string shotsDir = Path.Combine(DataPaths.DataDirectory, "screenshots");
            Directory.CreateDirectory(shotsDir);
            string filePath = Path.Combine(shotsDir, $"NetLimiterPro_{DateTime.Now:yyyyMMdd_HHmmss}.png");

            if (promptSave)
            {
                var dlg = new SaveFileDialog { Filter = "PNG Image (*.png)|*.png", FileName = Path.GetFileName(filePath) };
                if (dlg.ShowDialog() != true) return;
                filePath = dlg.FileName;
            }

            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using (var fs = File.Create(filePath)) enc.Save(fs);

            ShowTrayBalloon("Screenshot Captured", $"Copied to Clipboard & saved:\n{filePath}");
            StatusEngineText.Text = $"Screenshot copied to Clipboard & saved ({Path.GetFileName(filePath)})";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Screenshot failed: {ex.Message}", "Screenshot", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnClearStats_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        if (MessageBox.Show("Clear ALL stored traffic statistics and connection history?", "Clear Statistics",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
        {
            _monitor.StatsDb.ClearAllStats();
            RefreshStatsTab();
            RefreshHistoryTab();
        }
    }

    private void BtnRefreshHistory_Click(object sender, RoutedEventArgs e) => RefreshHistoryTab();

    // === NETWORK TOOLS (WHOIS, TRACEROUTE, PING) ===
    private async void BtnRunWhois_Click(object sender, RoutedEventArgs e)
    {
        string target = TxtToolTarget.Text.Trim();
        TxtToolOutput.Text = $"Running WHOIS lookup for {target}...\r\n";
        TxtToolOutput.Text = await NetworkDiagnostics.WhoisLookupAsync(target);
    }

    private async void BtnRunTrace_Click(object sender, RoutedEventArgs e)
    {
        string target = TxtToolTarget.Text.Trim();
        TxtToolOutput.Text = $"Tracing route to {target} (max 30 hops)...\r\nHop   RTT        IP Address           Hostname\r\n---------------------------------------------------------------\r\n";
        try
        {
            await NetworkDiagnostics.TracerouteAsync(target, 30, 1800, hop =>
            {
                Dispatcher.Invoke(() =>
                {
                    TxtToolOutput.AppendText($"{hop.Hop,3}   {hop.Latency,-10} {hop.IpAddress,-20} {hop.Hostname}\r\n");
                    TxtToolOutput.ScrollToEnd();
                });
            });
            TxtToolOutput.AppendText("\r\nTrace complete.\r\n");
        }
        catch (Exception ex) { TxtToolOutput.AppendText($"\r\nTraceroute error: {ex.Message}\r\n"); }
    }

    private async void BtnRunPing_Click(object sender, RoutedEventArgs e)
    {
        string target = TxtToolTarget.Text.Trim();
        TxtToolOutput.Text = $"Pinging {target}...\r\n";
        try
        {
            var samples = await NetworkDiagnostics.PingAsync(target, 4, 2000, s =>
            {
                Dispatcher.Invoke(() =>
                {
                    TxtToolOutput.AppendText(s.Success
                        ? $"Reply from {s.Address}: seq={s.Sequence} time={s.RoundtripMs}ms TTL={s.Ttl}\r\n"
                        : $"Seq={s.Sequence}: {s.Status}\r\n");
                });
            });
            int ok = samples.Count(x => x.Success);
            double avg = ok > 0 ? samples.Where(x => x.Success).Average(x => x.RoundtripMs) : 0;
            TxtToolOutput.AppendText($"\r\nSummary: Sent={samples.Count}, Received={ok}, Loss={(samples.Count - ok) * 100 / Math.Max(1, samples.Count)}%, Avg={avg:0.0}ms\r\n");
        }
        catch (Exception ex) { TxtToolOutput.AppendText($"\r\nPing error: {ex.Message}\r\n"); }
    }

    private void BtnClearToolOut_Click(object sender, RoutedEventArgs e) => TxtToolOutput.Clear();

    // === REMOTE ADMIN & SERVICE CONTROLS ===
    private void BtnStartRemote_Click(object sender, RoutedEventArgs e)
    {
        _monitor.Config.Settings.RemoteAdminEnabled = true;
        _monitor.Config.SaveSettings();
        _remoteServer.Start();
        RefreshToolsRemoteAndDiagnostics();
    }

    private void BtnStopRemote_Click(object sender, RoutedEventArgs e)
    {
        _remoteServer.Stop();
        RefreshToolsRemoteAndDiagnostics();
    }

    private void BtnOpenWebUi_Click(object sender, RoutedEventArgs e)
    {
        if (!_remoteServer.IsRunning) _remoteServer.Start();
        if (_remoteServer.IsRunning)
            Process.Start(new ProcessStartInfo(_remoteServer.ListenUrl) { UseShellExecute = true });
        else
            MessageBox.Show($"Could not start Remote Web Server: {_remoteServer.LastError}", "Remote Admin", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void BtnRefreshDiag_Click(object sender, RoutedEventArgs e) => RefreshToolsRemoteAndDiagnostics();

    private void BtnInstallService_Click(object sender, RoutedEventArgs e) => RunServiceCmd("install");
    private void BtnStartService_Click(object sender, RoutedEventArgs e) => RunServiceCmd("start");
    private void BtnStopService_Click(object sender, RoutedEventArgs e) => RunServiceCmd("stop");
    private void BtnUninstallService_Click(object sender, RoutedEventArgs e) => RunServiceCmd("uninstall");

    private void RunServiceCmd(string action)
    {
        var (ok, output) = NetworkDiagnostics.ControlWindowsService(action, Environment.ProcessPath ?? "");
        MessageBox.Show(string.IsNullOrWhiteSpace(output) ? (ok ? "Success." : "Failed.") : output,
            $"Windows Service ({action})", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        RefreshToolsRemoteAndDiagnostics();
    }

    // === MENU, OPTIONS, THEME, ELEVATION ===
    private void BtnOptions_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        var dlg = new OptionsWindow(_monitor.Config, _monitor.StatsDb) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            if (dlg.ThemeChanged)
            {
                ThemeManager.ApplyTheme(_monitor.Config.Settings.DarkMode);
                MenuDarkMode.IsChecked = _monitor.Config.Settings.DarkMode;
                BtnTheme.Content = _monitor.Config.Settings.DarkMode ? "☀" : "🌙";
            }
            if (dlg.RemoteServerNeedsRestart)
            {
                _remoteServer.Stop();
                if (_monitor.Config.Settings.RemoteAdminEnabled) _remoteServer.Start();
            }
            InitializeUiFromSettings();
            RefreshToolsRemoteAndDiagnostics();
        }
    }

    private void BtnToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        bool dark = !_monitor.Config.Settings.DarkMode;
        _monitor.Config.Settings.DarkMode = dark;
        _monitor.Config.SaveSettings();
        ThemeManager.ApplyTheme(dark);
        MenuDarkMode.IsChecked = dark;
        BtnTheme.Content = dark ? "☀" : "🌙";
    }

    private void ToggleInfoPanel_Click(object sender, RoutedEventArgs e)
    {
        bool show = InfoPanelRoot.Visibility != Visibility.Visible;
        SetInfoPanelVisible(show);
        _monitor.Config.Settings.ShowInfoPanel = show;
        _monitor.Config.SaveSettings();
    }

    private void SetInfoPanelVisible(bool visible)
    {
        InfoPanelRoot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ColSplitter.Width = visible ? new GridLength(5) : new GridLength(0);
        ColInfoPanel.Width = visible ? new GridLength(345) : new GridLength(0);
        ColInfoPanel.MinWidth = visible ? 260 : 0;
        MenuShowInfo.IsChecked = visible;
    }

    private void MenuShowOffline_Click(object sender, RoutedEventArgs e)
    {
        _monitor.Config.Settings.ShowOfflineApps = MenuShowOffline.IsChecked;
        _monitor.Config.SaveSettings();
    }

    private void MenuExpandAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var a in _lastSnapshot.Apps) _expandedAppKeys.Add(a.AppKey);
        ApplySnapshotToUi(_lastSnapshot);
    }

    private void MenuCollapseAll_Click(object sender, RoutedEventArgs e)
    {
        _expandedAppKeys.Clear();
        ApplySnapshotToUi(_lastSnapshot);
    }

    private void BtnElevate_Click(object sender, RoutedEventArgs e)
    {
        if (_monitor.IsElevated)
        {
            MessageBox.Show("NetLimiter Pro is already running with Administrator privileges.", "Elevated", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            string exe = Environment.ProcessPath ?? "";
            if (string.IsNullOrEmpty(exe)) return;
            ((App)Application.Current).ReleaseSingleInstanceMutex();
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            ExitCompletely();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Elevation cancelled or failed: {ex.Message}", "UAC Elevation", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void MenuExportConfig_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "JSON Config (*.json)|*.json", FileName = "netlimiter-pro-config.json" };
        if (dlg.ShowDialog() == true)
        {
            _monitor.Config.ExportBundle(dlg.FileName);
            MessageBox.Show("Configuration exported successfully.", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void MenuImportConfig_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureUnlocked()) return;
        var dlg = new OpenFileDialog { Filter = "JSON Config (*.json)|*.json" };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                _monitor.Config.ImportBundle(dlg.FileName);
                InitializeUiFromSettings();
                RefreshAllSecondaryTabs();
                MessageBox.Show("Configuration imported successfully.", "Import", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex) { MessageBox.Show($"Import error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }

    private void MenuExportStatsCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Filter = "CSV Spreadsheet (*.csv)|*.csv", FileName = $"netlimiter-stats-{DateTime.Now:yyyyMMdd}.csv" };
        if (dlg.ShowDialog() == true)
        {
            _monitor.StatsDb.ExportStatsCsv(dlg.FileName, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);
            MessageBox.Show("Traffic statistics exported to CSV.", "Export CSV", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void MenuOpenDataFolder_Click(object sender, RoutedEventArgs e)
        => Process.Start("explorer.exe", DataPaths.DataDirectory);

    private void MenuMinToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        ShowInTaskbar = false;
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e) => ExitCompletely();

    private void MenuDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedIndex = 7;
        RefreshToolsRemoteAndDiagnostics();
    }

    private async void MenuCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesInteractiveAsync(userInitiated: true);
    }

    private async Task CheckForUpdatesInteractiveAsync(bool userInitiated)
    {
        if (_isCheckingUpdates) return;
        _isCheckingUpdates = true;

        try
        {
            if (userInitiated && _cachedAvailableUpdate?.UpdateAvailable == true)
            {
                // Still re-check fresh from GitHub in case an even newer release arrived
            }

            if (userInitiated)
                MenuCheckUpdates.Header = "⏳ Checking Updates...";

            var result = await _updater.CheckForUpdatesAsync();

            if (!result.Success)
            {
                MenuCheckUpdates.Header = "⬆ Check for _Updates";
                if (userInitiated)
                    MessageBox.Show($"Could not check GitHub for updates:\n{result.ErrorMessage}", "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (result.UpdateAvailable)
            {
                _cachedAvailableUpdate = result;
                MenuCheckUpdates.Header = $"⬆ Update Available (v{result.LatestVersion})";
                MenuCheckUpdates.Foreground = TryFindResource("SuccessGreenBrush") as Brush ?? Brushes.ForestGreen;
                MenuCheckUpdates.FontWeight = FontWeights.Bold;

                bool shouldPrompt = userInitiated || _notifiedUpdateTag != result.TagName;
                if (shouldPrompt)
                {
                    _notifiedUpdateTag = result.TagName;
                    ShowTrayBalloon("NetLimiter Pro Update Available", $"Version v{result.LatestVersion} is available on GitHub (installed: v{result.CurrentVersion}).");

                    if (userInitiated || (IsVisible && WindowState != WindowState.Minimized))
                    {
                        var dlg = new UpdateDialog(_updater, result, ExitCompletely) { Owner = this };
                        dlg.ShowDialog();
                    }
                }
            }
            else
            {
                MenuCheckUpdates.Header = "⬆ Check for _Updates";
                if (userInitiated)
                {
                    MessageBox.Show(
                        $"You are running the latest version of NetLimiter Pro (v{result.CurrentVersion}).",
                        "Up to Date", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
        }
        finally
        {
            _isCheckingUpdates = false;
        }
    }

    private void MenuAbout_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            $"NetLimiter Pro v{GitHubUpdateService.CurrentVersionString} (Open Windows Desktop Edition)\n\n" +
            "Complete Network Monitor, Per-App Bandwidth Shaper, Priority QoS, Interactive Firewall Blocker, Data Quotas, Rule Scheduler, Long-Term SQLite Stats (By App & Website), Connection History, WHOIS/Traceroute/Ping Tools, Remote Web Admin API, and GitHub Auto-Updater.\n\n" +
            $"Engine: {_monitor.Mode}\n" +
            $"Data Folder: {DataPaths.DataDirectory}\n" +
            $"GitHub: https://github.com/basembahy/NetLimiterFree",
            "About NetLimiter Pro", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static void SelectComboByTag(ComboBox cb, string tag)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
        }
    }
}
