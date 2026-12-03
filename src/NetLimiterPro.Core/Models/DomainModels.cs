using System.Text.Json.Serialization;

namespace NetLimiterPro.Core.Models;

public class RuleSchedule
{
    public bool Enabled { get; set; }
    public bool Monday { get; set; } = true;
    public bool Tuesday { get; set; } = true;
    public bool Wednesday { get; set; } = true;
    public bool Thursday { get; set; } = true;
    public bool Friday { get; set; } = true;
    public bool Saturday { get; set; } = true;
    public bool Sunday { get; set; } = true;
    public TimeSpan StartTime { get; set; } = TimeSpan.Zero;
    public TimeSpan EndTime { get; set; } = new(23, 59, 59);
    public DateTime? ValidFromDate { get; set; }
    public DateTime? ValidUntilDate { get; set; }

    public bool IsActiveAt(DateTime localNow)
    {
        if (!Enabled) return true;

        if (ValidFromDate.HasValue && localNow.Date < ValidFromDate.Value.Date)
            return false;
        if (ValidUntilDate.HasValue && localNow.Date > ValidUntilDate.Value.Date)
            return false;

        bool dayMatch = localNow.DayOfWeek switch
        {
            DayOfWeek.Monday => Monday,
            DayOfWeek.Tuesday => Tuesday,
            DayOfWeek.Wednesday => Wednesday,
            DayOfWeek.Thursday => Thursday,
            DayOfWeek.Friday => Friday,
            DayOfWeek.Saturday => Saturday,
            DayOfWeek.Sunday => Sunday,
            _ => false
        };
        if (!dayMatch) return false;

        var tod = localNow.TimeOfDay;
        if (StartTime <= EndTime)
            return tod >= StartTime && tod <= EndTime;
        // Overnight window e.g. 22:00 -> 06:00
        return tod >= StartTime || tod <= EndTime;
    }

    public string Summary
    {
        get
        {
            if (!Enabled) return "Always";
            var days = new List<string>();
            if (Monday) days.Add("Mon");
            if (Tuesday) days.Add("Tue");
            if (Wednesday) days.Add("Wed");
            if (Thursday) days.Add("Thu");
            if (Friday) days.Add("Fri");
            if (Saturday) days.Add("Sat");
            if (Sunday) days.Add("Sun");
            string dayStr = days.Count == 7 ? "Daily" :
                            days.Count == 5 && !Saturday && !Sunday ? "Weekdays" :
                            days.Count == 2 && Saturday && Sunday ? "Weekends" :
                            string.Join(",", days);
            return $"{dayStr} {StartTime:hh\\:mm}-{EndTime:hh\\:mm}";
        }
    }
}

public class TrafficRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public RuleType RuleType { get; set; } = RuleType.Limit;
    public TrafficDirection Direction { get; set; } = TrafficDirection.Inbound;
    public NetworkZone Zone { get; set; } = NetworkZone.Any;
    public string? CustomZoneName { get; set; }

    // Targeting (null/empty means match all or match by FilterId)
    public string? AppPath { get; set; }
    public string? AppName { get; set; }
    public string? ServiceName { get; set; }
    public string? RemoteIp { get; set; }
    public int? RemotePort { get; set; }
    public ProtocolType Protocol { get; set; } = ProtocolType.Any;
    public string? FilterId { get; set; }
    public bool IsGlobalComputerRule { get; set; }

    // Limit settings (bytes per second)
    public long LimitBytesPerSec { get; set; } = 512 * 1024;

    // Blocker settings
    public BlockerAction BlockerAction { get; set; } = BlockerAction.Deny;

    // Priority settings
    public PriorityLevel PriorityLevel { get; set; } = PriorityLevel.Normal;

    // Quota settings
    public long QuotaLimitBytes { get; set; } = 1024L * 1024 * 1024; // 1 GB default
    public QuotaPeriod QuotaPeriod { get; set; } = QuotaPeriod.Daily;
    public int QuotaCustomHours { get; set; } = 24;
    public QuotaExceedAction QuotaExceedAction { get; set; } = QuotaExceedAction.Block;
    public long QuotaFallbackLimitBytesPerSec { get; set; } = 64 * 1024;

    // Ordering & scheduling
    public int Order { get; set; }
    public bool IsTemporary { get; set; }
    public RuleSchedule Schedule { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string Notes { get; set; } = "";

    [JsonIgnore]
    public long HitCount { get; set; }

    [JsonIgnore]
    public bool IsCurrentlyScheduledActive => IsEnabled && Schedule.IsActiveAt(DateTime.Now);
}

