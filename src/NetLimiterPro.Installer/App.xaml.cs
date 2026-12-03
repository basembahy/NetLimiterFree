using System.IO;
using System.Windows;

namespace NetLimiterPro.Installer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string exeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
        bool isUninstall = exeName.Equals("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                           e.Args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                                           a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase));

        bool isSilent = e.Args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
                                        a.Equals("--silent", StringComparison.OrdinalIgnoreCase));

        if (isSilent)
        {
            string? dirArg = e.Args.FirstOrDefault(a => a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))?[6..].Trim('"');
            var engine = new SetupEngine();
            try
            {
                if (isUninstall)
                {
                    engine.Uninstall(dirArg ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NetLimiter Pro"), keepData: true, _ => { }, _ => { });
                }
                else
                {
                    string installDir = dirArg ?? new InstallOptions().InstallDir;
                    string pointer = Path.Combine(installDir, "data_path.txt");
                    var opts = new InstallOptions
                    {
                        InstallDir = installDir,
                        DataDir = File.Exists(pointer) ? File.ReadAllText(pointer).Trim() : new InstallOptions().DataDir,
                        CreateDesktopShortcut = false,
                        CreateStartMenuShortcut = false,
                        RegisterUninstall = true
                    };
                    engine.Install(opts, _ => { }, _ => { });
                }
                Shutdown(0);
            }
            catch
            {
                Shutdown(1);
            }
            return;
        }

        var win = new SetupWindow(isUninstall);
        MainWindow = win;
        win.Show();
    }
}
