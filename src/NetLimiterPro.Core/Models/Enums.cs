namespace NetLimiterPro.Core.Models;

public enum RuleType
{
    Limit = 0,
    Blocker = 1,
    Priority = 2,
    Quota = 3
}

public enum TrafficDirection
{
    Inbound = 0,
    Outbound = 1,
    Both = 2
}

public enum BlockerAction
{
    Allow = 0,
    Deny = 1,
    Ask = 2
}

public enum BlockerMode
{
    Normal = 0,
    Ask = 1,
    BlockAll = 2,
    AllowAll = 3,
    Disabled = 4
}

public enum PriorityLevel
{
    Low = 0,
    Normal = 1,
    High = 2,
    Critical = 3
}

public enum NetworkZone
{
    Any = 0,
    Internet = 1,
    LocalNetwork = 2,
    Loopback = 3,
    Custom = 4
}

public enum QuotaPeriod
{
    Hourly = 0,
    Daily = 1,
    Weekly = 2,
    Monthly = 3,
    CustomHours = 4
}

public enum QuotaExceedAction
{
    Block = 0,
    ApplyLimit = 1,
    NotifyOnly = 2
}

public enum SpeedUnit
{
    Auto = 0,
    Bps = 1,
    KBps = 2,
    MBps = 3,
    Kbps = 4,
    Mbps = 5
}

public enum ProtocolType
{
    Any = 0,
    TCP = 6,
    UDP = 17,
    ICMP = 1,
    ICMPv6 = 58,
    Other = 255
}

public enum EngineMode
{
    Stopped = 0,
    MonitorFallback = 1,
    WinDivertKernel = 2
}

public enum FilterMatchMode
{
    MatchAll = 0,
    MatchAny = 1
}

public enum FilterField
{
    AppPath = 0,
    AppName = 1,
    ServiceName = 2,
    RemoteIp = 3,
    LocalIp = 4,
    RemotePort = 5,
    LocalPort = 6,
    Protocol = 7,
    Direction = 8,
    Zone = 9,
    UserName = 10
}

public enum FilterOperator
{
    Equals = 0,
    NotEquals = 1,
    Contains = 2,
    StartsWith = 3,
    Wildcard = 4,
    InCidrOrRange = 5
}
