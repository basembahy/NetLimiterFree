using System.Diagnostics;
using Microsoft.Win32;
using NetLimiterPro.Core.Native;

namespace NetLimiterPro.Core.Utilities;

/// <summary>
/// Manages automatic Windows startup on boot/logon for both Installed and Portable deployments.
/// When running elevated, registers a Task Scheduler ONLOGON task with Highest privileges so
/// NetLimiter Pro starts silently in the System Tray with full WinDivert kernel control and zero UAC prompt.
/// When running as a standard user, registers in HKCU\...\Run and upgrades automatically once elevated.
/// </summary>
public static class StartupManager
{
    public const string TaskName = "NetLimiterProAutoStart";
    public const string RegValueName = "NetLimiterPro";
    private const string RunSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    public static void ApplyAutoStart(bool enable, string? exePath = null, bool startMinimized = true)
    {
        exePath ??= Environment.ProcessPath ?? "";

        if (!enable)
        {
            RemoveScheduledTask();
            RemoveRegistryRun(Registry.CurrentUser);
            RemoveRegistryRun(Registry.LocalMachine);
            return;
        }

        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return;

        string args = startMinimized ? " --minimized" : "";
        string cmd = $"\"{exePath}\"{args}";

        // If elevated, register a silent elevated ONLOGON Scheduled Task (best experience on Windows 10/11)
        if (ProcessMetadataResolver.IsCurrentProcessElevated())
        {
            if (CreateElevatedLogonTask(exePath, startMinimized))
            {
                // Avoid duplicate launch from HKCU/HKLM Run keys
                RemoveRegistryRun(Registry.CurrentUser);
                RemoveRegistryRun(Registry.LocalMachine);
                return;
            }
        }

        // Standard user (or fallback): register in HKCU Run so Portable auto-starts on next Windows login
        SetRegistryRun(Registry.CurrentUser, cmd);
    }

    public static bool CreateElevatedLogonTask(string exePath, bool startMinimized)
    {
        try
        {
            string tr = startMinimized ? $"\\\"{exePath}\\\" --minimized" : $"\\\"{exePath}\\\"";
            string args = $"/Create /TN \"{TaskName}\" /TR \"{tr}\" /SC ONLOGON /RL HIGHEST /F";
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(6000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void RemoveScheduledTask()
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
        }
        catch { }
    }

    private static void SetRegistryRun(RegistryKey hive, string command)
    {
        try
        {
            using var key = hive.OpenSubKey(RunSubKey, true);
            key?.SetValue(RegValueName, command);
        }
        catch { }
    }

    private static void RemoveRegistryRun(RegistryKey hive)
    {
        try
        {
            using var key = hive.OpenSubKey(RunSubKey, true);
            key?.DeleteValue(RegValueName, false);
        }
        catch { }
    }
}
