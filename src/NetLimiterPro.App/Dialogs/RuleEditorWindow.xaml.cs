using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.App.Dialogs;

public partial class RuleEditorWindow : Window
{
    public TrafficRule Rule { get; private set; }
    private readonly List<TrafficFilter> _filters;
    private readonly List<CustomZone> _zones;

    public RuleEditorWindow(TrafficRule? existing, List<TrafficFilter> filters, List<CustomZone> zones)
    {
        InitializeComponent();
        _filters = filters;
        _zones = zones;
        Rule = existing ?? new TrafficRule();

        PopulateLookups();
        LoadFromRule(Rule);
    }

    private void PopulateLookups()
    {
        CmbZone.Items.Add(new ComboBoxItem { Content = "Any Zone", Tag = "Any" });
        CmbZone.Items.Add(new ComboBoxItem { Content = "Internet", Tag = "Internet" });
        CmbZone.Items.Add(new ComboBoxItem { Content = "Local Network", Tag = "LocalNetwork" });
        CmbZone.Items.Add(new ComboBoxItem { Content = "Loopback", Tag = "Loopback" });
        foreach (var z in _zones)
            CmbZone.Items.Add(new ComboBoxItem { Content = $"Custom: {z.Name}", Tag = $"Custom:{z.Name}" });

        CmbFilter.Items.Add(new ComboBoxItem { Content = "(None — match directly)", Tag = "" });
        foreach (var f in _filters)
            CmbFilter.Items.Add(new ComboBoxItem { Content = f.Name, Tag = f.Id });
    }

    private void LoadFromRule(TrafficRule r)
    {
        TxtName.Text = r.Name;
        ChkEnabled.IsChecked = r.IsEnabled;
        ChkGlobal.IsChecked = r.IsGlobalComputerRule;
        TxtAppPath.Text = r.AppPath ?? r.AppName ?? "";
        TxtRemoteIp.Text = r.RemoteIp ?? "";
        TxtRemotePort.Text = r.RemotePort?.ToString() ?? "";

        SelectByTag(CmbRuleType, r.RuleType.ToString());
        SelectByTag(CmbDirection, r.Direction.ToString());
        SelectByTag(CmbProtocol, r.Protocol.ToString());
        SelectByTag(CmbFilter, r.FilterId ?? "");

        string zoneTag = r.Zone == NetworkZone.Custom && !string.IsNullOrEmpty(r.CustomZoneName)
            ? $"Custom:{r.CustomZoneName}" : r.Zone.ToString();
        SelectByTag(CmbZone, zoneTag);

        // Limit
        if (r.LimitBytesPerSec >= 1024 * 1024 && r.LimitBytesPerSec % (1024 * 1024) == 0)
        {
            TxtLimitVal.Text = (r.LimitBytesPerSec / (1024 * 1024)).ToString();
            CmbLimitUnit.SelectedIndex = 1; // MB/s
        }
        else
        {
            TxtLimitVal.Text = Math.Max(1, r.LimitBytesPerSec / 1024).ToString();
            CmbLimitUnit.SelectedIndex = 0; // KB/s
        }

        SelectByTag(CmbBlockerAction, r.BlockerAction.ToString());
        SelectByTag(CmbPriority, r.PriorityLevel.ToString());

        // Quota
        if (r.QuotaLimitBytes >= 1024L * 1024 * 1024)
        {
            TxtQuotaVal.Text = (r.QuotaLimitBytes / (1024.0 * 1024 * 1024)).ToString("0.##");
            CmbQuotaUnit.SelectedIndex = 1;
        }
        else
        {
            TxtQuotaVal.Text = Math.Max(1, r.QuotaLimitBytes / (1024 * 1024)).ToString();
            CmbQuotaUnit.SelectedIndex = 0;
        }
        SelectByTag(CmbQuotaPeriod, r.QuotaPeriod.ToString());
        SelectByTag(CmbQuotaAction, r.QuotaExceedAction.ToString());
        TxtQuotaFallback.Text = Math.Max(1, r.QuotaFallbackLimitBytesPerSec / 1024).ToString();

        // Schedule
        ChkScheduleEnabled.IsChecked = r.Schedule.Enabled;
        PnlSchedule.IsEnabled = r.Schedule.Enabled;
        ChkMon.IsChecked = r.Schedule.Monday;
        ChkTue.IsChecked = r.Schedule.Tuesday;
        ChkWed.IsChecked = r.Schedule.Wednesday;
        ChkThu.IsChecked = r.Schedule.Thursday;
        ChkFri.IsChecked = r.Schedule.Friday;
        ChkSat.IsChecked = r.Schedule.Saturday;
        ChkSun.IsChecked = r.Schedule.Sunday;
        TxtStartTime.Text = r.Schedule.StartTime.ToString(@"hh\:mm");
        TxtEndTime.Text = r.Schedule.EndTime.ToString(@"hh\:mm");

        UpdateTypePanels();
    }

