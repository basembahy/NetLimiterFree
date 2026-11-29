using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.App.Controls;

/// <summary>
/// High-DPI NetLimiter 5 historical Traffic Statistics paired bar chart (Download vs Upload)
/// with interactive hover inspection.
/// </summary>
public class StatsBarChartControl : FrameworkElement
{
    private List<StatsBucket> _buckets = new();
    private int _hoverIndex = -1;

    public StatsBarChartControl()
    {
        MouseMove += OnMouseMove;
        MouseLeave += (_, _) => { _hoverIndex = -1; ToolTip = null; InvalidateVisual(); };
    }

    public void SetBuckets(List<StatsBucket> buckets)
    {
        _buckets = buckets ?? new();
        _hoverIndex = -1;
        InvalidateVisual();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_buckets.Count == 0) return;
        double leftPad = 68;
        double rightPad = 14;
        double plotW = Math.Max(10, ActualWidth - leftPad - rightPad);
        double x = e.GetPosition(this).X - leftPad;
        int idx = (int)Math.Floor(x / (plotW / _buckets.Count));
        if (idx < 0 || idx >= _buckets.Count) idx = -1;

        if (idx != _hoverIndex)
        {
            _hoverIndex = idx;
            if (idx >= 0)
            {
                var b = _buckets[idx];
                ToolTip = $"{b.Label}\nDownload: {FormatHelper.FormatBytes(b.DownloadBytes)}\nUpload: {FormatHelper.FormatBytes(b.UploadBytes)}\nTotal: {FormatHelper.FormatBytes(b.TotalBytes)}";
            }
            else ToolTip = null;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 60 || h < 50) return;

        var surface = TryFindResource("SurfaceBrush") as Brush ?? Brushes.White;
        var gridBrush = TryFindResource("ChartGridBrush") as Brush ?? Brushes.LightGray;
        var textBrush = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray;
        var dlBrush = TryFindResource("DlBlueBrush") as Brush ?? Brushes.DodgerBlue;
        var ulBrush = TryFindResource("UlOrangeBrush") as Brush ?? Brushes.OrangeRed;
        var hoverBrush = TryFindResource("RowHoverBrush") as Brush ?? Brushes.AliceBlue;

        dc.DrawRoundedRectangle(surface, new Pen(gridBrush, 1), new Rect(0, 0, w, h), 6, 6);

        double leftPad = 68;
        double rightPad = 14;
        double topPad = 16;
        double bottomPad = 24;
        double plotW = Math.Max(10, w - leftPad - rightPad);
        double plotH = Math.Max(10, h - topPad - bottomPad);
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var tf = new Typeface("Segoe UI");

        long maxBytes = 1024 * 1024; // 1 MB floor
        foreach (var b in _buckets)
        {
            long peak = Math.Max(b.DownloadBytes, b.UploadBytes);
            if (peak > maxBytes) maxBytes = peak;
        }
        maxBytes = (long)(maxBytes * 1.15);

        var gridPen = new Pen(gridBrush, 0.8);
        for (int i = 0; i <= 4; i++)
        {
            double frac = i / 4.0;
            double y = topPad + plotH * (1.0 - frac);
            dc.DrawLine(gridPen, new Point(leftPad, y), new Point(leftPad + plotW, y));
            var ft = new FormattedText(FormatHelper.FormatBytes((long)(maxBytes * frac)),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 10, textBrush, dpi);
            dc.DrawText(ft, new Point(Math.Max(4, leftPad - ft.Width - 6), y - ft.Height / 2));
        }

        if (_buckets.Count == 0)
        {
            var emptyFt = new FormattedText("No recorded traffic for selected range yet",
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 12, textBrush, dpi);
            dc.DrawText(emptyFt, new Point(leftPad + (plotW - emptyFt.Width) / 2, topPad + (plotH - emptyFt.Height) / 2));
            return;
        }

        double slotW = plotW / _buckets.Count;
        double barW = Math.Clamp(slotW * 0.36, 2.0, 22.0);
        int labelEvery = Math.Max(1, (int)Math.Ceiling(52.0 / Math.Max(1, slotW)));

        for (int i = 0; i < _buckets.Count; i++)
        {
            var b = _buckets[i];
            double slotX = leftPad + i * slotW;
            if (i == _hoverIndex)
                dc.DrawRectangle(hoverBrush, null, new Rect(slotX, topPad, slotW, plotH));

            double dlH = plotH * ((double)b.DownloadBytes / maxBytes);
            double ulH = plotH * ((double)b.UploadBytes / maxBytes);
            double center = slotX + slotW / 2.0;

            if (dlH > 0.5)
                dc.DrawRoundedRectangle(dlBrush, null, new Rect(center - barW - 1, topPad + plotH - dlH, barW, dlH), 2, 2);
            if (ulH > 0.5)
                dc.DrawRoundedRectangle(ulBrush, null, new Rect(center + 1, topPad + plotH - ulH, barW, ulH), 2, 2);

            if (i % labelEvery == 0 || i == _buckets.Count - 1)
            {
                var ft = new FormattedText(b.Label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, 9.5, textBrush, dpi);
                dc.DrawText(ft, new Point(Math.Clamp(center - ft.Width / 2, leftPad, w - ft.Width - 4), h - bottomPad + 5));
            }
        }
    }
}
