using System.Collections.Concurrent;
using NetLimiterPro.Core.Models;
using NetLimiterPro.Core.Native;

namespace NetLimiterPro.Core.Engine;

internal readonly record struct PacketOwner(int Pid, bool PendingKernel = false)
{
    public int AccountingPid => PendingKernel ? 0 : Pid;
}

internal sealed class EndpointOwners
{
    private readonly record struct Report(ulong Endpoint, int Pid);
    private readonly ConcurrentDictionary<string, Report> _sockets = new();
    private readonly ConcurrentDictionary<string, Report> _flows = new();
    private volatile SocketOwnerTable _table = new([]);

    internal void ReplaceTable(IEnumerable<RawConnectionEntry> rows) => _table = new SocketOwnerTable(rows);

    internal void Observe(WinDivertNative.Layer layer, string key, ulong endpoint, int pid, bool closed)
    {
        var reports = layer == WinDivertNative.Layer.Socket ? _sockets : _flows;
        if (!closed)
        {
            reports[key] = new Report(endpoint, pid);
        }
        else if (reports.TryGetValue(key, out var previous) && previous.Endpoint == endpoint && previous.Pid == pid)
        {
            reports.TryRemove(new KeyValuePair<string, Report>(key, previous));
        }
    }

    internal PacketOwner Lookup(ProtocolType proto, string key, string localIp, int localPort)
    {
        _sockets.TryGetValue(key, out var socket);
        if (socket.Pid > 4) return new(socket.Pid);
        _flows.TryGetValue(key, out var flow);
        if (flow.Pid > 4) return new(flow.Pid);

        // Filtering drivers can report PID 4 for a flow whose socket belongs to an application.
        int tablePid = _table.Lookup(proto, key, localIp, localPort);
        if (tablePid != 0) return new(tablePid);
        if (socket.Pid != 4 && flow.Pid != 4) return default;

        // Keep System rule enforcement on a kernel report. TCP/UDP byte accounting waits for
        // a matching socket. The same filter driver can report PID 4 for the entire connection.
        return new(4, PendingKernel: proto is ProtocolType.TCP or ProtocolType.UDP);
    }
}
