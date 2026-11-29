using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;

namespace NetLimiterPro.Installer;

public class InstallOptions
{
    public string InstallDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NetLimiter Pro");
    public string DataDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetLimiterPro", "Data");
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public bool InstallWindowsService { get; set; } = false;
    public bool AddFirewallRule { get; set; } = true;
    public bool RegisterUninstall { get; set; } = true;
}

public class SetupEngine
{
    private const string UninstallRegKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NetLimiterPro";
    private const string PayloadResourceName = "NetLimiterPro.Installer.Payload.payload.zip";

    public void Install(InstallOptions opts, Action<int> progress, Action<string> log)
    {
        log($"Preparing installation to: {opts.InstallDir}");
        progress(5);

        // Stop any running instances first
        StopRunningInstances(log);
        progress(15);

        Directory.CreateDirectory(opts.InstallDir);
        Directory.CreateDirectory(opts.DataDir);
        Directory.CreateDirectory(Path.Combine(opts.DataDir, "logs"));

        // Extract payload.zip from embedded resource
        log("Extracting NetLimiter Pro binaries & signed WinDivert 2.2 driver...");
        using Stream? resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName);
        if (resStream != null)
        {
            using var archive = new ZipArchive(resStream, ZipArchiveMode.Read);
            int total = Math.Max(1, archive.Entries.Count);
            int done = 0;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;

                string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                string destPath;
                if (relative.StartsWith("Data" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    string sub = relative["Data\\".Length..];
                    destPath = Path.Combine(opts.DataDir, sub);
                    // Preserve existing user data on upgrade!
                    if (File.Exists(destPath))
                    {
                        log($"Preserving existing data file: {sub}");
                        done++;
                        continue;
                    }
                }
                else
                {
                    destPath = Path.Combine(opts.InstallDir, relative);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
                log($"Installed: {relative}");
                done++;
                progress(15 + (int)(done * 55.0 / total));
            }
        }
        else
        {
            // Fallback: copy from adjacent NetLimiterPro-Portable folder if running unpacked dev installer
            string devSrc = Path.Combine(AppContext.BaseDirectory, "NetLimiterPro-Portable");
            if (!Directory.Exists(devSrc))
                throw new FileNotFoundException("Embedded installation payload not found in installer executable.");
            CopyDirectory(devSrc, opts.InstallDir, log);
        }

        // Write data_path.txt pointer so NetLimiterPro.exe always uses chosen Data folder
        File.WriteAllText(Path.Combine(opts.InstallDir, "data_path.txt"), opts.DataDir);
        log($"Configured Data Directory: {opts.DataDir}");
        progress(75);

        // Copy installer itself as Uninstall.exe
        string uninstallExe = Path.Combine(opts.InstallDir, "Uninstall.exe");
        string selfExe = Environment.ProcessPath ?? "";
        if (!string.IsNullOrEmpty(selfExe) && File.Exists(selfExe) &&
            !string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstallExe), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(selfExe, uninstallExe, overwrite: true);
            log("Installed Uninstall.exe");
        }
        progress(80);

        string mainExe = Path.Combine(opts.InstallDir, "NetLimiterPro.exe");