    private static void SelectByTag(ComboBox cb, string tag)
    {
        foreach (ComboBoxItem item in cb.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private void CmbRuleType_Changed(object sender, SelectionChangedEventArgs e) => UpdateTypePanels();

    private void UpdateTypePanels()
    {
        if (PnlLimit == null) return;
        string tag = (CmbRuleType.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Limit";
        PnlLimit.Visibility = tag == "Limit" ? Visibility.Visible : Visibility.Collapsed;
        PnlBlocker.Visibility = tag == "Blocker" ? Visibility.Visible : Visibility.Collapsed;
        PnlPriority.Visibility = tag == "Priority" ? Visibility.Visible : Visibility.Collapsed;
        PnlQuota.Visibility = tag == "Quota" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ChkGlobal_Changed(object sender, RoutedEventArgs e)
    {
        if (TxtAppPath != null)
            TxtAppPath.IsEnabled = ChkGlobal.IsChecked != true;
    }

    private void ChkSchedule_Changed(object sender, RoutedEventArgs e)
    {
        if (PnlSchedule != null)
            PnlSchedule.IsEnabled = ChkScheduleEnabled.IsChecked == true;
    }

    private void BtnBrowseApp_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Application Executable",
            Filter = "Executables (*.exe)|*.exe|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            ChkGlobal.IsChecked = false;
            TxtAppPath.Text = dlg.FileName;
            if (string.IsNullOrWhiteSpace(TxtName.Text))
                TxtName.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string typeTag = (CmbRuleType.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Limit";
        Rule.RuleType = Enum.Parse<RuleType>(typeTag);
        Rule.IsEnabled = ChkEnabled.IsChecked == true;
        Rule.IsGlobalComputerRule = ChkGlobal.IsChecked == true;

        string dirTag = (CmbDirection.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Inbound";
        Rule.Direction = Enum.Parse<TrafficDirection>(dirTag);

        string protoTag = (CmbProtocol.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Any";
        Rule.Protocol = Enum.Parse<ProtocolType>(protoTag);

        string zoneTag = (CmbZone.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Any";
        if (zoneTag.StartsWith("Custom:"))
        {
            Rule.Zone = NetworkZone.Custom;
            Rule.CustomZoneName = zoneTag["Custom:".Length..];
        }
        else
        {
            Rule.Zone = Enum.Parse<NetworkZone>(zoneTag);
            Rule.CustomZoneName = null;
        }

        string fltTag = (CmbFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        Rule.FilterId = string.IsNullOrEmpty(fltTag) ? null : fltTag;

        if (!Rule.IsGlobalComputerRule)
        {
            string appTxt = TxtAppPath.Text.Trim();
            if (appTxt.Contains('\\') || appTxt.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                Rule.AppPath = appTxt;
                Rule.AppName = Path.GetFileNameWithoutExtension(appTxt);
            }
            else if (!string.IsNullOrEmpty(appTxt))
            {
                Rule.AppPath = null;
                Rule.AppName = appTxt;
            }
            else
            {
                Rule.AppPath = null;
                Rule.AppName = null;
            }
        }
        else
        {
            Rule.AppPath = null;
            Rule.AppName = "This Computer";
        }

        Rule.RemoteIp = string.IsNullOrWhiteSpace(TxtRemoteIp.Text) ? null : TxtRemoteIp.Text.Trim();
        Rule.RemotePort = int.TryParse(TxtRemotePort.Text.Trim(), out int rp) && rp > 0 ? rp : null;

        // Parse Type-specific values
        string unitStr = (CmbLimitUnit.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "KB/s";
        if (FormatHelper.TryParseSpeedToBytesPerSec($"{TxtLimitVal.Text.Trim()} {unitStr}", out long bps))
            Rule.LimitBytesPerSec = bps;

        string blkTag = (CmbBlockerAction.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Deny";
        Rule.BlockerAction = Enum.Parse<BlockerAction>(blkTag);

        string prioTag = (CmbPriority.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Normal";
        Rule.PriorityLevel = Enum.Parse<PriorityLevel>(prioTag);

        string qUnit = (CmbQuotaUnit.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "GB";
        if (FormatHelper.TryParseSizeToBytes($"{TxtQuotaVal.Text.Trim()} {qUnit}", out long qBytes))
            Rule.QuotaLimitBytes = qBytes;
        Rule.QuotaPeriod = Enum.Parse<QuotaPeriod>((CmbQuotaPeriod.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Daily");
        Rule.QuotaExceedAction = Enum.Parse<QuotaExceedAction>((CmbQuotaAction.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Block");
        if (long.TryParse(TxtQuotaFallback.Text.Trim(), out long fbKb) && fbKb > 0)
            Rule.QuotaFallbackLimitBytesPerSec = fbKb * 1024;

        // Schedule
        Rule.Schedule.Enabled = ChkScheduleEnabled.IsChecked == true;
        Rule.Schedule.Monday = ChkMon.IsChecked == true;
        Rule.Schedule.Tuesday = ChkTue.IsChecked == true;
        Rule.Schedule.Wednesday = ChkWed.IsChecked == true;
        Rule.Schedule.Thursday = ChkThu.IsChecked == true;
        Rule.Schedule.Friday = ChkFri.IsChecked == true;
        Rule.Schedule.Saturday = ChkSat.IsChecked == true;
        Rule.Schedule.Sunday = ChkSun.IsChecked == true;
        if (TimeSpan.TryParse(TxtStartTime.Text.Trim(), out var st)) Rule.Schedule.StartTime = st;
        if (TimeSpan.TryParse(TxtEndTime.Text.Trim(), out var et)) Rule.Schedule.EndTime = et;

        Rule.Name = string.IsNullOrWhiteSpace(TxtName.Text)
            ? $"{Rule.RuleType} - {(Rule.IsGlobalComputerRule ? "Global" : Rule.AppName ?? "Filter")}"
            : TxtName.Text.Trim();

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
