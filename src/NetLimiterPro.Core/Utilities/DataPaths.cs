namespace NetLimiterPro.Core.Utilities;

/// <summary>
/// Resolves application data directory cleanly for both portable folder deployment
/// (Data\ alongside NetLimiterPro.exe) and Windows Program Files installation.
/// </summary>
public static class DataPaths
{
    private static string? _resolvedDataDir;

    public static string AppBaseDirectory => AppContext.BaseDirectory;

    public static string DataDirectory
    {
        get
        {
            if (_resolvedDataDir != null) return _resolvedDataDir;
            _resolvedDataDir = ResolveDataDirectory();
            Directory.CreateDirectory(_resolvedDataDir);
            Directory.CreateDirectory(LogsDirectory);
            return _resolvedDataDir;
        }
    }

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public static string RulesFile => Path.Combine(DataDirectory, "rules.json");
    public static string FiltersFile => Path.Combine(DataDirectory, "filters.json");
    public static string ZonesFile => Path.Combine(DataDirectory, "zones.json");
    public static string StatsDbFile => Path.Combine(DataDirectory, "netlimiter.db");
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

    public static void OverrideDataDirectory(string customPath)
    {
        _resolvedDataDir = customPath;
        Directory.CreateDirectory(_resolvedDataDir);
        Directory.CreateDirectory(LogsDirectory);
    }

    private static string ResolveDataDirectory()
    {
        // 1. Explicit override pointer file (created by Windows Installer if user chose a custom data dir)
        string pointerFile = Path.Combine(AppBaseDirectory, "data_path.txt");
        if (File.Exists(pointerFile))
        {
            var custom = File.ReadAllText(pointerFile).Trim();
            if (!string.IsNullOrWhiteSpace(custom) && TryEnsureWritable(custom))
                return custom;
        }

        // 2. Local "Data" subfolder alongside the .exe (Portable / standard folder distribution)
        string localData = Path.Combine(AppBaseDirectory, "Data");
        if (TryEnsureWritable(localData))
            return localData;

        // 3. Fallback when installed in read-only Program Files as standard user
        string programData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "NetLimiterPro", "Data");
        if (TryEnsureWritable(programData))
            return programData;

        // 4. Per-user LocalAppData ultimate fallback
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetLimiterPro", "Data");
    }

    private static bool TryEnsureWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $".write_test_{Environment.ProcessId}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
