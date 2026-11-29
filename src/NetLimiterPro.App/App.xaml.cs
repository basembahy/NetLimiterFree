using System.Windows;
using NetLimiterPro.App.Helpers;
using NetLimiterPro.Core.Engine;
using NetLimiterPro.Core.Remote;
using NetLimiterPro.Core.Storage;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.App;

public partial class App : Application
{
    public ConfigStore ConfigStore { get; private set; } = null!;
    public StatsDatabase StatsDb { get; private set; } = null!;
    public NetworkMonitorService Monitor { get; private set; } = null!;
    public RemoteAdminServer RemoteServer { get; private set; } = null!;
    private MainWindow? _mainWindow;
    private System.Threading.Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            LogError("UI Exception", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogError("Fatal Exception", ex);
        };

        bool headlessService = e.Args.Any(a => a.Equals("--service", StringComparison.OrdinalIgnoreCase));
        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        string? screenshotPath = e.Args.FirstOrDefault(a => a.StartsWith("--screenshot=", StringComparison.OrdinalIgnoreCase))?[13..].Trim('"');
        int screenshotTab = int.TryParse(e.Args.FirstOrDefault(a => a.StartsWith("--tab=", StringComparison.OrdinalIgnoreCase))?[6..], out int tIdx) ? tIdx : -1;
        bool forceDark = e.Args.Any(a => a.Equals("--dark", StringComparison.OrdinalIgnoreCase));

        // Prevent duplicate instances from double-recording traffic statistics into SQLite
        if (!headlessService && string.IsNullOrEmpty(screenshotPath))
        {
            _singleInstanceMutex = new System.Threading.Mutex(true, @"Local\NetLimiterPro_SingleInstance_v5", out bool createdNew);
            if (!createdNew)
            {
                MessageBox.Show(
                    "NetLimiter Pro is already running (check your System Tray near the clock).",
                    "NetLimiter Pro", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }

        ConfigStore = new ConfigStore();
        ConfigStore.LoadAll();
        if (forceDark) ConfigStore.Settings.DarkMode = true;
        StatsDb = new StatsDatabase();
        Monitor = new NetworkMonitorService(ConfigStore, StatsDb);
        RemoteServer = new RemoteAdminServer(Monitor);

        if (headlessService)
        {
            Monitor.Start();
            if (ConfigStore.Settings.RemoteAdminEnabled)
                RemoteServer.Start();
            return;
        }

        ThemeManager.ApplyTheme(ConfigStore.Settings.DarkMode);

        _mainWindow = new MainWindow(Monitor, RemoteServer);
        MainWindow = _mainWindow;

        if (!string.IsNullOrEmpty(screenshotPath))
        {
            _mainWindow.Loaded += async (_, _) =>
            {
                if (screenshotTab >= 0) _mainWindow.MainTabs.SelectedIndex = screenshotTab;
                await Task.Delay(3200);
                try
                {
                    var visual = (System.Windows.Media.Visual)_mainWindow.Content;
                    int w = Math.Max(1, (int)_mainWindow.ActualWidth);
                    int h = Math.Max(1, (int)_mainWindow.ActualHeight);
                    var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                    rtb.Render(visual);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(screenshotPath)!);
                    using var fs = System.IO.File.Create(screenshotPath);
                    enc.Save(fs);
                }
                catch (Exception ex) { LogError("Screenshot", ex); }
                ShutdownCleanly();
            };
            _mainWindow.Show();
        }
        else if (startMinimized || ConfigStore.Settings.StartMinimized)
        {
            _mainWindow.ShowInTaskbar = false;
            _mainWindow.WindowState = WindowState.Minimized;
            _mainWindow.Hide();
        }
        else
        {
            _mainWindow.Show();
        }

        // Start network engine, remote web server, and ensure Windows auto-start registration off UI thread!
        Task.Run(() =>
        {
            try
            {
                if (string.IsNullOrEmpty(screenshotPath) && ConfigStore.Settings.StartWithWindows)
                    StartupManager.ApplyAutoStart(true, Environment.ProcessPath, startMinimized: true);

                Monitor.Start();
                if (ConfigStore.Settings.RemoteAdminEnabled)
                    RemoteServer.Start();
            }
            catch (Exception ex) { LogError("Engine Start", ex); }
        });
    }

    public void ReleaseSingleInstanceMutex()
    {
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        _singleInstanceMutex = null;
    }

    public void ShutdownCleanly()
    {
        ReleaseSingleInstanceMutex();
        try { RemoteServer?.Dispose(); } catch { }
        try { Monitor?.Dispose(); } catch { }
        try { StatsDb?.Dispose(); } catch { }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { RemoteServer?.Dispose(); } catch { }
        try { Monitor?.Dispose(); } catch { }
        try { StatsDb?.Dispose(); } catch { }
        base.OnExit(e);
    }

    private static void LogError(string context, Exception ex)
    {
        try
        {
            string logFile = System.IO.Path.Combine(DataPaths.LogsDirectory, $"error_{DateTime.Now:yyyyMMdd}.log");
            System.IO.File.AppendAllText(logFile, $"[{DateTime.Now:O}] {context}: {ex}\r\n");
        }
        catch { }
    }
}
