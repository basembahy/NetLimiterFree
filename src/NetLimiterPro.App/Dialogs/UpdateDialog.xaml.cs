using System.Diagnostics;
using System.Windows;
using NetLimiterPro.Core.Updates;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.App.Dialogs;

public partial class UpdateDialog : Window
{
    private readonly GitHubUpdateService _updater;
    private readonly UpdateCheckResult _update;
    private readonly Action _onReadyToExit;
    private CancellationTokenSource? _cts;

    public UpdateDialog(GitHubUpdateService updater, UpdateCheckResult update, Action onReadyToExit)
    {
        InitializeComponent();
        _updater = updater;
        _update = update;
        _onReadyToExit = onReadyToExit;

        bool installed = GitHubUpdateService.IsInstalledEdition();
        var chosenAsset = installed
            ? (update.SetupAsset ?? update.PortableZipAsset)
            : (update.PortableZipAsset ?? update.SetupAsset);

        TxtTitle.Text = string.IsNullOrWhiteSpace(update.ReleaseTitle) ? $"NetLimiter Pro {update.TagName} Available" : update.ReleaseTitle;
        TxtVersions.Text = $"Installed: v{update.CurrentVersion}   →   New: v{update.LatestVersion}" +
                           (chosenAsset != null ? $"   ({FormatHelper.FormatBytes(chosenAsset.Size)})" : "");

        bool isInstaller = chosenAsset?.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true || installed;
        TxtModeInfo.Text = isInstaller
            ? "Do you want to download and run the new Setup Installer now? Your saved rules, filters, quotas, and statistics database will be kept."
            : "Do you want to download and apply this Portable update now? NetLimiter Pro will replace the binaries automatically while preserving your Data folder, then restart.";

        TxtNotes.Text = string.IsNullOrWhiteSpace(update.ReleaseNotes)
            ? "New release published on GitHub."
            : update.ReleaseNotes.Trim();
    }

    private async void BtnInstall_Click(object sender, RoutedEventArgs e)
    {
        BtnInstall.IsEnabled = false;
        BtnOpenWeb.IsEnabled = false;
        BtnLater.Content = "Cancel";
        PnlProgress.Visibility = Visibility.Visible;
        _cts = new CancellationTokenSource();

        var progress = new Progress<(double Percent, string Status)>(p =>
        {
            BarDownload.Value = p.Percent;
            TxtProgressStatus.Text = p.Status;
        });

        try
        {
            var (readyToExit, message) = await _updater.DownloadAndLaunchUpdateAsync(_update, progress, _cts.Token);
            if (readyToExit)
            {
                TxtProgressStatus.Text = message;
                await Task.Delay(500);
                Close();
                _onReadyToExit();
            }
            else
            {
                MessageBox.Show(message, "Update", MessageBoxButton.OK, MessageBoxImage.Warning);
                ResetButtons();
            }
        }
        catch (OperationCanceledException)
        {
            TxtProgressStatus.Text = "Update download cancelled.";
            ResetButtons();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not download or apply update:\n{ex.Message}\n\nYou can also download it directly from GitHub.",
                "Update Error", MessageBoxButton.OK, MessageBoxImage.Error);
            ResetButtons();
        }
    }

    private void ResetButtons()
    {
        BtnInstall.IsEnabled = true;
        BtnOpenWeb.IsEnabled = true;
        BtnLater.Content = "Not Now";
        _cts?.Dispose();
        _cts = null;
    }

    private void BtnOpenWeb_Click(object sender, RoutedEventArgs e)
    {
        string url = string.IsNullOrWhiteSpace(_update.ReleasePageUrl)
            ? GitHubUpdateService.ReleasesPageUrl
            : _update.ReleasePageUrl;
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void BtnLater_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null)
        {
            _cts.Cancel();
            return;
        }
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        base.OnClosed(e);
    }
}
