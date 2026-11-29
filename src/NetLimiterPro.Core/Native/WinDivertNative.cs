using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using NetLimiterPro.Core.Models;

namespace NetLimiterPro.Core.Native;

/// <summary>
/// Exact ABI-verified P/Invoke bindings for WinDivert 2.2.2 (WinDivert.dll + WinDivert64.sys),
/// matching native/windivert/WinDivert-2.2.2-A/include/windivert.h.
/// </summary>
public static class WinDivertNative
{
    public const string DllName = "WinDivert.dll";

    public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    public enum Layer : uint
    {
        Network = 0,
        NetworkForward = 1,
        Flow = 2,
        Socket = 3,
        Reflect = 4
    }

    public enum Event : byte
    {
        NetworkPacket = 0,
        FlowEstablished = 1,
        FlowDeleted = 2,
        SocketBind = 3,
        SocketConnect = 4,
        SocketListen = 5,
        SocketAccept = 6,
        SocketClose = 7,
        ReflectOpen = 8,
        ReflectClose = 9
    }

    [Flags]
    public enum OpenFlags : ulong
    {
        None = 0,
        Sniff = 0x0001,
        Drop = 0x0002,
        RecvOnly = 0x0004,
        SendOnly = 0x0008,
        NoInstall = 0x0010,
        Fragments = 0x0020
    }

    public enum Param : uint
    {
        QueueLength = 0,
        QueueTime = 1,
        QueueSize = 2,
        VersionMajor = 3,
        VersionMinor = 4
    }

