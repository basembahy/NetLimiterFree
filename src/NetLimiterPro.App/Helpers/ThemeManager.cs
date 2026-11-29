using System.Windows;

namespace NetLimiterPro.App.Helpers;

public static class ThemeManager
{
    public static void ApplyTheme(bool darkMode)
    {
        var dicts = Application.Current.Resources.MergedDictionaries;
        var themeUri = new Uri(darkMode ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative);

        // Replace existing theme dictionary (first dictionary) while preserving Styles.xaml
        var existing = dicts.FirstOrDefault(d => d.Source != null &&
            (d.Source.OriginalString.Contains("LightTheme.xaml") || d.Source.OriginalString.Contains("DarkTheme.xaml")));

        var newDict = new ResourceDictionary { Source = themeUri };
        if (existing != null)
        {
            int idx = dicts.IndexOf(existing);
            dicts[idx] = newDict;
        }
        else
        {
            dicts.Insert(0, newDict);
        }
    }
}
