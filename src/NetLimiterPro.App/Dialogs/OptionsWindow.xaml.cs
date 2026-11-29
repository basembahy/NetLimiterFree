using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Storage;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.App.Dialogs;

public partial class OptionsWindow : Window
{
    private readonly ConfigStore _config;
    private readonly StatsDatabase _statsDb;

    public bool RemoteServerNeedsRestart { get; private set; }
    public bool ThemeChanged { get; private set; }

    public OptionsWindow(ConfigStore config, StatsDatabase statsDb)
    {
        InitializeComponent();
        _config = config;
        _statsDb = statsDb;

        CmbSpeedUnit.ItemsSource = Enum.GetValues<SpeedUnit>();
        CmbBlockerMode.ItemsSource = Enum.GetValues<BlockerMode>();

        var s = config.Settings;
        ChkDarkMode.IsChecked = s.DarkMode;
        ChkMinToTray.IsChecked = s.MinimizeToTrayOnClose;
        ChkStartWithWindows.IsChecked = s.StartWithWindows;
        ChkStartMinimized.IsChecked = s.StartMinimized;
        ChkAutoCheckUpdates.IsChecked = s.AutoCheckUpdates;
        ChkResolveDns.IsChecked = s.ResolveHostnames;
        ChkShowOffline.IsChecked = s.ShowOfflineApps;
        CmbSpeedUnit.SelectedItem = s.SpeedUnit;
        TxtRefreshMs.Text = s.RefreshIntervalMs.ToString();

        CmbBlockerMode.SelectedItem = s.BlockerMode;
        TxtAskTimeout.Text = s.BlockerAskTimeoutSeconds.ToString();
        CmbAskDefault.SelectedIndex = s.BlockerAskTimeoutDefault == BlockerAction.Allow ? 1 : 0;
        ChkSyncWinFw.IsChecked = s.SyncWindowsFirewall;
        TxtDataDir.Text = $"Data Folder: {DataPaths.DataDirectory}";

        ChkStatsEnabled.IsChecked = s.StatsEnabled;
        ChkHistoryEnabled.IsChecked = s.ConnectionHistoryEnabled;
        TxtStatsDays.Text = s.StatsRetentionDays.ToString();
        TxtHistDays.Text = s.HistoryRetentionDays.ToString();

        ChkRemoteEnabled.IsChecked = s.RemoteAdminEnabled;
        ChkRemoteLan.IsChecked = s.RemoteAdminAllowLan;
        TxtRemotePort.Text = s.RemoteAdminPort.ToString();
        ChkRemoteAuth.IsChecked = s.RemoteRequireAuth;
        TxtRemoteUser.Text = s.RemoteAdminUsername;
        TxtApiKey.Text = s.RemoteApiKey;

        ChkAccessControl.IsChecked = s.AccessControlEnabled;
        TxtPermittedUsers.Text = string.Join(", ", s.PermittedWindowsUsers);
    }

    private void BtnPurge_Click(object sender, RoutedEventArgs e)
    {
        int sd = int.TryParse(TxtStatsDays.Text, out var a) ? a : 365;
        int hd = int.TryParse(TxtHistDays.Text, out var b) ? b : 30;
        _statsDb.PurgeOldData(sd, hd);
        MessageBox.Show("Expired statistics and history records purged.", "NetLimiter Pro", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnRegenKey_Click(object sender, RoutedEventArgs e)
    {
        TxtApiKey.Text = Guid.NewGuid().ToString("N");
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        var s = _config.Settings;
        bool oldDark = s.DarkMode;
        bool oldRemoteEn = s.RemoteAdminEnabled;
        bool oldRemoteLan = s.RemoteAdminAllowLan;
        int oldPort = s.RemoteAdminPort;

        s.DarkMode = ChkDarkMode.IsChecked == true;
        s.MinimizeToTrayOnClose = ChkMinToTray.IsChecked == true;
        s.StartWithWindows = ChkStartWithWindows.IsChecked == true;
        s.StartMinimized = ChkStartMinimized.IsChecked == true;
        s.AutoCheckUpdates = ChkAutoCheckUpdates.IsChecked == true;
        s.ResolveHostnames = ChkResolveDns.IsChecked == true;
        s.ShowOfflineApps = ChkShowOffline.IsChecked == true;
        if (CmbSpeedUnit.SelectedItem is SpeedUnit su) s.SpeedUnit = su;
        if (int.TryParse(TxtRefreshMs.Text, out int rMs)) s.RefreshIntervalMs = Math.Clamp(rMs, 500, 5000);

        if (CmbBlockerMode.SelectedItem is BlockerMode bm) s.BlockerMode = bm;
        if (int.TryParse(TxtAskTimeout.Text, out int tSec)) s.BlockerAskTimeoutSeconds = Math.Clamp(tSec, 5, 180);
        s.BlockerAskTimeoutDefault = CmbAskDefault.SelectedIndex == 1 ? BlockerAction.Allow : BlockerAction.Deny;
        s.SyncWindowsFirewall = ChkSyncWinFw.IsChecked == true;

        s.StatsEnabled = ChkStatsEnabled.IsChecked == true;
        s.ConnectionHistoryEnabled = ChkHistoryEnabled.IsChecked == true;
        if (int.TryParse(TxtStatsDays.Text, out int sd)) s.StatsRetentionDays = Math.Clamp(sd, 1, 3650);
        if (int.TryParse(TxtHistDays.Text, out int hd)) s.HistoryRetentionDays = Math.Clamp(hd, 1, 365);

        s.RemoteAdminEnabled = ChkRemoteEnabled.IsChecked == true;
        s.RemoteAdminAllowLan = ChkRemoteLan.IsChecked == true;
        if (int.TryParse(TxtRemotePort.Text, out int port)) s.RemoteAdminPort = Math.Clamp(port, 1024, 65535);
        s.RemoteRequireAuth = ChkRemoteAuth.IsChecked == true;
        s.RemoteAdminUsername = TxtRemoteUser.Text.Trim();
        if (!string.IsNullOrEmpty(PwdRemotePass.Password))
            s.RemoteAdminPasswordHash = FormatHelper.HashSecret(PwdRemotePass.Password);
        s.RemoteApiKey = TxtApiKey.Text.Trim();

        s.AccessControlEnabled = ChkAccessControl.IsChecked == true;
        if (!string.IsNullOrEmpty(PwdAdminPin.Password))
            s.AdminPinHash = FormatHelper.HashSecret(PwdAdminPin.Password);
        s.PermittedWindowsUsers = TxtPermittedUsers.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        StartupManager.ApplyAutoStart(s.StartWithWindows, Environment.ProcessPath, startMinimized: true);
        _config.SaveSettings();

        ThemeChanged = oldDark != s.DarkMode;
        RemoteServerNeedsRestart = oldRemoteEn != s.RemoteAdminEnabled || oldRemoteLan != s.RemoteAdminAllowLan || oldPort != s.RemoteAdminPort;

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
