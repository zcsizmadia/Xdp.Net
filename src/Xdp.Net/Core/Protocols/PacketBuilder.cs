using System;
using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xdp.Net.Core.Xsk;

namespace Xdp.Net.Core.Protocols;

/// <summary>
/// Provides helpers for reading and writing complete Ethernet/IP/UDP/TCP frames
/// into and out of raw AF_XDP UMEM buffers.
///
/// All methods are zero-allocation and operate directly on <see cref="Span{T}"/>
/// slices of the caller-supplied buffer.
/// </summary>
public static class PacketBuilder
{
    // ── Read ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Try to parse an Ethernet + IPv4 + UDP frame from a raw byte span.
    /// Returns <c>false</c> if the span is too short or contains wrong protocol fields.
    /// </summary>
    public static bool TryReadUdp(
        ReadOnlySpan<byte> frame,
        out EthernetHeader eth,
        out IPv4Header     ip,
        out UdpHeader      udp,
        out ReadOnlySpan<byte> payload)
    {
        eth     = default;
        ip      = default;
        udp     = default;
        payload = default;

        if (frame.Length < EthernetHeader.Size + IPv4Header.Size + UdpHeader.Size)
            return false;

        eth = MemoryMarshal.Read<EthernetHeader>(frame);
        if (eth.EtherType != EthernetHeader.EtherTypes.IPv4)
            return false;

        int ipOff = EthernetHeader.Size;
        ip = MemoryMarshal.Read<IPv4Header>(frame.Slice(ipOff));
        if (ip.Version != 4 || ip.Protocol != IPv4Header.Protocols.UDP)
            return false;

        int udpOff = ipOff + ip.IHL;
        if (frame.Length < udpOff + UdpHeader.Size)
            return false;

        udp = MemoryMarshal.Read<UdpHeader>(frame.Slice(udpOff));

        int payloadOff = udpOff + UdpHeader.Size;
        int payloadLen = udp.Length - UdpHeader.Size;
        if (payloadLen < 0 || frame.Length < payloadOff + payloadLen)
            return false;

        payload = frame.Slice(payloadOff, payloadLen);
        return true;
    }

    /// <summary>
    /// Try to parse an Ethernet + IPv4 + TCP frame.
    /// </summary>
    public static bool TryReadTcp(
        ReadOnlySpan<byte> frame,
        out EthernetHeader eth,
        out IPv4Header     ip,
        out TcpHeader      tcp,
        out ReadOnlySpan<byte> payload)
    {
        return TryReadTcp(frame, out eth, out ip, out tcp, out _, out payload);
    }

    /// <summary>
    /// Try to parse an Ethernet + IPv4 + TCP frame, exposing the TCP options span.
    /// </summary>
    public static bool TryReadTcp(
        ReadOnlySpan<byte> frame,
        out EthernetHeader eth,
        out IPv4Header     ip,
        out TcpHeader      tcp,
        out ReadOnlySpan<byte> options,
        out ReadOnlySpan<byte> payload)
    {
        eth     = default;
        ip      = default;
        tcp     = default;
        options = default;
        payload = default;

        if (frame.Length < EthernetHeader.Size + IPv4Header.Size + TcpHeader.MinSize)
            return false;

        eth = MemoryMarshal.Read<EthernetHeader>(frame);
        if (eth.EtherType != EthernetHeader.EtherTypes.IPv4)
            return false;

        int ipOff = EthernetHeader.Size;
        ip = MemoryMarshal.Read<IPv4Header>(frame.Slice(ipOff));
        if (ip.Version != 4 || ip.Protocol != IPv4Header.Protocols.TCP)
            return false;

        int tcpOff = ipOff + ip.IHL;
        if (frame.Length < tcpOff + TcpHeader.MinSize)
            return false;

        tcp = MemoryMarshal.Read<TcpHeader>(frame.Slice(tcpOff));

        int hdrLen = tcp.HeaderLength;
        if (hdrLen < TcpHeader.MinSize) return false;

        int optionsLen = hdrLen - TcpHeader.MinSize;
        int optionsOff = tcpOff + TcpHeader.MinSize;
        if (optionsLen > 0 && frame.Length >= optionsOff + optionsLen)
            options = frame.Slice(optionsOff, optionsLen);

        int payloadOff = tcpOff + hdrLen;
        int ipEnd      = ipOff + ip.TotalLength;
        int payloadLen = ipEnd - payloadOff;
        if (payloadLen < 0 || frame.Length < payloadOff)
            return false;

        payload = frame.Slice(payloadOff, Math.Min(payloadLen, frame.Length - payloadOff));
        return true;
    }

