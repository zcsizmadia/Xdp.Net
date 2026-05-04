using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Xdp.Net.Core.Protocols;

/// <summary>
/// Internet checksum (RFC 1071) and protocol-specific pseudo-header checksums.
/// All methods are allocation-free and inlineable.
/// </summary>
public static class Checksum
{
    /// <summary>
    /// One's complement Internet checksum (RFC 1071) over arbitrary data.
    /// Pass the IP header with <c>Checksum = 0</c> to compute; pass the received
    /// header as-is to verify (result should be 0 if valid).
    /// </summary>
    public static ushort Internet(ReadOnlySpan<byte> data)
    {
        ulong sum = 0;
        int i = 0;
        int len = data.Length;

        // Process 8 bytes at a time to exploit 64-bit arithmetic
        while (i + 8 <= len)
        {
            sum += BinaryPrimitives.ReadUInt64BigEndian(data.Slice(i, 8));
            i += 8;
        }

        // Fold any carry from the 64→32-bit reduction later; handle trailing bytes
        if (i + 4 <= len) { sum += BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4)); i += 4; }
        if (i + 2 <= len) { sum += BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2)); i += 2; }
        if (i < len)      { sum += (ulong)data[i] << 8; }

        // Fold to 16 bits
        while (sum >> 16 != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);

        return (ushort)~sum;
    }

    /// <summary>
    /// UDP checksum over the IPv4 pseudo-header + UDP header + payload (RFC 768).
    /// </summary>
    public static ushort UdpOverIPv4(in IPv4Header ip, in UdpHeader udp,
                                     ReadOnlySpan<byte> payload)
    {
        // Pseudo-header: src IP (4) + dst IP (4) + zero (1) + proto (1) + UDP length (2) = 12 bytes
        Span<byte> pseudo = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(pseudo,        ip.SrcAddr);
        BinaryPrimitives.WriteUInt32BigEndian(pseudo.Slice(4), ip.DstAddr);
        pseudo[8]  = 0;
        pseudo[9]  = IPv4Header.Protocols.UDP;
        BinaryPrimitives.WriteUInt16BigEndian(pseudo.Slice(10), udp.Length);

        ulong sum = SumBytes(pseudo)
                  + SumBytes(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in udp), 1)))
                  + SumBytes(payload);

        // fold
        while (sum >> 16 != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);

        ushort result = (ushort)~sum;
        // For UDP, a computed checksum of 0 must be sent as 0xFFFF
        return result == 0 ? (ushort)0xFFFF : result;
    }

    /// <summary>
    /// TCP checksum over the IPv4 pseudo-header + TCP header + payload (RFC 793).
    /// </summary>
    public static ushort TcpOverIPv4(in IPv4Header ip, in TcpHeader tcp,
                                     ReadOnlySpan<byte> payload)
    {
        ushort tcpLength = (ushort)(TcpHeader.MinSize + payload.Length);

        Span<byte> pseudo = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(pseudo,          ip.SrcAddr);
        BinaryPrimitives.WriteUInt32BigEndian(pseudo.Slice(4), ip.DstAddr);
        pseudo[8]  = 0;
        pseudo[9]  = IPv4Header.Protocols.TCP;
        BinaryPrimitives.WriteUInt16BigEndian(pseudo.Slice(10), tcpLength);

        ulong sum = SumBytes(pseudo)
                  + SumBytes(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in tcp), 1)))
                  + SumBytes(payload);

        while (sum >> 16 != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);

        return (ushort)~sum;
    }

    /// <summary>
    /// TCP checksum over the IPv4 pseudo-header + a combined buffer that already contains
    /// the TCP header (with its checksum field zeroed) followed by the payload.
    /// Use this when the TCP header is variable-length (contains options).
    /// </summary>
    public static ushort TcpOverIPv4Combined(in IPv4Header ip, ReadOnlySpan<byte> tcpAndPayload)
    {
        ushort tcpLength = (ushort)tcpAndPayload.Length;

        Span<byte> pseudo = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(pseudo,          ip.SrcAddr);
        BinaryPrimitives.WriteUInt32BigEndian(pseudo.Slice(4), ip.DstAddr);
        pseudo[8]  = 0;
        pseudo[9]  = IPv4Header.Protocols.TCP;
        BinaryPrimitives.WriteUInt16BigEndian(pseudo.Slice(10), tcpLength);

        ulong sum = SumBytes(pseudo) + SumBytes(tcpAndPayload);

        while (sum >> 16 != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);

        return (ushort)~sum;
    }

    private static ulong SumBytes(ReadOnlySpan<byte> data)
    {
        ulong sum = 0;
        int i = 0;
        while (i + 2 <= data.Length)
        {
            sum += BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2));
            i += 2;
        }
        if (i < data.Length)
            sum += (ulong)data[i] << 8;
        return sum;
    }
}