public class FilterCondition
{
    public FilterField Field { get; set; } = FilterField.RemoteIp;
    public FilterOperator Operator { get; set; } = FilterOperator.Equals;
    public string Value { get; set; } = "";
}

public class TrafficFilter
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsBuiltIn { get; set; }
    public bool IsEnabled { get; set; } = true;
    public FilterMatchMode MatchMode { get; set; } = FilterMatchMode.MatchAll;
    public bool IgnoreLimits { get; set; }
    public bool IgnoreTraffic { get; set; }
    public string ColorHex { get; set; } = "#2563EB";
    public List<FilterCondition> Conditions { get; set; } = new();
}

public class CustomZone
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Cidrs { get; set; } = new();
    public bool IsTrusted { get; set; }
}

public class AppSettings
{
    // Master feature switches (NetLimiter 5 toolbar switches)
    public bool LimiterEnabled { get; set; } = true;
    public bool BlockerEnabled { get; set; } = true;
    public bool PriorityEnabled { get; set; } = true;
    public bool QuotasEnabled { get; set; } = true;
    public bool SchedulerEnabled { get; set; } = true;
    public BlockerMode BlockerMode { get; set; } = BlockerMode.Normal;
    public int BlockerAskTimeoutSeconds { get; set; } = 30;
    public BlockerAction BlockerAskTimeoutDefault { get; set; } = BlockerAction.Deny;
    public bool SyncWindowsFirewall { get; set; } = false;

    // UI Preferences
    public bool DarkMode { get; set; } = false; // Light mode default like NetLimiter 5!
    public SpeedUnit SpeedUnit { get; set; } = SpeedUnit.Auto;
    public bool ShowInfoPanel { get; set; } = true;
    public bool ShowOfflineApps { get; set; } = false;
    public bool ResolveHostnames { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool AutoCheckUpdates { get; set; } = true;
    public int RefreshIntervalMs { get; set; } = 1000;

    // Stats & Retention
    public bool StatsEnabled { get; set; } = true;
    public bool ConnectionHistoryEnabled { get; set; } = true;
    public int StatsRetentionDays { get; set; } = 365;
    public int HistoryRetentionDays { get; set; } = 30;

    // Remote Administration & REST API (Pro feature)
    public bool RemoteAdminEnabled { get; set; } = true;
    public bool RemoteAdminAllowLan { get; set; } = false;
    public int RemoteAdminPort { get; set; } = 9780;
    public string RemoteAdminUsername { get; set; } = "admin";
    public string RemoteAdminPasswordHash { get; set; } = "";
    public string RemoteApiKey { get; set; } = Guid.NewGuid().ToString("N");
    public bool RemoteRequireAuth { get; set; } = false;

    // User Rights & Access Control (Pro feature)
    public bool AccessControlEnabled { get; set; } = false;
    public string AdminPinHash { get; set; } = "";
    public List<string> PermittedWindowsUsers { get; set; } = new();
    public bool AllowReadOnlyForOtherUsers { get; set; } = true;
}

public class ProcessMetadata
{
    public int Pid { get; set; }
    public string ProcessName { get; set; } = "Unknown";
    public string DisplayName { get; set; } = "Unknown";
    public string ExePath { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string FileVersion { get; set; } = "";
    public bool IsSigned { get; set; }
    public string UserName { get; set; } = "";
    public DateTime DiscoveredAt { get; set; } = DateTime.UtcNow;

    public string AppKey => !string.IsNullOrWhiteSpace(ExePath)
        ? (string.IsNullOrWhiteSpace(ServiceName) ? ExePath.ToLowerInvariant() : $"{ExePath.ToLowerInvariant()}|{ServiceName.ToLowerInvariant()}")
        : $"pid:{Pid}:{ProcessName.ToLowerInvariant()}";
}

public class ConnectionSnapshot
{
    public string Key { get; set; } = "";
    public int Pid { get; set; }
    public string AppKey { get; set; } = "";
    public string AppName { get; set; } = "";
    public string AppPath { get; set; } = "";
    public ProtocolType Protocol { get; set; }
    public string LocalIp { get; set; } = "";
    public int LocalPort { get; set; }
    public string RemoteIp { get; set; } = "";
    public string RemoteHost { get; set; } = "";
    public int RemotePort { get; set; }
    public string State { get; set; } = "";
    public NetworkZone Zone { get; set; } = NetworkZone.Internet;
    public string ZoneLabel { get; set; } = "Internet";
    public double DownloadBytesPerSec { get; set; }
    public double UploadBytesPerSec { get; set; }
    public long TotalDownloadBytes { get; set; }
    public long TotalUploadBytes { get; set; }
    public string FirewallState { get; set; } = "Allowed";
    public DateTime FirstSeen { get; set; } = DateTime.UtcNow;
    public DateTime LastSeen { get; set; } = DateTime.UtcNow;

