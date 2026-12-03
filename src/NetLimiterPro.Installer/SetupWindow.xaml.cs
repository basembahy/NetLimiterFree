using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using WinForms = System.Windows.Forms;

namespace NetLimiterPro.Installer;

public partial class SetupWindow : Window
{
    private readonly SetupEngine _engine = new();
    private readonly bool _isUninstall;
    private int _step = 1;
    private string _installedDir = "";

    public SetupWindow(bool isUninstall)
    {
        InitializeComponent();
        _isUninstall = isUninstall;

        var defaultOpts = new InstallOptions();
        TxtInstallDir.Text = defaultOpts.InstallDir;
        string pointer = Path.Combine(defaultOpts.InstallDir, "data_path.txt");
        TxtDataDir.Text = File.Exists(pointer) ? File.ReadAllText(pointer).Trim() : defaultOpts.DataDir;

        if (_isUninstall)
        {
            Title = "Uninstall NetLimiter Pro 5.7.4";
            PageWelcome.Visibility = Visibility.Collapsed;
            PageUninstall.Visibility = Visibility.Visible;
            Step1Lbl.Text = "1. Confirm";
            Step2Lbl.Text = "2. Removing";
            Step3Lbl.Text = "3. Complete";
            Step4Lbl.Visibility = Visibility.Collapsed;
            BtnNext.Content = "Uninstall";
            BtnNext.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        }
    }

    private void UpdateStepHighlights()
    {
        var active = Brushes.White;
        var muted = new SolidColorBrush(Color.FromRgb(148, 163, 184));
        Step1Lbl.Foreground = _step == 1 ? active : muted;
        Step2Lbl.Foreground = _step == 2 ? active : muted;
        Step3Lbl.Foreground = _step == 3 ? active : muted;
        Step4Lbl.Foreground = _step == 4 ? active : muted;
    }

    private void BtnBrowseInstall_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog { SelectedPath = TxtInstallDir.Text };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
            TxtInstallDir.Text = Path.Combine(dlg.SelectedPath, "NetLimiter Pro");
    }

    private void BtnBrowseData_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog { SelectedPath = TxtDataDir.Text };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
            TxtDataDir.Text = dlg.SelectedPath;
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        if (_step == 2)
        {
            _step = 1;
            PageOptions.Visibility = Visibility.Collapsed;
            PageWelcome.Visibility = Visibility.Visible;
            BtnBack.Visibility = Visibility.Collapsed;
            BtnNext.Content = "Next →";
            UpdateStepHighlights();
        }
    }

    private async void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_isUninstall)
        {
            if (_step == 1)
            {
                _step = 2;
                PageUninstall.Visibility = Visibility.Collapsed;
                PageProgress.Visibility = Visibility.Visible;
                TxtProgressTitle.Text = "Uninstalling NetLimiter Pro...";
                BtnNext.IsEnabled = false;
                BtnCancel.IsEnabled = false;
                UpdateStepHighlights();

                bool keepData = ChkKeepData.IsChecked == true;
                string dir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? TxtInstallDir.Text;
                try
                {
                    await Task.Run(() => _engine.Uninstall(dir, keepData,
                        p => Dispatcher.Invoke(() => BarProgress.Value = p),
                        m => Dispatcher.Invoke(() => { TxtLog.AppendText(m + "\r\n"); TxtLog.ScrollToEnd(); })));

                    _step = 3;
                    PageProgress.Visibility = Visibility.Collapsed;
                    PageDone.Visibility = Visibility.Visible;
                    TxtDoneTitle.Text = "Uninstall Complete";
                    TxtDoneDesc.Text = "NetLimiter Pro has been removed from your system.";
                    ChkLaunchNow.Visibility = Visibility.Collapsed;
                    BtnOpenFolder.Visibility = Visibility.Collapsed;
                    BtnNext.Content = "Finish";
                    BtnNext.Background = new SolidColorBrush(Color.FromRgb(37, 99, 235));
                    BtnNext.IsEnabled = true;
                    UpdateStepHighlights();
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Uninstall error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    BtnCancel.IsEnabled = true;
                }
            }
            else
            {
                Close();
            }
            return;
        }

        if (_step == 1)
        {
            _step = 2;
            PageWelcome.Visibility = Visibility.Collapsed;
            PageOptions.Visibility = Visibility.Visible;
            BtnBack.Visibility = Visibility.Visible;
            BtnNext.Content = "Install Now";
            UpdateStepHighlights();
        }
        else if (_step == 2)
        {
            _step = 3;
            PageOptions.Visibility = Visibility.Collapsed;
            PageProgress.Visibility = Visibility.Visible;
            BtnBack.Visibility = Visibility.Collapsed;
            BtnNext.IsEnabled = false;
            BtnCancel.IsEnabled = false;
            UpdateStepHighlights();

            var opts = new InstallOptions
            {
                InstallDir = TxtInstallDir.Text.Trim(),
                DataDir = TxtDataDir.Text.Trim(),
                CreateDesktopShortcut = ChkDesktop.IsChecked == true,
                CreateStartMenuShortcut = ChkStartMenu.IsChecked == true,
                StartWithWindows = ChkStartup.IsChecked == true,
                InstallWindowsService = ChkService.IsChecked == true,
                AddFirewallRule = ChkFirewall.IsChecked == true
            };
            _installedDir = opts.InstallDir;

            try
            {
                await Task.Run(() => _engine.Install(opts,
                    p => Dispatcher.Invoke(() => BarProgress.Value = p),
                    m => Dispatcher.Invoke(() => { TxtLog.AppendText(m + "\r\n"); TxtLog.ScrollToEnd(); })));

                _step = 4;
                PageProgress.Visibility = Visibility.Collapsed;
                PageDone.Visibility = Visibility.Visible;
                TxtDoneDesc.Text =
                    $"NetLimiter Pro 5.7.4 has been successfully installed!\n\n" +
                    $"Application Folder:\n{opts.InstallDir}\n\n" +
                    $"Data Folder:\n{opts.DataDir}";
                BtnNext.Content = "Finish";
                BtnNext.IsEnabled = true;
                BtnCancel.Visibility = Visibility.Collapsed;
                UpdateStepHighlights();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Installation failed:\n{ex.Message}", "Setup Error", MessageBoxButton.OK, MessageBoxImage.Error);
                BtnCancel.IsEnabled = true;
            }
        }
        else if (_step == 4)
        {
            if (ChkLaunchNow.IsChecked == true)
            {
                string exe = Path.Combine(_installedDir, "NetLimiterPro.exe");
                if (File.Exists(exe))
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = _installedDir });
            }
            Close();
        }
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_installedDir))
            Process.Start("explorer.exe", _installedDir);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();
}
