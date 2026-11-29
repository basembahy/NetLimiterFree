using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Storage;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.Core.Engine;

public readonly struct PacketContext
{
    public int Pid { get; init; }
    public string AppPath { get; init; }
    public string AppName { get; init; }
    public string ServiceName { get; init; }
    public string UserName { get; init; }
    public IPAddress LocalIp { get; init; }
    public int LocalPort { get; init; }
    public IPAddress RemoteIp { get; init; }
    public int RemotePort { get; init; }
    public ProtocolType Protocol { get; init; }
    public TrafficDirection Direction { get; init; }
    public NetworkZone Zone { get; init; }
    public string ZoneLabel { get; init; }
    public int PacketBytes { get; init; }
}

public readonly struct RuleEvaluationResult
{
    public bool IgnoreTraffic { get; init; }
    public bool IgnoreLimits { get; init; }
    public BlockerAction? BlockerAction { get; init; }
    public string? MatchedBlockerRuleName { get; init; }
    public long? EffectiveLimitBytesPerSec { get; init; }
    public string? MatchedLimitRuleId { get; init; }
    public PriorityLevel Priority { get; init; }
    public bool QuotaExceededBlock { get; init; }
    public string? QuotaExceededRuleName { get; init; }
}

/// <summary>
/// High-resolution thread-safe virtual-clock Token Bucket & Pacer using Stopwatch ticks.
/// Guarantees tight convergence to target bytes/sec even under heavy TCP packet bursts.
/// </summary>
public sealed class TokenBucket
{
    private readonly object _lock = new();
    private double _rateBytesPerSec;
    private double _capacityBytes;
    private double _tokens;
    private long _lastTimestamp;
    private long _nextReleaseTick;
    private static readonly double TickFrequency = Stopwatch.Frequency;

    public TokenBucket(long bytesPerSec)
    {
        long now = Stopwatch.GetTimestamp();
        _lastTimestamp = now;
        _nextReleaseTick = now;
        UpdateRate(bytesPerSec);
        _tokens = _capacityBytes;
    }

    public long RateBytesPerSec
    {
        get { lock (_lock) return (long)_rateBytesPerSec; }
    }

    public void UpdateRate(long bytesPerSec)
    {
        lock (_lock)
        {
            double clamped = Math.Max(128.0, bytesPerSec);
            _rateBytesPerSec = clamped;
            // Tight 80ms burst ceiling (min 2KB, max 256KB) for crisp TCP pacing
            _capacityBytes = Math.Clamp(clamped * 0.08, 2048.0, 256.0 * 1024.0);
            if (_tokens > _capacityBytes) _tokens = _capacityBytes;
        }
    }

    /// <summary>
    /// Reserves transmission slot for a packet of <paramref name="bytes"/>.
    /// Returns (ShouldDrop, ReleaseTick, WaitMs):
    /// - WaitMs == 0: send immediately.
    /// - WaitMs > 0 and !ShouldDrop: pace packet until ReleaseTick (slot already reserved).
    /// - ShouldDrop == true: queue backlog exceeds maxQueueMs; drop packet to trigger TCP AIMD slowdown.
    /// </summary>
    public (bool ShouldDrop, long ReleaseTick, int WaitMs) ReservePacket(int bytes, int maxQueueMs = 350)
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            long maxBurstTicks = (long)(0.05 * TickFrequency); // allow up to 50ms initial burst credit
            long minAllowedTick = now - maxBurstTicks;
            if (_nextReleaseTick < minAllowedTick)
                _nextReleaseTick = minAllowedTick;

            long costTicks = Math.Max(1, (long)(bytes / _rateBytesPerSec * TickFrequency));
            long scheduledTick = _nextReleaseTick;
            long waitTicks = scheduledTick - now;

            if (waitTicks <= 0)
            {
                _nextReleaseTick = scheduledTick + costTicks;
                return (false, now, 0);
            }

            int waitMs = (int)Math.Ceiling(waitTicks * 1000.0 / TickFrequency);
            if (waitMs > maxQueueMs)
            {
                // Do not advance _nextReleaseTick on dropped packets
                return (true, 0, waitMs);
            }

