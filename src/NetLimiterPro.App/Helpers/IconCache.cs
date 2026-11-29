using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NetLimiterPro.App.Helpers;

public static class IconCache
{
    private static readonly ConcurrentDictionary<string, ImageSource> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static ImageSource? _computerIcon;
    private static ImageSource? _systemIcon;
    private static ImageSource? _defaultAppIcon;
    private static ImageSource? _connectionIcon;

    public static ImageSource ComputerIcon => _computerIcon ??= CreateGlyphIcon("#2563EB", "PC");
    public static ImageSource SystemIcon => _systemIcon ??= CreateGlyphIcon("#475569", "SYS");
    public static ImageSource DefaultAppIcon => _defaultAppIcon ??= CreateGlyphIcon("#0EA5E9", "APP");
    public static ImageSource ConnectionIcon => _connectionIcon ??= CreateGlyphIcon("#64748B", "NET");

    public static ImageSource GetExecutableIcon(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return DefaultAppIcon;
        if (exePath.Equals("System", StringComparison.OrdinalIgnoreCase)) return SystemIcon;

        return _cache.GetOrAdd(exePath, path =>
        {
            try
            {
                if (!File.Exists(path)) return DefaultAppIcon;
                using var ico = Icon.ExtractAssociatedIcon(path);
                if (ico == null) return DefaultAppIcon;
                var src = Imaging.CreateBitmapSourceFromHIcon(
                    ico.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(18, 18));
                src.Freeze();
                return src;
            }
            catch
            {
                return DefaultAppIcon;
            }
        });
    }

    private static readonly ConcurrentDictionary<string, ImageSource> _webBadgeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] WebPalette = { "#2563EB", "#0891B2", "#7C3AED", "#DB2777", "#EA580C", "#059669", "#4F46E5", "#D97706" };

    public static ImageSource GetWebsiteBadgeIcon(string? domain)
    {
        string key = string.IsNullOrWhiteSpace(domain) ? "web" : domain.Trim().ToLowerInvariant();
        return _webBadgeCache.GetOrAdd(key, k =>
        {
            string letter = "🌐";
            foreach (char ch in k)
            {
                if (char.IsLetter(ch)) { letter = char.ToUpperInvariant(ch).ToString(); break; }
            }
            if (letter == "🌐") letter = "IP";

            int hash = Math.Abs(k.GetHashCode());
            string hex = k.Contains("youtube") ? "#DC2626" :
                         k.Contains("google") ? "#2563EB" :
                         k.Contains("github") ? "#334155" :
                         k.Contains("microsoft") || k.Contains("azure") || k.Contains("office") ? "#0284C7" :
                         k.Contains("openai") || k.Contains("chatgpt") ? "#10B981" :
                         k.Contains("facebook") || k.Contains("meta") ? "#1D4ED8" :
                         WebPalette[hash % WebPalette.Length];
            return CreateGlyphIcon(hex, letter);
        });
    }

    private static ImageSource CreateGlyphIcon(string hexColor, string text)
    {
        var bmp = new DrawingVisual();
        using (var dc = bmp.RenderOpen())
        {
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hexColor);
            dc.DrawRoundedRectangle(new SolidColorBrush(color), null, new Rect(0, 0, 18, 18), 4, 4);
            var ft = new FormattedText(
                text,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Windows.FlowDirection.LeftToRight,
                new Typeface("Segoe UI Semibold"),
                text.Length > 2 ? 6.5 : 8.0,
                System.Windows.Media.Brushes.White,
                1.0);
            dc.DrawText(ft, new System.Windows.Point((18 - ft.Width) / 2, (18 - ft.Height) / 2));
        }
        var rtb = new RenderTargetBitmap(18, 18, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(bmp);
        rtb.Freeze();
        return rtb;
    }
}
