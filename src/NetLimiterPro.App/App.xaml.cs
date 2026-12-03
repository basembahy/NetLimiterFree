using System.Windows;
using System.ServiceProcess;
using NetLimiterPro.App.Helpers;
using NetLimiterPro.Core.Storage;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.App;

public partial class App : Application
{
    private StatsDatabase? _statsDb;
    private DesktopMonitor? _monitor;
    private MainWindow? _mainWindow;
    private System.Threading.Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--service", StringComparison.OrdinalIgnoreCase)))
        {
            using var service = new MonitorWindowsService();
            ServiceBase.Run(service);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            LogError("UI Exception", args.Exception);
            if (args.Exception is MonitorCommandException)
                MessageBox.Show(args.Exception.Message, "Windows monitor service", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogError("Fatal Exception", ex);
        };

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        string? screenshotPath = e.Args.FirstOrDefault(a => a.StartsWith("--screenshot=", StringComparison.OrdinalIgnoreCase))?[13..].Trim('"');
        int screenshotTab = int.TryParse(e.Args.FirstOrDefault(a => a.StartsWith("--tab=", StringComparison.OrdinalIgnoreCase))?[6..], out int tIdx) ? tIdx : -1;
        bool forceDark = e.Args.Any(a => a.Equals("--dark", StringComparison.OrdinalIgnoreCase));

        // Prevent duplicate instances from double-recording traffic statistics into SQLite
        if (string.IsNullOrEmpty(screenshotPath))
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

        _statsDb = new StatsDatabase();
        var monitor = new DesktopMonitor(_statsDb, Dispatcher, MonitorServiceRegistration.IsInstalled());
        _monitor = monitor;
        var settings = monitor.Config.Settings;
        if (forceDark) settings.DarkMode = true;

        ThemeManager.ApplyTheme(settings.DarkMode);

        _mainWindow = new MainWindow(monitor);
        MainWindow = _mainWindow;

        if (!string.IsNullOrEmpty(screenshotPath))
        {
            _mainWindow.Loaded += async (_, _) =>
            {
                if (screenshotTab >= 0) _mainWindow.MainTabs.SelectedIndex = screenshotTab;
                await Task.Delay(3200);
                try
                {
                    WindowScreenshot.Save((FrameworkElement)_mainWindow.Content, screenshotPath);
                }
                catch (Exception ex) { LogError("Screenshot", ex); }
                ShutdownCleanly();
            };
            _mainWindow.Show();
        }
        else if (startMinimized || settings.StartMinimized)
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
                monitor.Start(captureEnabled: string.IsNullOrEmpty(screenshotPath));
                if (string.IsNullOrEmpty(screenshotPath) && settings.StartWithWindows)
                    StartupManager.ApplyAutoStart(true, Environment.ProcessPath, startMinimized: true);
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
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _monitor?.Dispose(); } catch { }
        try { _statsDb?.Dispose(); } catch { }
        base.OnExit(e);
    }

    internal static void LogError(string context, Exception ex)
    {
        try
        {
            string logFile = System.IO.Path.Combine(DataPaths.LogsDirectory, $"error_{DateTime.Now:yyyyMMdd}.log");
            System.IO.File.AppendAllText(logFile, $"[{DateTime.Now:O}] {context}: {ex}\r\n");
        }
        catch { }
    }
}