            _nextReleaseTick = scheduledTick + costTicks;
            return (false, scheduledTick, waitMs);
        }
    }

    /// <summary>
    /// Legacy immediate-consume check used by unit tests and synchronous probes.
    /// </summary>
    public int TryConsume(int bytes)
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (now - _lastTimestamp) / TickFrequency;
            if (elapsedSec > 0)
            {
                _tokens = Math.Min(_capacityBytes, _tokens + elapsedSec * _rateBytesPerSec);
                _lastTimestamp = now;
            }

            if (_tokens >= bytes)
            {
                _tokens -= bytes;
                return 0;
            }

            double deficit = bytes - _tokens;
            double waitMs = (deficit / _rateBytesPerSec) * 1000.0;
            return Math.Max(1, (int)Math.Ceiling(waitMs));
        }
    }

    public void ForceConsume(int bytes)
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (now - _lastTimestamp) / TickFrequency;
            if (elapsedSec > 0)
            {
                _tokens = Math.Min(_capacityBytes, _tokens + elapsedSec * _rateBytesPerSec);
                _lastTimestamp = now;
            }
            _tokens = Math.Max(-_capacityBytes * 0.5, _tokens - bytes);
        }
    }
}

public sealed class RuleEngine
{
    private readonly ConfigStore _config;
    private readonly StatsDatabase? _statsDb;
    private readonly ConcurrentDictionary<string, TokenBucket> _buckets = new();
    private readonly ConcurrentDictionary<string, (string PeriodKey, long DlBytes, long UlBytes)> _quotaCounters = new();
    private readonly ConcurrentDictionary<string, bool> _quotaAlerted = new();

    public event Action<QuotaStatus>? QuotaExceeded;

    public RuleEngine(ConfigStore config, StatsDatabase? statsDb = null)
    {
        _config = config;
        _statsDb = statsDb;
    }

    public static bool MatchesFilter(TrafficFilter filter, in PacketContext ctx)
    {
        if (!filter.IsEnabled) return false;
        if (filter.Conditions.Count == 0) return true;

        bool matchAll = filter.MatchMode == FilterMatchMode.MatchAll;
        foreach (var cond in filter.Conditions)
        {
            bool m = MatchesCondition(cond, ctx);
            if (matchAll && !m) return false;
            if (!matchAll && m) return true;
        }
        return matchAll;
    }

    private static bool MatchesCondition(FilterCondition c, in PacketContext ctx)
    {
        string val = c.Value?.Trim() ?? "";
        if (string.IsNullOrEmpty(val)) return true;

        return c.Field switch
        {
            FilterField.AppPath => MatchString(ctx.AppPath, val, c.Operator),
            FilterField.AppName => MatchString(ctx.AppName, val, c.Operator),
            FilterField.ServiceName => MatchString(ctx.ServiceName, val, c.Operator),
            FilterField.UserName => MatchString(ctx.UserName, val, c.Operator),
            FilterField.Protocol => MatchString(ctx.Protocol.ToString(), val, c.Operator),
            FilterField.Direction => MatchString(ctx.Direction.ToString(), val, c.Operator),
            FilterField.Zone => MatchString(ctx.Zone.ToString(), val, c.Operator) || MatchString(ctx.ZoneLabel, val, c.Operator),
            FilterField.RemoteIp => c.Operator == FilterOperator.NotEquals
                ? !FormatHelper.IsIpInCidrOrRange(ctx.RemoteIp, val)
                : FormatHelper.IsIpInCidrOrRange(ctx.RemoteIp, val),
            FilterField.LocalIp => c.Operator == FilterOperator.NotEquals
                ? !FormatHelper.IsIpInCidrOrRange(ctx.LocalIp, val)
                : FormatHelper.IsIpInCidrOrRange(ctx.LocalIp, val),
            FilterField.RemotePort => c.Operator == FilterOperator.NotEquals
                ? !FormatHelper.IsPortInSpec(ctx.RemotePort, val)
                : FormatHelper.IsPortInSpec(ctx.RemotePort, val),
            FilterField.LocalPort => c.Operator == FilterOperator.NotEquals
                ? !FormatHelper.IsPortInSpec(ctx.LocalPort, val)
                : FormatHelper.IsPortInSpec(ctx.LocalPort, val),
            _ => false
        };
    }

