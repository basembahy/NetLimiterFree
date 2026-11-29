using System.Globalization;
using System.Windows;
using System.Windows.Media;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.App.Controls;

/// <summary>
/// High-DPI NetLimiter 5 real-time scrolling traffic waveform chart (Blue = DL, Orange = UL)
/// with auto-scaling Y-axis and optional limit threshold line.
/// </summary>
public class TrafficChartControl : FrameworkElement
{
    private double[] _dlSamples = Array.Empty<double>();
    private double[] _ulSamples = Array.Empty<double>();
    private double _dlLimitLine;
    private double _ulLimitLine;
    private SpeedUnit _unit = SpeedUnit.Auto;

    public void UpdateSeries(double[] dlSamples, double[] ulSamples, SpeedUnit unit, double dlLimitBps = 0, double ulLimitBps = 0)
    {
        _dlSamples = dlSamples ?? Array.Empty<double>();
        _ulSamples = ulSamples ?? Array.Empty<double>();
        _unit = unit;
        _dlLimitLine = dlLimitBps;
        _ulLimitLine = ulLimitBps;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        var surface = TryFindResource("SurfaceBrush") as Brush ?? Brushes.White;
        var gridBrush = TryFindResource("ChartGridBrush") as Brush ?? Brushes.LightGray;
        var textBrush = TryFindResource("TextSecondaryBrush") as Brush ?? Brushes.Gray;
        var dlBrush = TryFindResource("DlBlueBrush") as Brush ?? Brushes.DodgerBlue;
        var ulBrush = TryFindResource("UlOrangeBrush") as Brush ?? Brushes.OrangeRed;

        dc.DrawRoundedRectangle(surface, new Pen(gridBrush, 1), new Rect(0, 0, w, h), 5, 5);

        double leftPad = 64;
        double rightPad = 10;
        double topPad = 14;
        double bottomPad = 20;
        double plotW = Math.Max(10, w - leftPad - rightPad);
        double plotH = Math.Max(10, h - topPad - bottomPad);

        double maxVal = 10 * 1024; // minimum 10 KB/s scale so chart stays calm at idle
        foreach (var v in _dlSamples) if (v > maxVal) maxVal = v;
        foreach (var v in _ulSamples) if (v > maxVal) maxVal = v;
        if (_dlLimitLine > 0 && _dlLimitLine < maxVal * 3) maxVal = Math.Max(maxVal, _dlLimitLine * 1.15);
        if (_ulLimitLine > 0 && _ulLimitLine < maxVal * 3) maxVal = Math.Max(maxVal, _ulLimitLine * 1.15);
        maxVal *= 1.15;

        var gridPen = new Pen(gridBrush, 0.8);
        var typeface = new Typeface("Segoe UI");
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Horizontal grid lines & Y labels
        for (int i = 0; i <= 4; i++)
        {
            double frac = i / 4.0;
            double y = topPad + plotH * (1.0 - frac);
            dc.DrawLine(gridPen, new Point(leftPad, y), new Point(leftPad + plotW, y));

            string lbl = FormatHelper.FormatSpeed(maxVal * frac, _unit);
            var ft = new FormattedText(lbl, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10, textBrush, dpi);
            dc.DrawText(ft, new Point(Math.Max(4, leftPad - ft.Width - 6), y - ft.Height / 2));
        }

        // Vertical time ticks (60s window)
        string[] tLabels = { "-60s", "-45s", "-30s", "-15s", "Now" };
        for (int i = 0; i < tLabels.Length; i++)
        {
            double x = leftPad + plotW * (i / 4.0);
            var ft = new FormattedText(tLabels[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 9.5, textBrush, dpi);
            dc.DrawText(ft, new Point(Math.Clamp(x - ft.Width / 2, leftPad, w - ft.Width - 4), h - bottomPad + 4));
        }

        // Draw series
        DrawSeries(dc, _dlSamples, maxVal, leftPad, topPad, plotW, plotH, dlBrush, 0.18);
        DrawSeries(dc, _ulSamples, maxVal, leftPad, topPad, plotW, plotH, ulBrush, 0.14);

        // Draw limit threshold dashed lines if active
        if (_dlLimitLine > 0 && _dlLimitLine <= maxVal)
        {
            double ly = topPad + plotH * (1.0 - _dlLimitLine / maxVal);
            var pen = new Pen(dlBrush, 1.2) { DashStyle = DashStyles.Dash };
            dc.DrawLine(pen, new Point(leftPad, ly), new Point(leftPad + plotW, ly));
        }
        if (_ulLimitLine > 0 && _ulLimitLine <= maxVal)
        {
            double ly = topPad + plotH * (1.0 - _ulLimitLine / maxVal);
            var pen = new Pen(ulBrush, 1.2) { DashStyle = DashStyles.Dash };
            dc.DrawLine(pen, new Point(leftPad, ly), new Point(leftPad + plotW, ly));
        }
    }

    private static void DrawSeries(DrawingContext dc, double[] samples, double maxVal,
        double left, double top, double plotW, double plotH, Brush strokeBrush, double fillAlpha)
    {
        if (samples.Length < 2) return;

        var strokeGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();

        using (var sg = strokeGeo.Open())
        using (var fg = fillGeo.Open())
        {
            for (int i = 0; i < samples.Length; i++)
            {
                double x = left + (plotW * i / (samples.Length - 1));
                double norm = Math.Clamp(samples[i] / maxVal, 0, 1);
                double y = top + plotH * (1.0 - norm);
                var pt = new Point(x, y);

                if (i == 0)
                {
                    sg.BeginFigure(pt, false, false);
                    fg.BeginFigure(new Point(x, top + plotH), true, true);
                    fg.LineTo(pt, false, false);
                }
                else
                {
                    sg.LineTo(pt, true, true);
                    fg.LineTo(pt, false, false);
                }
            }
            fg.LineTo(new Point(left + plotW, top + plotH), false, false);
        }

        strokeGeo.Freeze();
        fillGeo.Freeze();

        if (strokeBrush is SolidColorBrush scb)
        {
            var c = scb.Color;
            var fillBrush = new LinearGradientBrush(
                Color.FromArgb((byte)(fillAlpha * 255), c.R, c.G, c.B),
                Color.FromArgb(8, c.R, c.G, c.B),
                90);
            dc.DrawGeometry(fillBrush, null, fillGeo);
        }

        dc.DrawGeometry(null, new Pen(strokeBrush, 1.8) { LineJoin = PenLineJoin.Round }, strokeGeo);
    }
}