    public enum ShutdownHow : uint
    {
        Recv = 0x1,
        Send = 0x2,
        Both = 0x3
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDIVERT_DATA_NETWORK
    {
        public uint IfIdx;
        public uint SubIfIdx;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WINDIVERT_DATA_FLOW
    {
        public ulong EndpointId;
        public ulong ParentEndpointId;
        public uint ProcessId;
        public fixed uint LocalAddr[4];
        public fixed uint RemoteAddr[4];
        public ushort LocalPort;
        public ushort RemotePort;
        public byte Protocol;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct WINDIVERT_DATA_SOCKET
    {
        public ulong EndpointId;
        public ulong ParentEndpointId;
        public uint ProcessId;
        public fixed uint LocalAddr[4];
        public fixed uint RemoteAddr[4];
        public ushort LocalPort;
        public ushort RemotePort;
        public byte Protocol;
    }

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    public unsafe struct WINDIVERT_ADDRESS
    {
        [FieldOffset(0)] public long Timestamp;
        [FieldOffset(8)] public uint Bitfield;
        [FieldOffset(12)] public uint Reserved2;
        [FieldOffset(16)] public WINDIVERT_DATA_NETWORK Network;
        [FieldOffset(16)] public WINDIVERT_DATA_FLOW Flow;
        [FieldOffset(16)] public WINDIVERT_DATA_SOCKET Socket;
        [FieldOffset(16)] public fixed byte Reserved3[64];

        public readonly Layer Layer => (Layer)(Bitfield & 0xFF);
        public readonly Event Event => (Event)((Bitfield >> 8) & 0xFF);
        public readonly bool Sniffed => ((Bitfield >> 16) & 1) != 0;
        public readonly bool Outbound => ((Bitfield >> 17) & 1) != 0;
        public readonly bool Loopback => ((Bitfield >> 18) & 1) != 0;
        public readonly bool Impostor => ((Bitfield >> 19) & 1) != 0;
        public readonly bool IPv6 => ((Bitfield >> 20) & 1) != 0;
        public readonly bool IPChecksum => ((Bitfield >> 21) & 1) != 0;
        public readonly bool TCPChecksum => ((Bitfield >> 22) & 1) != 0;
        public readonly bool UDPChecksum => ((Bitfield >> 23) & 1) != 0;
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern IntPtr WinDivertOpen(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        Layer layer,
        short priority,
        OpenFlags flags);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool WinDivertRecv(
        IntPtr handle,
        byte* pPacket,
        uint packetLen,
        out uint pRecvLen,
        out WINDIVERT_ADDRESS pAddr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool WinDivertSend(
        IntPtr handle,
        byte* pPacket,
        uint packetLen,
        out uint pSendLen,
        ref WINDIVERT_ADDRESS pAddr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertShutdown(IntPtr handle, ShutdownHow how);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertClose(IntPtr handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertSetParam(IntPtr handle, Param param, ulong value);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertGetParam(IntPtr handle, Param param, out ulong pValue);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern unsafe void WinDivertHelperHtonIPv6Address(uint* inAddr, uint* outAddr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool WinDivertHelperCalcChecksums(
        byte* pPacket, uint packetLen, ref WINDIVERT_ADDRESS pAddr, ulong flags);

    public static bool IsDriverAvailable()
    {
        string baseDir = AppContext.BaseDirectory;
        return File.Exists(Path.Combine(baseDir, "WinDivert.dll")) &&
               File.Exists(Path.Combine(baseDir, "WinDivert64.sys"));
    }

    public static unsafe IPAddress DecodeFlowAddress(uint* hostOrderWords, bool isIpv6)
    {
        uint* netWords = stackalloc uint[4];
        WinDivertHelperHtonIPv6Address(hostOrderWords, netWords);
        ReadOnlySpan<byte> bytes = new(netWords, 16);
        var ip = new IPAddress(bytes);
        if (ip.IsIPv4MappedToIPv6)
            return ip.MapToIPv4();
        return ip;
    }

    public readonly struct ParsedPacketHeader
    {
        public bool Valid { get; init; }
        public bool IsIpv6 { get; init; }
        public IPAddress SrcIp { get; init; }
        public IPAddress DstIp { get; init; }
        public ProtocolType Protocol { get; init; }
        public int SrcPort { get; init; }
        public int DstPort { get; init; }
        public bool IsTcpSynOnly { get; init; }
        public int PayloadOffset { get; init; }
    }

    public static ParsedPacketHeader ParsePacketHeaders(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 20) return default;
        int version = packet[0] >> 4;

        if (version == 4)
        {
            int ihl = (packet[0] & 0x0F) * 4;
            if (ihl < 20 || packet.Length < ihl) return default;

            byte protoByte = packet[9];
            var srcIp = new IPAddress(packet.Slice(12, 4));
            var dstIp = new IPAddress(packet.Slice(16, 4));

            return ParseTransport(packet[ihl..], ihl, false, srcIp, dstIp, protoByte);
        }
        else if (version == 6)
        {
            if (packet.Length < 40) return default;
            byte nextHdr = packet[6];
            var srcIp = new IPAddress(packet.Slice(8, 16));
            var dstIp = new IPAddress(packet.Slice(24, 16));

            // Walk standard IPv6 extension headers (Hop-by-Hop=0, Routing=43, Fragment=44, DestOpts=60)
            int offset = 40;
            int guard = 0;
            while (guard++ < 6 && offset < packet.Length)
            {
                if (nextHdr is 0 or 43 or 60)
                {
                    if (offset + 2 > packet.Length) break;
                    byte nh = packet[offset];
                    int extLen = (packet[offset + 1] + 1) * 8;
                    if (offset + extLen > packet.Length) break;
                    nextHdr = nh;
                    offset += extLen;
                }
                else if (nextHdr == 44) // Fragment header (fixed 8 bytes)
                {
                    if (offset + 8 > packet.Length) break;
                    nextHdr = packet[offset];
                    offset += 8;
                }
                else
                {
                    break;
                }
            }

            if (offset > packet.Length) return default;
            return ParseTransport(packet[offset..], offset, true, srcIp, dstIp, nextHdr);
        }

        return default;
    }

    private static ParsedPacketHeader ParseTransport(ReadOnlySpan<byte> transport, int transportOffset, bool isV6, IPAddress srcIp, IPAddress dstIp, byte protoByte)
    {
        var proto = protoByte switch
        {
            6 => ProtocolType.TCP,
            17 => ProtocolType.UDP,
            1 => ProtocolType.ICMP,
            58 => ProtocolType.ICMPv6,
            _ => ProtocolType.Other
        };

        int srcPort = 0;
        int dstPort = 0;
        bool isSynOnly = false;
        int payloadOffset = transportOffset;

        if (proto == ProtocolType.TCP && transport.Length >= 20)
        {
            srcPort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(0, 2));
            dstPort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(2, 2));
            int tcpHdrLen = ((transport[12] >> 4) & 0x0F) * 4;
            if (tcpHdrLen >= 20) payloadOffset = transportOffset + tcpHdrLen;
            byte flags = transport[13];
            isSynOnly = (flags & 0x02) != 0 && (flags & 0x10) == 0;
        }
        else if (proto == ProtocolType.UDP && transport.Length >= 8)
        {
            srcPort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(0, 2));
            dstPort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(2, 2));
            payloadOffset = transportOffset + 8;
        }

        return new ParsedPacketHeader
        {
            Valid = true,
            IsIpv6 = isV6,
            SrcIp = srcIp,
            DstIp = dstIp,
            Protocol = proto,
            SrcPort = srcPort,
            DstPort = dstPort,
            IsTcpSynOnly = isSynOnly,
            PayloadOffset = payloadOffset
        };
    }

    /// <summary>
    /// Extracts real website domain name from plaintext TLS ClientHello SNI (HTTPS) or HTTP Host header.
    /// Zero-impact fast path: returns null immediately if packet is not a ClientHello or HTTP request.
    /// </summary>
    public static string? TryExtractServerHostname(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16) return null;

        // 1. TLS Record: ContentType=0x16 (Handshake), Major=0x03, HandshakeType=0x01 (ClientHello)
        if (payload[0] == 0x16 && payload[1] == 0x03 && payload.Length > 43 && payload[5] == 0x01)
        {
            try
            {
                int pos = 5 + 4 + 2 + 32; // record(5) + handshake hdr(4) + client version(2) + random(32)
                if (pos >= payload.Length) return null;

                // Skip Session ID
                int sessLen = payload[pos];
                pos += 1 + sessLen;
                if (pos + 2 > payload.Length) return null;

                // Skip Cipher Suites
                int cipherLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos, 2));
                pos += 2 + cipherLen;
                if (pos + 1 > payload.Length) return null;

                // Skip Compression Methods
                int compLen = payload[pos];
                pos += 1 + compLen;
                if (pos + 2 > payload.Length) return null;

                // Walk TLS Extensions
                int extTotalLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos, 2));
                pos += 2;
                int extEnd = Math.Min(payload.Length, pos + extTotalLen);

