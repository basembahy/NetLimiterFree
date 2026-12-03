using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;

namespace NetLimiterPro.Core.Utilities;

/// <summary>
/// Manages automatic Windows startup at sign-in for installed and portable deployments.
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
        if (CreateElevatedLogonTask(exePath, startMinimized))
        {
            // Avoid duplicate launch from HKCU/HKLM Run keys
            RemoveRegistryRun(Registry.CurrentUser);
            RemoveRegistryRun(Registry.LocalMachine);
            return;
        }

        // Standard user (or fallback): register in HKCU Run so Portable auto-starts on next Windows login
        SetRegistryRun(Registry.CurrentUser, cmd);
    }

    public static bool CreateElevatedLogonTask(string exePath, bool startMinimized)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } user ||
                !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                return false;

            var schedulerType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
            dynamic scheduler = Activator.CreateInstance(schedulerType)!;
            scheduler.Connect();
            dynamic root = scheduler.GetFolder(@"\");
            const int createOrUpdate = 6;
            const int interactiveToken = 3;
            root.RegisterTask(TaskName, BuildLogonTaskXml(exePath, startMinimized, user.Value),
                createOrUpdate, user.Value, null, interactiveToken, null);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildLogonTaskXml(string exePath, bool startMinimized, string userSid)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        return new XElement(ns + "Task", new XAttribute("version", "1.2"),
            new XElement(ns + "Triggers",
                new XElement(ns + "LogonTrigger", new XElement(ns + "UserId", userSid))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal", new XAttribute("id", "User"),
                    new XElement(ns + "UserId", userSid),
                    new XElement(ns + "LogonType", "InteractiveToken"),
                    new XElement(ns + "RunLevel", "HighestAvailable"))),
            new XElement(ns + "Settings",
                new XElement(ns + "DisallowStartIfOnBatteries", false),
                new XElement(ns + "StopIfGoingOnBatteries", false),
                new XElement(ns + "ExecutionTimeLimit", "PT0S")),
            new XElement(ns + "Actions", new XAttribute("Context", "User"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", exePath),
                    startMinimized ? new XElement(ns + "Arguments", "--minimized") : null,
                    new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(exePath))))).ToString();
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
