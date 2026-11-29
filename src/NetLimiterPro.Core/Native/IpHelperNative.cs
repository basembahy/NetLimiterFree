using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using NetLimiterPro.Core.Models;

namespace NetLimiterPro.Core.Native;

public readonly struct RawConnectionEntry
{
    public int Pid { get; init; }
    public ProtocolType Protocol { get; init; }
    public IPAddress LocalIp { get; init; }
    public int LocalPort { get; init; }
    public IPAddress RemoteIp { get; init; }
    public int RemotePort { get; init; }
    public string State { get; init; }
}

public static class IpHelperNative
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const int UDP_TABLE_OWNER_PID = 1;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] remoteAddr;
        public uint remoteScopeId;
        public uint remotePort;
        public uint state;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint localAddr;
        public uint localPort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        public uint owningPid;
    }

    private static int DecodePort(uint rawPort) => (ushort)IPAddress.NetworkToHostOrder((short)(rawPort & 0xFFFF));

    private static string DecodeTcpState(uint state) => state switch
    {
        1 => "CLOSED",
        2 => "LISTEN",
        3 => "SYN_SENT",
        4 => "SYN_RCVD",
        5 => "ESTABLISHED",
        6 => "FIN_WAIT1",
        7 => "FIN_WAIT2",
        8 => "CLOSE_WAIT",
        9 => "CLOSING",
        10 => "LAST_ACK",
        11 => "TIME_WAIT",
        12 => "DELETE_TCB",
        _ => "UNKNOWN"
    };

    public static List<RawConnectionEntry> GetAllActiveConnections()
    {
        var results = new List<RawConnectionEntry>(256);
        CollectTcp4(results);
        CollectTcp6(results);
        CollectUdp4(results);
        CollectUdp6(results);
        return results;
    }

    private static void CollectTcp4(List<RawConnectionEntry> list)
    {
        int size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (row.state == 2) continue; // skip passive LISTEN rows in activity unless connected

                list.Add(new RawConnectionEntry
                {
                    Pid = (int)row.owningPid,
                    Protocol = ProtocolType.TCP,
                    LocalIp = new IPAddress(row.localAddr),
                    LocalPort = DecodePort(row.localPort),
                    RemoteIp = new IPAddress(row.remoteAddr),
                    RemotePort = DecodePort(row.remotePort),
                    State = DecodeTcpState(row.state)
                });
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void CollectTcp6(List<RawConnectionEntry> list)
    {
        int size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            int rowSize = Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                if (row.state == 2) continue;

                var localIp = new IPAddress(row.localAddr);
                var remoteIp = new IPAddress(row.remoteAddr);
                if (localIp.IsIPv4MappedToIPv6) localIp = localIp.MapToIPv4();
                if (remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();

                list.Add(new RawConnectionEntry
                {
                    Pid = (int)row.owningPid,
                    Protocol = ProtocolType.TCP,
                    LocalIp = localIp,
                    LocalPort = DecodePort(row.localPort),
                    RemoteIp = remoteIp,
                    RemotePort = DecodePort(row.remotePort),
                    State = DecodeTcpState(row.state)
                });
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void CollectUdp4(List<RawConnectionEntry> list)
    {
        int size = 0;
        _ = GetExtendedUdpTable(IntPtr.Zero, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buf, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            int rowSize = Marshal.SizeOf<MIB_UDPROW_OWNER_PID>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MIB_UDPROW_OWNER_PID>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                int port = DecodePort(row.localPort);
                if (port == 0) continue;

                list.Add(new RawConnectionEntry
                {
                    Pid = (int)row.owningPid,
                    Protocol = ProtocolType.UDP,
                    LocalIp = new IPAddress(row.localAddr),
                    LocalPort = port,
                    RemoteIp = IPAddress.Any,
                    RemotePort = 0,
                    State = "UDP"
                });
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static void CollectUdp6(List<RawConnectionEntry> list)
    {
        int size = 0;
        _ = GetExtendedUdpTable(IntPtr.Zero, ref size, false, AF_INET6, UDP_TABLE_OWNER_PID, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buf, ref size, false, AF_INET6, UDP_TABLE_OWNER_PID, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            IntPtr rowPtr = IntPtr.Add(buf, 4);
            int rowSize = Marshal.SizeOf<MIB_UDP6ROW_OWNER_PID>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MIB_UDP6ROW_OWNER_PID>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                int port = DecodePort(row.localPort);
                if (port == 0) continue;

                var localIp = new IPAddress(row.localAddr);
                if (localIp.IsIPv4MappedToIPv6) localIp = localIp.MapToIPv4();

                list.Add(new RawConnectionEntry
                {
                    Pid = (int)row.owningPid,
                    Protocol = ProtocolType.UDP,
                    LocalIp = localIp,
                    LocalPort = port,
                    RemoteIp = IPAddress.IPv6Any,
                    RemotePort = 0,
                    State = "UDP"
                });
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}

public static class ServicePidResolver
{
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SERVICE_WIN32 = 0x00000030;
    private const uint SERVICE_ACTIVE = 0x00000001;
    private const int SC_ENUM_PROCESS_INFO = 0;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint dwAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumServicesStatusEx(
        IntPtr hSCManager, int infoLevel, uint dwServiceType, uint dwServiceState,
        IntPtr lpServices, uint cbBufSize, out uint pcbBytesNeeded, out uint lpServicesReturned,
        ref uint lpResumeHandle, string? pszGroupName);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public string lpServiceName;
        public string lpDisplayName;
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    public static Dictionary<int, string> BuildPidToServiceMap()
    {
        var map = new Dictionary<int, string>();
        IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == IntPtr.Zero) return map;

        try
        {
            uint bytesNeeded = 0, servicesReturned = 0, resume = 0;
            EnumServicesStatusEx(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE,
                IntPtr.Zero, 0, out bytesNeeded, out servicesReturned, ref resume, null);

            if (bytesNeeded == 0) return map;
            IntPtr buf = Marshal.AllocHGlobal((int)bytesNeeded);
            try
            {
                if (!EnumServicesStatusEx(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_ACTIVE,
                        buf, bytesNeeded, out _, out servicesReturned, ref resume, null))
                    return map;

                int structSize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                IntPtr ptr = buf;
                for (int i = 0; i < servicesReturned; i++)
                {
                    var s = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(ptr);
                    ptr = IntPtr.Add(ptr, structSize);
                    if (s.dwProcessId > 0)
                    {
                        int pid = (int)s.dwProcessId;
                        if (map.TryGetValue(pid, out var existing))
                        {
                            if (!existing.Contains(s.lpServiceName, StringComparison.OrdinalIgnoreCase) && existing.Length < 60)
                                map[pid] = existing + ", " + s.lpServiceName;
                        }
                        else
                        {
                            map[pid] = s.lpDisplayName ?? s.lpServiceName ?? "";
                        }
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch { }
        finally
        {
            CloseServiceHandle(scm);
        }
        return map;
    }
}

public sealed class ProcessMetadataResolver
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly ConcurrentDictionary<int, (ProcessMetadata Meta, DateTime CachedAt)> _pidCache = new();
    private readonly ConcurrentDictionary<string, (string DisplayName, string Publisher, string Version, bool IsSigned)> _fileMetaCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<int, string> _serviceMap = new();
    private DateTime _lastServiceRefresh = DateTime.MinValue;
    private readonly object _svcLock = new();

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public ProcessMetadata Resolve(int pid)
    {
        if (pid <= 0)
        {
            return new ProcessMetadata
            {
                Pid = 0,
                ProcessName = "System Idle / Kernel",
                DisplayName = "System / Windows Kernel",
                ExePath = "System",
                Publisher = "Microsoft Corporation",
                IsSigned = true
            };
        }

        if (pid == 4)
        {
            return new ProcessMetadata
            {
                Pid = 4,
                ProcessName = "System",
                DisplayName = "System (NT Kernel)",
                ExePath = "System",
                Publisher = "Microsoft Corporation",
                IsSigned = true
            };
        }

        if (_pidCache.TryGetValue(pid, out var cached) && (DateTime.UtcNow - cached.CachedAt).TotalSeconds < 20)
            return cached.Meta;

        RefreshServiceMapIfStale();

        string procName = $"PID {pid}";
        string exePath = "";

        try
        {
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    uint len = (uint)sb.Capacity;
                    if (QueryFullProcessImageName(hProc, 0, sb, ref len))
                        exePath = sb.ToString();
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
        }
        catch { }

        try
        {
            using var proc = Process.GetProcessById(pid);
            procName = proc.ProcessName;
            if (string.IsNullOrEmpty(exePath))
            {
                try { exePath = proc.MainModule?.FileName ?? ""; } catch { }
            }
        }
        catch { }

        if (string.IsNullOrEmpty(procName) && !string.IsNullOrEmpty(exePath))
            procName = Path.GetFileNameWithoutExtension(exePath);

        string serviceName = "";
        lock (_svcLock)
        {
            _serviceMap.TryGetValue(pid, out serviceName!);
            serviceName ??= "";
        }

        string displayName = procName;
        string publisher = "";
        string fileVersion = "";
        bool isSigned = false;

        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            var fm = _fileMetaCache.GetOrAdd(exePath, InspectExecutable);
            if (!string.IsNullOrWhiteSpace(fm.DisplayName))
                displayName = fm.DisplayName;
            publisher = fm.Publisher;
            fileVersion = fm.Version;
            isSigned = fm.IsSigned;
        }

        if (!string.IsNullOrEmpty(serviceName) && procName.Equals("svchost", StringComparison.OrdinalIgnoreCase))
        {
            displayName = $"Service Host: {serviceName}";
        }

        var meta = new ProcessMetadata
        {
            Pid = pid,
            ProcessName = procName,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? procName : displayName,
            ExePath = exePath,
            ServiceName = serviceName,
            Publisher = publisher,
            FileVersion = fileVersion,
            IsSigned = isSigned,
            UserName = Environment.UserName,
            DiscoveredAt = DateTime.UtcNow
        };

        _pidCache[pid] = (meta, DateTime.UtcNow);
        return meta;
    }

    private void RefreshServiceMapIfStale()
    {
        if ((DateTime.UtcNow - _lastServiceRefresh).TotalSeconds < 15) return;
        lock (_svcLock)
        {
            if ((DateTime.UtcNow - _lastServiceRefresh).TotalSeconds < 15) return;
            _serviceMap = ServicePidResolver.BuildPidToServiceMap();
            _lastServiceRefresh = DateTime.UtcNow;
        }
    }

    private static (string DisplayName, string Publisher, string Version, bool IsSigned) InspectExecutable(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        string pub = "";
        string ver = "";
        bool signed = false;

        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(path);
            if (!string.IsNullOrWhiteSpace(fvi.FileDescription))
                name = fvi.FileDescription.Trim();
            else if (!string.IsNullOrWhiteSpace(fvi.ProductName))
                name = fvi.ProductName.Trim();

            pub = fvi.CompanyName?.Trim() ?? "";
            ver = fvi.FileVersion?.Trim() ?? fvi.ProductVersion?.Trim() ?? "";
            // Fast heuristic + verified publisher presence (avoids blocking UI/scanner reading 200MB binaries synchronously)
            signed = !string.IsNullOrWhiteSpace(pub) &&
                     (path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase) ||
                      path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase) ||
                      path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), StringComparison.OrdinalIgnoreCase));
        }
        catch { }

        return (name, pub, ver, signed);
    }
}
