using System.Text.Json;
using System.Text.Json.Serialization;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Utilities;

namespace NetLimiterPro.Core.Storage;

public class FullConfigBundle
{
    public string ExportedAtUtc { get; set; } = DateTime.UtcNow.ToString("O");
    public string Version { get; set; } = "5.4.0";
    public AppSettings Settings { get; set; } = new();
    public List<TrafficRule> Rules { get; set; } = new();
    public List<TrafficFilter> Filters { get; set; } = new();
    public List<CustomZone> Zones { get; set; } = new();
}

public class ConfigStore
{
    private readonly object _sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public AppSettings Settings { get; private set; } = new();
    public List<TrafficRule> Rules { get; private set; } = new();
    public List<TrafficFilter> Filters { get; private set; } = new();
    public List<CustomZone> Zones { get; private set; } = new();

    public event Action? ConfigChanged;

    public void LoadAll(bool createMissing = true)
    {
        lock (_sync)
        {
            Settings = LoadOrDefault(DataPaths.SettingsFile, () => new AppSettings());
            Rules = LoadOrDefault(DataPaths.RulesFile, () => new List<TrafficRule>());
            Filters = LoadOrDefault(DataPaths.FiltersFile, CreateDefaultFilters);
            Zones = LoadOrDefault(DataPaths.ZonesFile, CreateDefaultZones);

            // Ensure built-in filters always exist
            EnsureBuiltInFilters();

            // Persist initial defaults so Data\ folder is populated immediately
            if (!createMissing) return;
            if (!File.Exists(DataPaths.SettingsFile)) SaveInternal(DataPaths.SettingsFile, Settings);
            if (!File.Exists(DataPaths.RulesFile)) SaveInternal(DataPaths.RulesFile, Rules);
            if (!File.Exists(DataPaths.FiltersFile)) SaveInternal(DataPaths.FiltersFile, Filters);
            if (!File.Exists(DataPaths.ZonesFile)) SaveInternal(DataPaths.ZonesFile, Zones);
        }
    }

    public virtual void SaveSettings()
    {
        lock (_sync) SaveInternal(DataPaths.SettingsFile, Settings);
        ConfigChanged?.Invoke();
    }

    public void SaveRules()
    {
        lock (_sync)
        {
            var persistent = Rules.Where(r => !r.IsTemporary).ToList();
            SaveInternal(DataPaths.RulesFile, persistent);
        }
        ConfigChanged?.Invoke();
    }

    public void SaveFilters()
    {
        lock (_sync) SaveInternal(DataPaths.FiltersFile, Filters);
        ConfigChanged?.Invoke();
    }

    public void SaveZones()
    {
        lock (_sync) SaveInternal(DataPaths.ZonesFile, Zones);
        ConfigChanged?.Invoke();
    }

    public virtual void AddOrUpdateRule(TrafficRule rule)
    {
        lock (_sync)
        {
            var idx = Rules.FindIndex(r => r.Id == rule.Id);
            if (idx >= 0) Rules[idx] = rule;
            else
            {
                rule.Order = Rules.Count;
                Rules.Add(rule);
            }
        }
        SaveRules();
    }

    public virtual bool RemoveRule(string ruleId)
    {
        bool removed;
        lock (_sync) removed = Rules.RemoveAll(r => r.Id == ruleId) > 0;
        if (removed) SaveRules();
        return removed;
    }

    public virtual void MoveRuleOrder(string ruleId, int delta)
    {
        lock (_sync)
        {
            int idx = Rules.FindIndex(r => r.Id == ruleId);
            if (idx < 0) return;
            int target = Math.Clamp(idx + delta, 0, Rules.Count - 1);
            if (target == idx) return;
            var item = Rules[idx];
            Rules.RemoveAt(idx);
            Rules.Insert(target, item);
            for (int i = 0; i < Rules.Count; i++) Rules[i].Order = i;
        }
        SaveRules();
    }

    public virtual void AddOrUpdateFilter(TrafficFilter filter)
    {
        lock (_sync)
        {
            var idx = Filters.FindIndex(f => f.Id == filter.Id);
            if (idx >= 0) Filters[idx] = filter;
            else Filters.Add(filter);
        }
        SaveFilters();
    }

    public virtual bool RemoveFilter(string filterId)
    {
        bool removed;
        lock (_sync) removed = Filters.RemoveAll(f => f.Id == filterId && !f.IsBuiltIn) > 0;
        if (removed) SaveFilters();
        return removed;
    }

    public virtual void AddOrUpdateZone(CustomZone zone)
    {
        lock (_sync)
        {
            var idx = Zones.FindIndex(z => z.Id == zone.Id);
            if (idx >= 0) Zones[idx] = zone;
            else Zones.Add(zone);
        }
        SaveZones();
    }

    public virtual bool RemoveZone(string zoneId)
    {
        bool removed;
        lock (_sync) removed = Zones.RemoveAll(z => z.Id == zoneId) > 0;
        if (removed) SaveZones();
        return removed;
    }

    public void ExportBundle(string filePath)
    {
        lock (_sync)
        {
            var bundle = new FullConfigBundle
            {
                Settings = Settings,
                Rules = Rules.Where(r => !r.IsTemporary).ToList(),
                Filters = Filters,
                Zones = Zones
            };
            File.WriteAllText(filePath, JsonSerializer.Serialize(bundle, JsonOpts));
        }
    }