    // Inline active rule hints
    public bool HasDownloadLimit { get; set; }
    public long DownloadLimitBps { get; set; }
    public bool HasUploadLimit { get; set; }
    public long UploadLimitBps { get; set; }
    public bool IsBlocked { get; set; }
}

public class AppActivitySnapshot
{
    public string AppKey { get; set; } = "";
    public int PrimaryPid { get; set; }
    public List<int> Pids { get; set; } = new();
    public string ProcessName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ExePath { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string FileVersion { get; set; } = "";
    public bool IsSigned { get; set; }
    public string UserName { get; set; } = "";
    public bool IsOnline { get; set; } = true;

    public double DownloadBytesPerSec { get; set; }
    public double UploadBytesPerSec { get; set; }
    public long SessionDownloadBytes { get; set; }
    public long SessionUploadBytes { get; set; }
    public long TodayDownloadBytes { get; set; }
    public long TodayUploadBytes { get; set; }

    // Inline rule state for NetLimiter grid columns
    public bool DownloadLimitEnabled { get; set; }
    public long DownloadLimitBps { get; set; }
    public bool UploadLimitEnabled { get; set; }
    public long UploadLimitBps { get; set; }
    public bool PriorityEnabled { get; set; }
    public PriorityLevel PriorityLevel { get; set; } = PriorityLevel.Normal;
    public bool BlockerEnabled { get; set; }
    public BlockerAction? BlockerAction { get; set; }
    public bool HasQuota { get; set; }
    public double QuotaPercent { get; set; }
    public int ActiveRuleCount { get; set; }

    public NetworkZone PrimaryZone { get; set; } = NetworkZone.Internet;
    public List<ConnectionSnapshot> Connections { get; set; } = new();
    public double[] RecentDlHistory { get; set; } = Array.Empty<double>();
    public double[] RecentUlHistory { get; set; } = Array.Empty<double>();
}

public class SystemActivitySnapshot
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string MachineName { get; set; } = Environment.MachineName;
    public EngineMode EngineMode { get; set; }
    public string EngineStatusMessage { get; set; } = "";
    public bool IsElevated { get; set; }

    public double TotalDownloadBytesPerSec { get; set; }
    public double TotalUploadBytesPerSec { get; set; }
    public long SessionTotalDownloadBytes { get; set; }
    public long SessionTotalUploadBytes { get; set; }
    public long TodayTotalDownloadBytes { get; set; }
    public long TodayTotalUploadBytes { get; set; }

    public bool GlobalDlLimitEnabled { get; set; }
    public long GlobalDlLimitBps { get; set; }
    public bool GlobalUlLimitEnabled { get; set; }
    public long GlobalUlLimitBps { get; set; }

    public int TotalConnections { get; set; }
    public int ActiveRulesCount { get; set; }
    public long BlockedPacketsCount { get; set; }
    public long ThrottledPacketsCount { get; set; }