    /// <summary>
    /// Try to parse an ARP packet from a raw Ethernet frame.
    /// </summary>
    public static bool TryReadArp(ReadOnlySpan<byte> frame, out EthernetHeader eth, out ArpPacket arp)
    {
        eth = default;
        arp = default;

        if (frame.Length < EthernetHeader.Size + ArpPacket.Size)
            return false;

        eth = MemoryMarshal.Read<EthernetHeader>(frame);
        if (eth.EtherType != EthernetHeader.EtherTypes.ARP)
            return false;

        arp = MemoryMarshal.Read<ArpPacket>(frame.Slice(EthernetHeader.Size));
        return true;
    }

    // ── Write ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Write a complete Ethernet + IPv4 + UDP frame into <paramref name="dest"/>.
    /// Returns the total frame length in bytes.
    /// </summary>
    public static int WriteUdp(
        Span<byte> dest,
        in Mac48 srcMac, in Mac48 dstMac,
        uint srcIp, uint dstIp,
        ushort srcPort, ushort dstPort,
        ReadOnlySpan<byte> payload,
        ushort ipId = 0)
    {
        int totalLen = EthernetHeader.Size + IPv4Header.Size + UdpHeader.Size + payload.Length;
        if (dest.Length < totalLen)
            ThrowTooSmall(dest.Length, totalLen);

        // Ethernet header
        var eth = new EthernetHeader { Destination = dstMac, Source = srcMac };
        eth.EtherType = EthernetHeader.EtherTypes.IPv4;
        MemoryMarshal.Write(dest, eth);

        // IPv4 header
        int ipPayloadLen = IPv4Header.Size + UdpHeader.Size + payload.Length;
        // wait — TotalLength counts from ip header onwards
        var ip = IPv4Header.Create(IPv4Header.Protocols.UDP, srcIp, dstIp,
                                   UdpHeader.Size + payload.Length, ipId);
        int ipOff = EthernetHeader.Size;
        MemoryMarshal.Write(dest.Slice(ipOff), ip);

        // UDP header
        int udpOff = ipOff + IPv4Header.Size;
        var udp = UdpHeader.Create(srcPort, dstPort, payload.Length);
        MemoryMarshal.Write(dest.Slice(udpOff), udp);

        // Payload
        int payOff = udpOff + UdpHeader.Size;
        payload.CopyTo(dest.Slice(payOff));

        // Back-fill checksums (read back the written structs with correct lengths)
        ref IPv4Header ipRef  = ref MemoryMarshal.AsRef<IPv4Header>(dest.Slice(ipOff, IPv4Header.Size));
        ref UdpHeader  udpRef = ref MemoryMarshal.AsRef<UdpHeader>(dest.Slice(udpOff, UdpHeader.Size));
        ipRef.FillChecksum();
        udpRef.FillChecksum(ipRef, payload);

        return totalLen;
    }

    /// <summary>
    /// Write a complete Ethernet + IPv4 + TCP frame into <paramref name="dest"/>.
    /// Returns the total frame length in bytes.
    /// </summary>
    public static int WriteTcp(
        Span<byte> dest,
        in Mac48 srcMac, in Mac48 dstMac,
        uint srcIp, uint dstIp,
        ushort srcPort, ushort dstPort,
        uint seqNum, uint ackNum,
        TcpFlags flags, ushort windowSize,
        ReadOnlySpan<byte> payload,
        ushort ipId = 0)
        => WriteTcp(dest, srcMac, dstMac, srcIp, dstIp, srcPort, dstPort,
            seqNum, ackNum, flags, windowSize,
            ReadOnlySpan<byte>.Empty, payload, ipId);

