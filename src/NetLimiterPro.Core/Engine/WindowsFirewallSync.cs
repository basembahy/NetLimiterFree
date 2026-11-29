using System.Diagnostics;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Native;

namespace NetLimiterPro.Core.Engine;

/// <summary>
/// Optional OS-level Windows Defender Firewall synchronization for persistent Blocker rules.
/// </summary>
public static class WindowsFirewallSync
{
    private const string RulePrefix = "NetLimiterPro_";

    public static (bool Success, string Message) SyncBlockerRules(IEnumerable<TrafficRule> rules)
    {
        if (!ProcessMetadataResolver.IsCurrentProcessElevated())
            return (false, "Administrator privileges are required to sync Windows Defender Firewall rules.");

        try
        {
            int synced = 0;
            foreach (var r in rules.Where(r => r.RuleType == RuleType.Blocker && !string.IsNullOrWhiteSpace(r.AppPath)))
            {
                string ruleName = $"{RulePrefix}{r.Id}";
                RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");

                if (!r.IsEnabled || r.BlockerAction == BlockerAction.Ask) continue;

                string action = r.BlockerAction == BlockerAction.Deny ? "block" : "allow";
                string program = r.AppPath!;
                if (!File.Exists(program)) continue;

                if (r.Direction is TrafficDirection.Outbound or TrafficDirection.Both)
                {
                    RunNetsh($"advfirewall firewall add rule name=\"{ruleName}\" dir=out action={action} program=\"{program}\" enable=yes");
                    synced++;
                }
                if (r.Direction is TrafficDirection.Inbound or TrafficDirection.Both)
                {
                    RunNetsh($"advfirewall firewall add rule name=\"{ruleName}\" dir=in action={action} program=\"{program}\" enable=yes");
                    synced++;
                }
            }

            return (true, $"Synced {synced} rule(s) to Windows Defender Firewall.");
        }
        catch (Exception ex)
        {
            return (false, $"Firewall sync error: {ex.Message}");
        }
    }

    public static void RemoveRuleFromWindowsFirewall(string ruleId)
    {
        if (!ProcessMetadataResolver.IsCurrentProcessElevated()) return;
        try { RunNetsh($"advfirewall firewall delete rule name=\"{RulePrefix}{ruleId}\""); } catch { }
    }

    private static string RunNetsh(string args)
    {
        // Safety guard against accidental broad deletes
        if (args.Contains("name=all", StringComparison.OrdinalIgnoreCase))
            return "";

        var psi = new ProcessStartInfo("netsh", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return "";
        string output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(5000);
        return output;
    }
}