    private static bool MatchString(string actual, string expected, FilterOperator op)
    {
        actual ??= "";
        return op switch
        {
            FilterOperator.Equals => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
            FilterOperator.NotEquals => !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase),
            FilterOperator.Contains => actual.Contains(expected, StringComparison.OrdinalIgnoreCase),
            FilterOperator.StartsWith => actual.StartsWith(expected, StringComparison.OrdinalIgnoreCase),
            FilterOperator.Wildcard => FormatHelper.WildcardMatch(actual, expected),
            FilterOperator.InCidrOrRange => actual.Contains(expected, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    public bool MatchesRule(TrafficRule rule, in PacketContext ctx, IReadOnlyList<TrafficFilter> filters, DateTime localNow)
    {
        if (!rule.IsEnabled) return false;
        if (_config.Settings.SchedulerEnabled && !rule.Schedule.IsActiveAt(localNow)) return false;

        // Direction check
        if (rule.Direction != TrafficDirection.Both && rule.Direction != ctx.Direction)
            return false;

        // Zone check
        if (rule.Zone != NetworkZone.Any)
        {
            if (rule.Zone == NetworkZone.Custom)
            {
                if (!string.Equals(rule.CustomZoneName, ctx.ZoneLabel, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else if (rule.Zone != ctx.Zone)
            {
                return false;
            }
        }

        // Protocol check
        if (rule.Protocol != ProtocolType.Any && rule.Protocol != ctx.Protocol)
            return false;

        // Filter check
        if (!string.IsNullOrWhiteSpace(rule.FilterId))
        {
            var flt = filters.FirstOrDefault(f => f.Id == rule.FilterId);
            if (flt == null || !MatchesFilter(flt, ctx))
                return false;
        }

        // Global computer rule matches all apps
        if (!rule.IsGlobalComputerRule)
        {
            if (!string.IsNullOrWhiteSpace(rule.AppPath))
            {
                bool pathMatch = string.Equals(rule.AppPath, ctx.AppPath, StringComparison.OrdinalIgnoreCase)
                    || FormatHelper.WildcardMatch(ctx.AppPath, rule.AppPath);
                if (!pathMatch) return false;
            }
            else if (!string.IsNullOrWhiteSpace(rule.AppName))
            {
                if (!string.Equals(rule.AppName, ctx.AppName, StringComparison.OrdinalIgnoreCase) &&
                    !FormatHelper.WildcardMatch(ctx.AppName, rule.AppName))
                    return false;
            }

            if (!string.IsNullOrWhiteSpace(rule.ServiceName))
            {
                if (!string.Equals(rule.ServiceName, ctx.ServiceName, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }

        // Optional Remote IP / Port specificity (per-connection rules)
        if (!string.IsNullOrWhiteSpace(rule.RemoteIp))
        {
            if (!FormatHelper.IsIpInCidrOrRange(ctx.RemoteIp, rule.RemoteIp))
                return false;
        }
        if (rule.RemotePort.HasValue && rule.RemotePort.Value > 0)
        {
            if (ctx.RemotePort != rule.RemotePort.Value)
                return false;
        }

        return true;
    }

    public RuleEvaluationResult Evaluate(in PacketContext ctx)
    {
        var settings = _config.Settings;
        var filters = _config.GetFiltersSnapshot();
        var rules = _config.GetRulesSnapshot();
        var localNow = DateTime.Now;
        var utcNow = DateTime.UtcNow;

        bool ignoreTraffic = false;
        bool ignoreLimits = false;

        foreach (var f in filters)
        {
            if ((f.IgnoreTraffic || f.IgnoreLimits) && MatchesFilter(f, ctx))
            {
                if (f.IgnoreTraffic) ignoreTraffic = true;
                if (f.IgnoreLimits) ignoreLimits = true;
            }
        }

        if (ignoreTraffic)
            return new RuleEvaluationResult { IgnoreTraffic = true, IgnoreLimits = true, Priority = PriorityLevel.Normal };

        BlockerAction? blockerAction = null;
        string? blockerRuleName = null;
        long? minLimit = null;
        string? limitRuleId = null;
        PriorityLevel priority = PriorityLevel.Normal;
        bool priorityMatched = false;
        bool quotaBlock = false;
        string? quotaRuleName = null;

        foreach (var rule in rules)
        {
            if (!MatchesRule(rule, ctx, filters, localNow))
                continue;

            switch (rule.RuleType)
            {
                case RuleType.Blocker when settings.BlockerEnabled && blockerAction == null:
                    blockerAction = rule.BlockerAction;
                    blockerRuleName = string.IsNullOrWhiteSpace(rule.Name) ? $"Blocker ({rule.BlockerAction})" : rule.Name;
                    rule.HitCount++;
                    break;

                case RuleType.Limit when settings.LimiterEnabled && !ignoreLimits:
                    if (!minLimit.HasValue || rule.LimitBytesPerSec < minLimit.Value)
                    {
                        minLimit = rule.LimitBytesPerSec;
                        limitRuleId = rule.Id;
                    }
                    rule.HitCount++;
                    break;

                case RuleType.Priority when settings.PriorityEnabled && !priorityMatched:
                    priority = rule.PriorityLevel;
                    priorityMatched = true;
                    rule.HitCount++;
                    break;

                case RuleType.Quota when settings.QuotasEnabled:
                    var status = TrackAndCheckQuota(rule, ctx.Direction, ctx.PacketBytes, utcNow);
                    if (status.IsExceeded)
                    {
                        rule.HitCount++;
                        if (_quotaAlerted.TryAdd($"{rule.Id}:{GetPeriodKey(rule, utcNow).Key}", true))
                            QuotaExceeded?.Invoke(status);

                        if (rule.QuotaExceedAction == QuotaExceedAction.Block)
                        {
                            quotaBlock = true;
                            quotaRuleName = string.IsNullOrWhiteSpace(rule.Name) ? "Quota Exceeded" : rule.Name;
                        }
                        else if (rule.QuotaExceedAction == QuotaExceedAction.ApplyLimit && !ignoreLimits)
                        {
                            long fb = Math.Max(1024, rule.QuotaFallbackLimitBytesPerSec);
                            if (!minLimit.HasValue || fb < minLimit.Value)
                            {
                                minLimit = fb;
                                limitRuleId = $"quota_limit_{rule.Id}";
                            }
                        }
                    }
                    break;
            }
        }

        // Apply Global Blocker Mode when no explicit blocker rule matched
        if (settings.BlockerEnabled && blockerAction == null)
        {
            blockerAction = settings.BlockerMode switch
            {
                BlockerMode.BlockAll => BlockerAction.Deny,
                BlockerMode.AllowAll => BlockerAction.Allow,
                BlockerMode.Ask => BlockerAction.Ask,
                _ => null
            };
            if (blockerAction != null)
                blockerRuleName = $"Global Mode ({settings.BlockerMode})";
        }

        return new RuleEvaluationResult
        {
            IgnoreTraffic = false,
            IgnoreLimits = ignoreLimits,
            BlockerAction = blockerAction,
            MatchedBlockerRuleName = blockerRuleName,
            EffectiveLimitBytesPerSec = minLimit,
            MatchedLimitRuleId = limitRuleId,
            Priority = priority,
            QuotaExceededBlock = quotaBlock,
            QuotaExceededRuleName = quotaRuleName
        };
    }

    public TokenBucket GetOrCreateBucket(string bucketKey, long rateBytesPerSec)
    {
        var bucket = _buckets.GetOrAdd(bucketKey, _ => new TokenBucket(rateBytesPerSec));
        if (bucket.RateBytesPerSec != rateBytesPerSec)
            bucket.UpdateRate(rateBytesPerSec);
        return bucket;
    }

    public QuotaStatus TrackAndCheckQuota(TrafficRule rule, TrafficDirection dir, int bytes, DateTime utcNow)
    {
        var (periodKey, startUtc, endUtc) = GetPeriodKey(rule, utcNow);

        var entry = _quotaCounters.AddOrUpdate(
            rule.Id,
            _ =>
            {
                var persisted = _statsDb?.GetQuotaUsage(rule.Id, periodKey) ?? (0, 0);
                long dl = persisted.DlBytes + (dir == TrafficDirection.Inbound ? bytes : 0);
                long ul = persisted.UlBytes + (dir == TrafficDirection.Outbound ? bytes : 0);
                return (periodKey, dl, ul);
            },
            (_, old) =>
            {
                if (old.PeriodKey != periodKey)
                {
                    long dl = dir == TrafficDirection.Inbound ? bytes : 0;
                    long ul = dir == TrafficDirection.Outbound ? bytes : 0;
                    return (periodKey, dl, ul);
                }
                return (
                    periodKey,
                    old.DlBytes + (dir == TrafficDirection.Inbound ? bytes : 0),
                    old.UlBytes + (dir == TrafficDirection.Outbound ? bytes : 0)
                );
            });

        long used = rule.Direction switch
        {
            TrafficDirection.Inbound => entry.DlBytes,
            TrafficDirection.Outbound => entry.UlBytes,
            _ => entry.DlBytes + entry.UlBytes
        };

        return new QuotaStatus
        {
            RuleId = rule.Id,
            RuleName = string.IsNullOrWhiteSpace(rule.Name) ? $"Quota ({rule.AppName ?? "All"})" : rule.Name,
            TargetDisplay = rule.IsGlobalComputerRule ? "This Computer" : (!string.IsNullOrEmpty(rule.AppName) ? rule.AppName : rule.FilterId ?? "All Traffic"),
            Direction = rule.Direction,
            Period = rule.QuotaPeriod,
            UsedBytes = used,
            LimitBytes = rule.QuotaLimitBytes,
            ExceedAction = rule.QuotaExceedAction,
            PeriodStartUtc = startUtc,
            PeriodEndUtc = endUtc,
            IsEnabled = rule.IsEnabled
        };
    }

    public List<QuotaStatus> GetAllQuotaStatuses()
    {
        var utcNow = DateTime.UtcNow;
        var list = new List<QuotaStatus>();
        foreach (var rule in _config.GetRulesSnapshot().Where(r => r.RuleType == RuleType.Quota))
        {
            list.Add(TrackAndCheckQuota(rule, TrafficDirection.Both, 0, utcNow));
        }
        return list;
    }

    public void FlushQuotasToDatabase()
    {
        if (_statsDb == null) return;
        foreach (var kv in _quotaCounters)
        {
            _statsDb.UpsertQuotaUsage(kv.Key, kv.Value.PeriodKey, kv.Value.DlBytes, kv.Value.UlBytes);
        }
    }

    public void ResetQuota(string ruleId)
    {
        _quotaCounters.TryRemove(ruleId, out _);
        foreach (var k in _quotaAlerted.Keys.Where(k => k.StartsWith(ruleId + ":")).ToList())
            _quotaAlerted.TryRemove(k, out _);
        _statsDb?.ResetQuotaUsage(ruleId);
    }

    public static (string Key, DateTime StartUtc, DateTime EndUtc) GetPeriodKey(TrafficRule rule, DateTime utcNow)
    {
        var local = utcNow.ToLocalTime();
        switch (rule.QuotaPeriod)
        {
            case QuotaPeriod.Hourly:
            {
                var s = new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0, DateTimeKind.Local);
                return ($"H:{s:yyyyMMddHH}", s.ToUniversalTime(), s.AddHours(1).ToUniversalTime());
            }
            case QuotaPeriod.Daily:
            {
                var s = local.Date;
                return ($"D:{s:yyyyMMdd}", s.ToUniversalTime(), s.AddDays(1).ToUniversalTime());
            }
            case QuotaPeriod.Weekly:
            {
                int diff = (7 + (local.DayOfWeek - DayOfWeek.Monday)) % 7;
                var s = local.Date.AddDays(-diff);
                return ($"W:{s:yyyyMMdd}", s.ToUniversalTime(), s.AddDays(7).ToUniversalTime());
            }
            case QuotaPeriod.Monthly:
            {
                var s = new DateTime(local.Year, local.Month, 1, 0, 0, 0, DateTimeKind.Local);
                return ($"M:{s:yyyyMM}", s.ToUniversalTime(), s.AddMonths(1).ToUniversalTime());
            }
            default:
            {
                int hrs = Math.Max(1, rule.QuotaCustomHours);
                long epochHours = new DateTimeOffset(utcNow).ToUnixTimeSeconds() / (hrs * 3600L);
                var s = DateTimeOffset.FromUnixTimeSeconds(epochHours * hrs * 3600L).UtcDateTime;
                return ($"C{hrs}:{epochHours}", s, s.AddHours(hrs));
            }
        }
    }
}