    /// <summary>
    /// Write a complete Ethernet + IPv4 + TCP frame including TCP options.
    /// <paramref name="options"/> length must be a multiple of 4 and at most 40 bytes.
    /// </summary>
    public static int WriteTcp(
        Span<byte> dest,
        in Mac48 srcMac, in Mac48 dstMac,
        uint srcIp, uint dstIp,
        ushort srcPort, ushort dstPort,
        uint seqNum, uint ackNum,
        TcpFlags flags, ushort windowSize,
        ReadOnlySpan<byte> options,
        ReadOnlySpan<byte> payload,
        ushort ipId = 0)
    {
        if ((options.Length & 3) != 0 || options.Length > 40)
            throw new ArgumentException("TCP options length must be a multiple of 4 and ≤ 40.", nameof(options));

        int tcpHdrLen = TcpHeader.MinSize + options.Length;
        int totalLen = EthernetHeader.Size + IPv4Header.Size + tcpHdrLen + payload.Length;
        if (dest.Length < totalLen)
            ThrowTooSmall(dest.Length, totalLen);

        var eth = new EthernetHeader { Destination = dstMac, Source = srcMac };
        eth.EtherType = EthernetHeader.EtherTypes.IPv4;
        MemoryMarshal.Write(dest, eth);

        int ipOff  = EthernetHeader.Size;
        var ip = IPv4Header.Create(IPv4Header.Protocols.TCP, srcIp, dstIp,
                                   tcpHdrLen + payload.Length, ipId);
        MemoryMarshal.Write(dest.Slice(ipOff), ip);

        int tcpOff = ipOff + IPv4Header.Size;
        var tcp = TcpHeader.Create(srcPort, dstPort, seqNum, ackNum, flags, windowSize);
        // Set data offset = tcpHdrLen / 4 in the high nibble of DataOffsetReserved.
        tcp.DataOffsetReserved = (byte)((tcpHdrLen / 4) << 4);
        MemoryMarshal.Write(dest.Slice(tcpOff), tcp);

        if (!options.IsEmpty)
            options.CopyTo(dest.Slice(tcpOff + TcpHeader.MinSize, options.Length));

        int payOff = tcpOff + tcpHdrLen;
        payload.CopyTo(dest.Slice(payOff));

        ref IPv4Header ipRef  = ref MemoryMarshal.AsRef<IPv4Header>(dest.Slice(ipOff, IPv4Header.Size));
        ref TcpHeader  tcpRef = ref MemoryMarshal.AsRef<TcpHeader>(dest.Slice(tcpOff, TcpHeader.MinSize));
        ipRef.FillChecksum();
        // Checksum spans header + options + payload — use combined buffer
        ReadOnlySpan<byte> tcpAndPayload = dest.Slice(tcpOff, tcpHdrLen + payload.Length);
        tcpRef.ChecksumBE = 0;
        tcpRef.ChecksumBE = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(
            Checksum.TcpOverIPv4Combined(ipRef, tcpAndPayload));

        return totalLen;
    }

    /// <summary>
    /// Write an ARP reply frame into <paramref name="dest"/>.
    /// </summary>
    public static int WriteArpReply(
        Span<byte> dest,
        in Mac48 senderMac, uint senderIp,
        in Mac48 targetMac, uint targetIp)
    {
        int totalLen = EthernetHeader.Size + ArpPacket.Size;
        if (dest.Length < totalLen)
            ThrowTooSmall(dest.Length, totalLen);

        var eth = new EthernetHeader { Destination = targetMac, Source = senderMac };
        eth.EtherType = EthernetHeader.EtherTypes.ARP;
        MemoryMarshal.Write(dest, eth);

        var arp = new ArpPacket();
        arp.HType     = 1;
        arp.PType     = EthernetHeader.EtherTypes.IPv4;
        arp.HLen      = 6;
        arp.PLen      = 4;
        arp.Oper      = ArpPacket.OperReply;
        arp.SenderMac = senderMac;
        arp.SenderIp  = senderIp;
        arp.TargetMac = targetMac;
        arp.TargetIp  = targetIp;
        MemoryMarshal.Write(dest.Slice(EthernetHeader.Size), arp);

        return totalLen;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTooSmall(int actual, int required)
        => throw new ArgumentException(
            $"Destination buffer too small: need {required} bytes, have {actual}.");
}
