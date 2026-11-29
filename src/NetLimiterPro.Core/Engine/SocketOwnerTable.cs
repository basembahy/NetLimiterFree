using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Native;

namespace NetLimiterPro.Core.Engine;

// Each instance represents one complete IP Helper scan. Replacing it also removes closed sockets.
internal sealed class SocketOwnerTable
{
    private readonly Dictionary<string, int> _tcp = new();
    private readonly Dictionary<(string Address, int Port), int> _udp = new();

    internal SocketOwnerTable(IEnumerable<RawConnectionEntry> rows)
    {
        foreach (var row in rows)
        {
            if (row.Pid <= 0 || row.LocalPort == 0) continue;
            if (row.Protocol == ProtocolType.TCP && row.RemotePort != 0)
                AddOwner(_tcp, NetworkMonitorService.MakeFlowKey(row.Protocol, row.LocalIp.ToString(),
                    row.LocalPort, row.RemoteIp.ToString(), row.RemotePort), row.Pid);
            else if (row.Protocol == ProtocolType.UDP)
                AddOwner(_udp, (row.LocalIp.ToString(), row.LocalPort), row.Pid);
        }
    }

    private static void AddOwner<TKey>(Dictionary<TKey, int> owners, TKey key, int pid) where TKey : notnull
    {
        owners[key] = owners.TryGetValue(key, out int previous) && previous != pid ? 0 : pid;
    }

    internal int Lookup(ProtocolType protocol, string flowKey, string localIp, int localPort)
    {
        if (protocol == ProtocolType.TCP) return _tcp.GetValueOrDefault(flowKey);
        if (protocol != ProtocolType.UDP) return 0;
        string wildcard = localIp.Contains(':') ? "::" : "0.0.0.0";
        bool hasWildcard = _udp.TryGetValue((wildcard, localPort), out int bound);
        if (!_udp.TryGetValue((localIp, localPort), out int exact)) return bound;
        return hasWildcard && bound != exact ? 0 : exact;
    }
}