                while (pos + 4 <= extEnd)
                {
                    ushort extType = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos, 2));
                    ushort extLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(pos + 2, 2));
                    pos += 4;
                    if (pos + extLen > extEnd) break;

                    if (extType == 0x0000 && extLen >= 5) // server_name (SNI)
                    {
                        int sniPos = pos + 2; // skip server_name_list length
                        if (sniPos + 3 <= pos + extLen && payload[sniPos] == 0x00) // host_name type
                        {
                            int nameLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(sniPos + 1, 2));
                            if (nameLen > 0 && nameLen <= 253 && sniPos + 3 + nameLen <= pos + extLen)
                            {
                                string host = System.Text.Encoding.ASCII.GetString(payload.Slice(sniPos + 3, nameLen));
                                return NormalizeDomainName(host);
                            }
                        }
                    }
                    pos += extLen;
                }
            }
            catch { }
            return null;
        }

        // 2. Plain HTTP request ("GET ", "POST", "HEAD", "PUT ", "CONN") -> parse "Host:" header
        if (payload[0] is (byte)'G' or (byte)'P' or (byte)'H' or (byte)'D' or (byte)'C' or (byte)'O')
        {
            int scanLen = Math.Min(payload.Length, 512);
            string head = System.Text.Encoding.ASCII.GetString(payload[..scanLen]);
            int idx = head.IndexOf("\r\nHost:", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int start = idx + 7;
                int end = head.IndexOf('\r', start);
                if (end < 0) end = head.Length;
                string host = head[start..end].Trim();
                int colon = host.IndexOf(':');
                if (colon > 0) host = host[..colon];
                return NormalizeDomainName(host);
            }
        }

        return null;
    }

    public static string? NormalizeDomainName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().TrimEnd('.').ToLowerInvariant();
        if (s.Length < 3 || s.Length > 253) return null;
        foreach (char c in s)
        {
            if (!(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == ':'))
                return null;
        }
        return s;
    }
}