    public double[] GlobalDlHistory { get; set; } = Array.Empty<double>();
    public double[] GlobalUlHistory { get; set; } = Array.Empty<double>();
    public List<AppActivitySnapshot> Apps { get; set; } = new();
}

public class QuotaStatus
{
    public string RuleId { get; set; } = "";
    public string RuleName { get; set; } = "";
    public string TargetDisplay { get; set; } = "";
    public TrafficDirection Direction { get; set; }
    public QuotaPeriod Period { get; set; }
    public long UsedBytes { get; set; }
    public long LimitBytes { get; set; }
    public double Percent => LimitBytes > 0 ? Math.Min(100.0, (double)UsedBytes / LimitBytes * 100.0) : 0;
    public bool IsExceeded => LimitBytes > 0 && UsedBytes >= LimitBytes;
    public QuotaExceedAction ExceedAction { get; set; }
    public DateTime PeriodStartUtc { get; set; }
    public DateTime PeriodEndUtc { get; set; }
    public bool IsEnabled { get; set; }
}

public class BlockerEvent
{
    public long Id { get; set; }
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string AppName { get; set; } = "";
    public string AppPath { get; set; } = "";
    public int Pid { get; set; }
    public string RemoteIp { get; set; } = "";
    public string RemoteHost { get; set; } = "";
    public int RemotePort { get; set; }
    public int LocalPort { get; set; }
    public ProtocolType Protocol { get; set; }
    public TrafficDirection Direction { get; set; }
    public NetworkZone Zone { get; set; }
    public BlockerAction Action { get; set; }
    public string RuleName { get; set; } = "";
}

public enum AskScope
{
    ApplicationAll = 0,
    ApplicationAndRemoteIp = 1,
    ApplicationAndRemotePort = 2
}

public class BlockerAskDecision
{
    public BlockerAction Action { get; set; } = BlockerAction.Allow;
    public bool RememberPermanently { get; set; } = true;
    public AskScope Scope { get; set; } = AskScope.ApplicationAll;
    public TrafficDirection Direction { get; set; } = TrafficDirection.Both;
}

public class BlockerAskRequest
{
    public string RequestId { get; set; } = Guid.NewGuid().ToString("N");
    public string FlowSignature { get; set; } = "";
    public string AppName { get; set; } = "";
    public string AppPath { get; set; } = "";
    public string Publisher { get; set; } = "";
    public bool IsSigned { get; set; }
    public int Pid { get; set; }
    public string RemoteIp { get; set; } = "";
    public string RemoteHost { get; set; } = "";
    public int RemotePort { get; set; }
    public int LocalPort { get; set; }
    public ProtocolType Protocol { get; set; }
    public TrafficDirection Direction { get; set; }
    public NetworkZone Zone { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int TimeoutSeconds { get; set; } = 30;
    [System.Text.Json.Serialization.JsonIgnore]
    public TaskCompletionSource<BlockerAskDecision> DecisionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public class ConnectionHistoryRecord
{
    public long Id { get; set; }
    public DateTime StartTimeUtc { get; set; }
    public DateTime EndTimeUtc { get; set; }
    public string AppPath { get; set; } = "";
    public string AppName { get; set; } = "";
    public string Protocol { get; set; } = "TCP";
    public string LocalIp { get; set; } = "";
    public int LocalPort { get; set; }
    public string RemoteIp { get; set; } = "";
    public string RemoteHost { get; set; } = "";
    public int RemotePort { get; set; }
    public string Zone { get; set; } = "Internet";
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public string Action { get; set; } = "Allowed";
}

public class StatsBucket
{
    public DateTime BucketUtc { get; set; }
    public string Label { get; set; } = "";
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public long TotalBytes => DownloadBytes + UploadBytes;
}

public class AppStatsSummary
{
    public string AppPath { get; set; } = "";
    public string AppName { get; set; } = "";
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public long TotalBytes => DownloadBytes + UploadBytes;
    public double SharePercent { get; set; }
}

public class WebsiteStatsSummary
{
    public string HostKey { get; set; } = "";
    public string DisplayHost { get; set; } = "";
    public string SampleIp { get; set; } = "";
    public long DownloadBytes { get; set; }
    public long UploadBytes { get; set; }
    public long TotalBytes => DownloadBytes + UploadBytes;
    public double SharePercent { get; set; }
}