    public void ImportBundle(string filePath)
    {
        var json = File.ReadAllText(filePath);
        var bundle = JsonSerializer.Deserialize<FullConfigBundle>(json, JsonOpts)
            ?? throw new InvalidDataException("Invalid NetLimiter Pro configuration file.");
        ApplyBundle(bundle);
    }

    public virtual void ApplyBundle(FullConfigBundle bundle) => ReplaceConfig(bundle, persist: true);

    protected void ReplaceConfig(FullConfigBundle bundle, bool persist)
    {
        lock (_sync)
        {
            Settings = bundle.Settings ?? new AppSettings();
            Rules = bundle.Rules ?? new List<TrafficRule>();
            Filters = bundle.Filters ?? CreateDefaultFilters();
            Zones = bundle.Zones ?? CreateDefaultZones();
            EnsureBuiltInFilters();

            if (persist)
            {
                SaveInternal(DataPaths.SettingsFile, Settings);
                SaveInternal(DataPaths.RulesFile, Rules);
                SaveInternal(DataPaths.FiltersFile, Filters);
                SaveInternal(DataPaths.ZonesFile, Zones);
            }
        }
        ConfigChanged?.Invoke();
    }

    public FullConfigBundle GetBundle()
    {
        lock (_sync)
            return new FullConfigBundle
            {
                Settings = Settings,
                Rules = Rules.ToList(),
                Filters = Filters.ToList(),
                Zones = Zones.ToList()
            };
    }

    public void ApplySettingsPatch(System.Text.Json.Nodes.JsonObject changes)
    {
        lock (_sync)
        {
            var settings = (System.Text.Json.Nodes.JsonObject)JsonSerializer.SerializeToNode(Settings)!;
            foreach (var (name, value) in changes)
                if (settings.ContainsKey(name))
                    settings[name] = value?.DeepClone();
            Settings = settings.Deserialize<AppSettings>() ?? new AppSettings();
            SaveInternal(DataPaths.SettingsFile, Settings);
        }
        ConfigChanged?.Invoke();
    }

    public List<TrafficRule> GetRulesSnapshot()
    {
        lock (_sync) return Rules.OrderBy(r => r.Order).ToList();
    }

    public List<TrafficFilter> GetFiltersSnapshot()
    {
        lock (_sync) return Filters.ToList();
    }

    public List<CustomZone> GetZonesSnapshot()
    {
        lock (_sync) return Zones.ToList();
    }

    private void EnsureBuiltInFilters()
    {
        var defaults = CreateDefaultFilters();
        foreach (var def in defaults)
        {
            if (!Filters.Any(f => f.Id == def.Id))
                Filters.Insert(0, def);
        }
    }

    private static List<TrafficFilter> CreateDefaultFilters() => new()
    {
        new TrafficFilter
        {
            Id = "builtin_internet",
            Name = "Internet",
            Description = "All external public Internet traffic",
            IsBuiltIn = true,
            ColorHex = "#2563EB",
            Conditions = new() { new FilterCondition { Field = FilterField.Zone, Operator = FilterOperator.Equals, Value = "Internet" } }
        },
        new TrafficFilter
        {
            Id = "builtin_local",
            Name = "Local Network",
            Description = "Private LAN traffic (RFC 1918 & Link-Local)",
            IsBuiltIn = true,
            ColorHex = "#16A34A",
            Conditions = new() { new FilterCondition { Field = FilterField.Zone, Operator = FilterOperator.Equals, Value = "LocalNetwork" } }
        },
        new TrafficFilter
        {
            Id = "builtin_loopback",
            Name = "Loopback",
            Description = "Local machine loopback traffic (127.0.0.1 / ::1)",
            IsBuiltIn = true,
            IgnoreLimits = true,
            ColorHex = "#64748B",
            Conditions = new() { new FilterCondition { Field = FilterField.Zone, Operator = FilterOperator.Equals, Value = "Loopback" } }
        },
        new TrafficFilter
        {
            Id = "builtin_web",
            Name = "Web Traffic (HTTP/HTTPS)",
            Description = "TCP traffic on standard web ports 80 and 443",
            IsBuiltIn = true,
            ColorHex = "#0EA5E9",
            Conditions = new()
            {
                new FilterCondition { Field = FilterField.Protocol, Operator = FilterOperator.Equals, Value = "TCP" },
                new FilterCondition { Field = FilterField.RemotePort, Operator = FilterOperator.InCidrOrRange, Value = "80,443" }
            }
        },
        new TrafficFilter
        {
            Id = "builtin_dns",
            Name = "DNS Queries",
            Description = "Domain Name System traffic on port 53",
            IsBuiltIn = true,
            ColorHex = "#8B5CF6",
            Conditions = new()
            {
                new FilterCondition { Field = FilterField.RemotePort, Operator = FilterOperator.Equals, Value = "53" }
            }
        }
    };

    private static List<CustomZone> CreateDefaultZones() => new()
    {
        new CustomZone
        {
            Id = "zone_vpn_example",
            Name = "Corporate / VPN",
            Description = "Optional custom zone for corporate or WireGuard/OpenVPN subnets",
            Cidrs = new() { "10.8.0.0/24" },
            IsTrusted = true
        }
    };

    private static T LoadOrDefault<T>(string path, Func<T> factory)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var parsed = JsonSerializer.Deserialize<T>(json, JsonOpts);
                if (parsed != null) return parsed;
            }
        }
        catch { /* fall back to default */ }
        return factory();
    }

    private static void SaveInternal<T>(string path, T obj)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(obj, JsonOpts));
            File.Move(tmp, path, true);
        }
        catch { /* best effort */ }
    }
}