        // Create Windows Shortcuts (with RunAsAdmin flag so WinDivert Kernel Engine starts immediately!)
        if (opts.CreateDesktopShortcut)
        {
            string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "NetLimiter Pro.lnk");
            CreateShortcut(desktopLnk, mainExe, "", opts.InstallDir, "NetLimiter Pro — Network Monitor, Bandwidth Limiter & Firewall", runAsAdmin: true);
            log($"Created Desktop shortcut: {desktopLnk}");
        }

        if (opts.CreateStartMenuShortcut)
        {
            string startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "NetLimiter Pro");
            Directory.CreateDirectory(startDir);
            CreateShortcut(Path.Combine(startDir, "NetLimiter Pro.lnk"), mainExe, "", opts.InstallDir, "Launch NetLimiter Pro", runAsAdmin: true);
            CreateShortcut(Path.Combine(startDir, "Uninstall NetLimiter Pro.lnk"), uninstallExe, "--uninstall", opts.InstallDir, "Uninstall NetLimiter Pro", runAsAdmin: true);
            log($"Created Start Menu shortcuts in: {startDir}");
        }
        progress(88);

        // Automatic startup with Windows (Elevated Scheduled Task so WinDivert starts silently in tray on boot!)
        if (opts.StartWithWindows)
        {
            try
            {
                RunCommand("schtasks.exe", $"/Create /TN \"NetLimiterProAutoStart\" /TR \"\\\"{mainExe}\\\" --minimized\" /SC ONLOGON /RL HIGHEST /F");
                log("Registered elevated automatic Windows startup task (starts quietly in System Tray on boot).");
            }
            catch (Exception ex)
            {
                try
                {
                    using var runKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
                    runKey?.SetValue("NetLimiterPro", $"\"{mainExe}\" --minimized");
                    log("Registered automatic startup with Windows (Registry).");
                }
                catch { log($"Startup note: {ex.Message}"); }
            }
        }

        // Optional Windows Service
        if (opts.InstallWindowsService)
        {
            RunCommand("sc", $"create \"NetLimiterProService\" binPath= \"\\\"{mainExe}\\\" --service\" start= auto DisplayName= \"NetLimiter Pro Traffic Control Service\"");
            RunCommand("sc", "start \"NetLimiterProService\"");
            log("Installed & started NetLimiterProService Windows Service.");
        }

        // Optional Windows Firewall Rule for Remote Web Admin
        if (opts.AddFirewallRule)
        {
            RunCommand("netsh", "advfirewall firewall delete rule name=\"NetLimiter Pro Remote Web Admin\"");
            RunCommand("netsh", "advfirewall firewall add rule name=\"NetLimiter Pro Remote Web Admin\" dir=in action=allow protocol=TCP localport=9780");
            log("Configured Windows Firewall exception for Remote Web Admin (port 9780).");
        }
        progress(94);

        // Register in Windows Apps & Features (Add/Remove Programs)
        if (opts.RegisterUninstall)
        {
            try
            {
                long sizeKb = Directory.GetFiles(opts.InstallDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024;
                using var key = Registry.LocalMachine.CreateSubKey(UninstallRegKey);
                key.SetValue("DisplayName", "NetLimiter Pro 5.7.1");
                key.SetValue("DisplayVersion", "5.7.1");
                key.SetValue("Publisher", "NetLimiter Pro");
                key.SetValue("InstallLocation", opts.InstallDir);
                key.SetValue("DisplayIcon", mainExe);
                key.SetValue("UninstallString", $"\"{uninstallExe}\" --uninstall");
                key.SetValue("QuietUninstallString", $"\"{uninstallExe}\" --uninstall /S");
                key.SetValue("EstimatedSize", (int)Math.Max(1024, sizeKb), RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                log("Registered NetLimiter Pro in Windows Installed Apps (Add/Remove Programs).");
            }
            catch (Exception ex) { log($"Registry registration note: {ex.Message}"); }
        }

        progress(100);
        log("Installation completed successfully!");
    }

    public void Uninstall(string installDir, bool keepData, Action<int> progress, Action<string> log)
    {
        log("Starting NetLimiter Pro uninstallation...");
        progress(10);

        // Read actual install location from registry if available
        string dataDir = "";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(UninstallRegKey);
            var regLoc = key?.GetValue("InstallLocation")?.ToString();
            if (!string.IsNullOrWhiteSpace(regLoc)) installDir = regLoc;
        }
        catch { }

        string pointerFile = Path.Combine(installDir, "data_path.txt");
        if (File.Exists(pointerFile))
            dataDir = File.ReadAllText(pointerFile).Trim();

        StopRunningInstances(log);
        RunCommand("sc", "stop \"NetLimiterProService\"");
        RunCommand("sc", "delete \"NetLimiterProService\"");
        RunCommand("sc", "stop \"WinDivert\"");
        progress(35);

        // Remove shortcuts
        try
        {
            string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "NetLimiter Pro.lnk");
            if (File.Exists(desktopLnk)) { File.Delete(desktopLnk); log("Removed Desktop shortcut."); }

            string startDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "NetLimiter Pro");
            if (Directory.Exists(startDir)) { Directory.Delete(startDir, true); log("Removed Start Menu folder."); }
        }
        catch (Exception ex) { log($"Shortcut removal note: {ex.Message}"); }
        progress(55);

        // Remove registry keys, scheduled auto-start task & firewall rule
        RunCommand("schtasks.exe", "/Delete /TN \"NetLimiterProAutoStart\" /F");
        try { Registry.LocalMachine.DeleteSubKeyTree(UninstallRegKey, false); } catch { }
        try { using var rk = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true); rk?.DeleteValue("NetLimiterPro", false); } catch { }
        try { using var rk = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true); rk?.DeleteValue("NetLimiterPro", false); } catch { }
        RunCommand("netsh", "advfirewall firewall delete rule name=\"NetLimiter Pro Remote Web Admin\"");
        log("Removed Windows Registry & Firewall entries.");
        progress(75);

        // Remove data folder if user chose full wipe
        if (!keepData && !string.IsNullOrWhiteSpace(dataDir) && Directory.Exists(dataDir))
        {
            try { Directory.Delete(dataDir, true); log($"Removed user data folder: {dataDir}"); } catch { }
        }
        else if (keepData)
        {
            log($"Preserved user data folder: {dataDir}");
        }

        // Remove installed files (schedule deferred cleanup for running Uninstall.exe)
        if (Directory.Exists(installDir))
        {
            foreach (var f in Directory.GetFiles(installDir))
            {
                try { File.Delete(f); } catch { }
            }
            ScheduleSelfDeleteDir(installDir);
            log($"Removed application directory: {installDir}");
        }

        progress(100);
        log("NetLimiter Pro has been uninstalled cleanly.");
    }

    private static void StopRunningInstances(Action<string> log)
    {
        foreach (var proc in Process.GetProcessesByName("NetLimiterPro"))
        {
            try
            {
                log($"Stopping running NetLimiterPro (PID {proc.Id})...");
                proc.Kill();
                proc.WaitForExit(3000);
            }
            catch { }
        }
    }

    private static void CreateShortcut(string lnkPath, string targetPath, string args, string workingDir, string description, bool runAsAdmin)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(lnkPath);
        shortcut.TargetPath = targetPath;
        shortcut.Arguments = args;
        shortcut.WorkingDirectory = workingDir;
        shortcut.Description = description;
        shortcut.IconLocation = targetPath + ",0";
        shortcut.Save();

        // Set Windows Shell Link SLDF_RUNAS_USER flag (bit 5 = 0x20 at offset 0x15) so shortcut elevates cleanly!
        if (runAsAdmin && File.Exists(lnkPath))
        {
            byte[] bytes = File.ReadAllBytes(lnkPath);
            if (bytes.Length > 0x15)
            {
                bytes[0x15] |= 0x20;
                File.WriteAllBytes(lnkPath, bytes);
            }
        }
    }

    private static void RunCommand(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch { }
    }

    private static void ScheduleSelfDeleteDir(string dir)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/C timeout /t 2 /nobreak >nul & rmdir /s /q \"{dir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi);
        }
        catch { }
    }

    private static void CopyDirectory(string src, string dst, Action<string> log)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
        {
            string name = Path.GetFileName(file);
            File.Copy(file, Path.Combine(dst, name), true);
            log($"Copied: {name}");
        }
        foreach (var dir in Directory.GetDirectories(src))
        {
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)), log);
        }
    }
}
