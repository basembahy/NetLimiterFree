using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Win32;

namespace NetLimiterPro.Core.Utilities;

public static class MonitorServiceRegistration
{
    public const string Name = "NetLimiterProService";
    public const string PipeName = "NetLimiterPro.Monitor.v1";
    public static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);

    public static bool IsInstalled()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Name}");
        return key?.GetValue("ImagePath") is string;
    }

    public static void ValidateExecutable(string exe)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var fullPath = Path.GetFullPath(exe);
        if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The background service must be installed under Program Files.");

        // A LocalSystem service must not load binaries through a redirected install directory.
        for (string? path = fullPath; path != null && !path.Equals(root, StringComparison.OrdinalIgnoreCase); path = Path.GetDirectoryName(path))
        {
            if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Use a Program Files directory without junctions or symbolic links for the background service.");
        }
    }

    public static void Register(string exe)
    {
        ValidateExecutable(exe);
        RequireSuccess(ServiceCommand(IsInstalled() ? "config" : "create", Name,
            "binPath=", $"\"{Path.GetFullPath(exe)}\" --service", "start=", "auto", "obj=", "LocalSystem",
            "depend=", "BFE", "DisplayName=", "NetLimiter Pro Traffic Control Service"));
        RequireSuccess(ServiceCommand("failure", Name, "reset=", "86400", "actions=", "restart/5000/restart/15000/restart/60000"));
        RequireSuccess(ServiceCommand("failureflag", Name, "1"));
    }

    public static NamedPipeClientStream CreateClient() => new(".", PipeName,
        PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize,
        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);

    public static void VerifyServiceOwner(NamedPipeClientStream client)
    {
        if (!SystemSid.Equals(client.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException("The monitor pipe is not owned by the Windows service.");
    }

    public static void StartAndWait()
    {
        RequireSuccess(ServiceCommand("start", Name));
        using var client = CreateClient();
        try { client.Connect(30000); }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException("The Windows service started, but WinDivert capture did not become ready. Check the app's Data/logs folder.", ex);
        }
        VerifyServiceOwner(client);
    }

    private static void RequireSuccess((bool Success, string Output) result)
    {
        if (!result.Success) throw new InvalidOperationException(result.Output);
    }

    public static (bool Success, string Output) ServiceCommand(params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not launch Windows service control.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000)) throw new TimeoutException("Windows service control did not respond.");
        return (process.ExitCode == 0, (stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult()).Trim());
    }
}
