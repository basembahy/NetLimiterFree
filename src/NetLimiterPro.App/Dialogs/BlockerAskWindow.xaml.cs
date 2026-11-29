using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NetLimiterPro.App.Helpers;
using NetLimiterPro.Core.Models;

namespace NetLimiterPro.App.Dialogs;

public partial class BlockerAskWindow : Window
{
    private readonly BlockerAskRequest _request;
    private readonly Action<BlockerAskRequest, BlockerAskDecision> _onDecision;
    private readonly DispatcherTimer _timer;
    private int _remaining;
    private bool _resolved;

    public BlockerAskWindow(BlockerAskRequest req, Action<BlockerAskRequest, BlockerAskDecision> onDecision)
    {
        InitializeComponent();
        _request = req;
        _onDecision = onDecision;
        _remaining = Math.Max(5, req.TimeoutSeconds);

        ImgIcon.Source = IconCache.GetExecutableIcon(req.AppPath);
        TxtAppName.Text = req.AppName;
        TxtPublisher.Text = req.IsSigned
            ? $"✓ Digitally Signed — {(string.IsNullOrEmpty(req.Publisher) ? "Verified Publisher" : req.Publisher)}"
            : "⚠ Unsigned Executable";
        TxtPath.Text = string.IsNullOrEmpty(req.AppPath) ? $"PID {req.Pid}" : req.AppPath;
        TxtDir.Text = req.Direction == TrafficDirection.Outbound ? "Outbound (Outgoing →)" : "Inbound (Incoming ←)";
        TxtRemote.Text = string.IsNullOrEmpty(req.RemoteHost)
            ? $"{req.RemoteIp}:{req.RemotePort}"
            : $"{req.RemoteHost} ({req.RemoteIp}:{req.RemotePort})";
        TxtProto.Text = $"{req.Zone} / {req.Protocol} (Local port {req.LocalPort})";

        BarCountdown.Maximum = _remaining;
        BarCountdown.Value = _remaining;
        TxtCountdown.Text = $"{_remaining}s";

        Loaded += (_, _) =>
        {
            var workArea = SystemParameters.WorkArea;
            Left = workArea.Right - ActualWidth - 18;
            Top = workArea.Bottom - ActualHeight - 18;
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            _remaining--;
            BarCountdown.Value = Math.Max(0, _remaining);
            TxtCountdown.Text = $"{Math.Max(0, _remaining)}s";
            if (_remaining <= 0)
            {
                _timer.Stop();
                if (!_resolved) Close();
            }
        };
        _timer.Start();
    }

    private void Commit(BlockerAction action)
    {
        if (_resolved) return;
        _resolved = true;
        _timer.Stop();

        string scopeTag = (CmbScope.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ApplicationAll";
        var scope = Enum.Parse<AskScope>(scopeTag);

        _onDecision(_request, new BlockerAskDecision
        {
            Action = action,
            RememberPermanently = ChkRemember.IsChecked == true,
            Scope = scope,
            Direction = TrafficDirection.Both
        });
        Close();
    }

    private void BtnAllow_Click(object sender, RoutedEventArgs e) => Commit(BlockerAction.Allow);
    private void BtnDeny_Click(object sender, RoutedEventArgs e) => Commit(BlockerAction.Deny);

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        base.OnClosed(e);
    }
}
