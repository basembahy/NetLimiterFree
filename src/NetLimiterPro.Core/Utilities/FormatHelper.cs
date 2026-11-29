using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NetLimiterPro.Core.Models;

namespace NetLimiterPro.Core.Utilities;

public static class FormatHelper
{
    public static string FormatSpeed(double bytesPerSec, SpeedUnit unit = SpeedUnit.Auto)
    {
        if (bytesPerSec < 0) bytesPerSec = 0;

        return unit switch
        {
            SpeedUnit.Bps => $"{bytesPerSec:0} B/s",
            SpeedUnit.KBps => $"{bytesPerSec / 1024.0:0.##} KB/s",
            SpeedUnit.MBps => $"{bytesPerSec / (1024.0 * 1024.0):0.##} MB/s",
            SpeedUnit.Kbps => $"{bytesPerSec * 8.0 / 1000.0:0.##} Kbps",
            SpeedUnit.Mbps => $"{bytesPerSec * 8.0 / 1_000_000.0:0.##} Mbps",
            _ => FormatAutoSpeed(bytesPerSec)
        };
    }

    private static string FormatAutoSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1) return "0 B/s";
        if (bytesPerSec < 1024) return $"{bytesPerSec:0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024.0:0.0} KB/s";
        if (bytesPerSec < 1024L * 1024 * 1024) return $"{bytesPerSec / (1024.0 * 1024.0):0.00} MB/s";
        return $"{bytesPerSec / (1024.0 * 1024.0 * 1024.0):0.00} GB/s";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.00} MB";
        if (bytes < 1024L * 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0 * 1024.0):0.00} TB";
    }

    /// <summary>
    /// Parses user-entered speed limits such as "500 KB/s", "2.5 MB/s", "10 Mbps", "512k", or plain number (defaults to KB/s).
    /// Returns bytes per second.
    /// </summary>
    public static bool TryParseSpeedToBytesPerSec(string? input, out long bytesPerSec)
    {
        bytesPerSec = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var s = input.Trim().Replace(",", ".");
        var m = Regex.Match(s, @"^(\d+(?:\.\d+)?)\s*([a-zA-Z/]*)$");
        if (!m.Success) return false;

        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || val < 0)
            return false;

        var unit = m.Groups[2].Value.Trim().ToLowerInvariant();
        double bps = unit switch
        {
            "" or "k" or "kb" or "kb/s" or "kib/s" => val * 1024.0,
            "b" or "b/s" or "bps_bytes" => val,
            "m" or "mb" or "mb/s" or "mib/s" => val * 1024.0 * 1024.0,
            "g" or "gb" or "gb/s" => val * 1024.0 * 1024.0 * 1024.0,
            "kbps" or "kbit" or "kbit/s" => val * 1000.0 / 8.0,
            "mbps" or "mbit" or "mbit/s" => val * 1_000_000.0 / 8.0,
            "gbps" or "gbit" or "gbit/s" => val * 1_000_000_000.0 / 8.0,
            "bps" or "bit/s" => val / 8.0,
            _ => val * 1024.0
        };

        bytesPerSec = Math.Max(128, (long)Math.Round(bps));
        return true;
    }

    /// <summary>
    /// Parses volume string like "500 MB", "10 GB", "1.5 TB" into bytes.
    /// </summary>
    public static bool TryParseSizeToBytes(string? input, out long bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var s = input.Trim().Replace(",", ".");
        var m = Regex.Match(s, @"^(\d+(?:\.\d+)?)\s*([a-zA-Z]*)$");
        if (!m.Success) return false;

        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || val <= 0)
            return false;

        var unit = m.Groups[2].Value.Trim().ToLowerInvariant();
        double res = unit switch
        {
            "b" => val,
            "k" or "kb" => val * 1024.0,
            "" or "m" or "mb" => val * 1024.0 * 1024.0,
            "g" or "gb" => val * 1024.0 * 1024.0 * 1024.0,
            "t" or "tb" => val * 1024.0 * 1024.0 * 1024.0 * 1024.0,
            _ => val * 1024.0 * 1024.0
        };
        bytes = Math.Max(1024, (long)Math.Round(res));
        return true;
    }

    public static NetworkZone ClassifyIpZone(IPAddress? ip, IEnumerable<CustomZone>? customZones, out string zoneLabel)
    {
        zoneLabel = "Internet";
        if (ip == null) return NetworkZone.Internet;

        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip))
        {
            zoneLabel = "Loopback";
            return NetworkZone.Loopback;
        }

        if (customZones != null)
        {
            foreach (var cz in customZones)
            {
                foreach (var cidr in cz.Cidrs)
                {
                    if (IsIpInCidrOrRange(ip, cidr))
                    {
                        zoneLabel = cz.Name;
                        return NetworkZone.Custom;
                    }
                }
            }
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 169.254.0.0/16, 224.0.0.0/4 multicast, 0.0.0.0
            if (b[0] == 10 ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 169 && b[1] == 254) ||
                b[0] == 0 ||
                b[0] >= 224)
            {
                zoneLabel = "Local Network";
                return NetworkZone.LocalNetwork;
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.Equals(IPAddress.IPv6Any))
            {
                zoneLabel = "Local Network";
                return NetworkZone.LocalNetwork;
            }
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) // fc00::/7 Unique Local
            {
                zoneLabel = "Local Network";
                return NetworkZone.LocalNetwork;
            }
        }

        return NetworkZone.Internet;
    }

    public static bool IsIpInCidrOrRange(IPAddress ip, string spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return false;
        spec = spec.Trim();
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        // Comma-separated list
        if (spec.Contains(','))
            return spec.Split(',', StringSplitOptions.RemoveEmptyEntries).Any(part => IsIpInCidrOrRange(ip, part));

        // CIDR notation e.g. 192.168.1.0/24
        int slash = spec.IndexOf('/');
        if (slash > 0)
        {
            if (!IPAddress.TryParse(spec[..slash].Trim(), out var netIp)) return false;
            if (!int.TryParse(spec[(slash + 1)..].Trim(), out int prefixLen)) return false;
            if (netIp.IsIPv4MappedToIPv6) netIp = netIp.MapToIPv4();
            if (ip.AddressFamily != netIp.AddressFamily) return false;

            var ipBytes = ip.GetAddressBytes();
            var netBytes = netIp.GetAddressBytes();
            int maxBits = ipBytes.Length * 8;
            if (prefixLen < 0 || prefixLen > maxBits) return false;

            int fullBytes = prefixLen / 8;
            int remBits = prefixLen % 8;

            for (int i = 0; i < fullBytes; i++)
                if (ipBytes[i] != netBytes[i]) return false;

            if (remBits > 0)
            {
                byte mask = (byte)(0xFF << (8 - remBits));
                if ((ipBytes[fullBytes] & mask) != (netBytes[fullBytes] & mask)) return false;
            }
            return true;
        }

        // IP Range e.g. 10.0.0.1-10.0.0.254
        int dash = spec.IndexOf('-');
        if (dash > 0)
        {
            if (!IPAddress.TryParse(spec[..dash].Trim(), out var startIp)) return false;
            if (!IPAddress.TryParse(spec[(dash + 1)..].Trim(), out var endIp)) return false;
            if (startIp.AddressFamily != ip.AddressFamily || endIp.AddressFamily != ip.AddressFamily) return false;
            return CompareIpBytes(ip.GetAddressBytes(), startIp.GetAddressBytes()) >= 0 &&
                   CompareIpBytes(ip.GetAddressBytes(), endIp.GetAddressBytes()) <= 0;
        }

        // Exact IP
        if (IPAddress.TryParse(spec, out var exact))
        {
            if (exact.IsIPv4MappedToIPv6) exact = exact.MapToIPv4();
            return ip.Equals(exact);
        }

        return false;
    }

    private static int CompareIpBytes(byte[] a, byte[] b)
    {
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        }
        return 0;
    }

    public static bool IsPortInSpec(int port, string spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return false;
        foreach (var token in spec.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = token.Trim();
            int dash = t.IndexOf('-');
            if (dash > 0)
            {
                if (int.TryParse(t[..dash].Trim(), out int lo) &&
                    int.TryParse(t[(dash + 1)..].Trim(), out int hi) &&
                    port >= lo && port <= hi)
                    return true;
            }
            else if (int.TryParse(t, out int exact) && port == exact)
            {
                return true;
            }
        }
        return false;
    }

    public static bool WildcardMatch(string text, string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        if (string.IsNullOrEmpty(text)) return false;
        string regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(text, regexPattern, RegexOptions.IgnoreCase);
    }

    public static string HashSecret(string secret)
    {
        if (string.IsNullOrEmpty(secret)) return "";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("NetLimiterPro::" + secret));
        return Convert.ToHexString(bytes);
    }

    public static bool VerifySecret(string input, string storedHash)
    {
        if (string.IsNullOrEmpty(storedHash)) return true;
        return string.Equals(HashSecret(input), storedHash, StringComparison.OrdinalIgnoreCase);
    }
}
