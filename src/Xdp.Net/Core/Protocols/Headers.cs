using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Xdp.Net.Core.Protocols;

/// <summary>
/// Ethernet II frame header (14 bytes).
/// All fields are stored in network byte order (big-endian).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 14)]
public struct EthernetHeader
{
    /// <summary>Destination MAC address (6 bytes).</summary>
    public Mac48 Destination;
    /// <summary>Source MAC address (6 bytes).</summary>
    public Mac48 Source;
    /// <summary>EtherType in network byte order (e.g. 0x0800 = IPv4, 0x0806 = ARP).</summary>
    public ushort EtherTypeBE;

    public const int Size = 14;

    /// <summary>EtherType in host byte order.</summary>
    public ushort EtherType
    {
        get => BinaryPrimitives.ReverseEndianness(EtherTypeBE);
        set => EtherTypeBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public static class EtherTypes
    {
        public const ushort IPv4 = 0x0800;
        public const ushort ARP  = 0x0806;
        public const ushort IPv6 = 0x86DD;
    }
}

/// <summary>
/// A 6-byte MAC address stored as a fixed-size inline struct.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 6)]
public unsafe struct Mac48
{
    public fixed byte Bytes[6];

    public Mac48(ReadOnlySpan<byte> src)
    {
        fixed (byte* dst = Bytes)
            src.Slice(0, 6).CopyTo(new Span<byte>(dst, 6));
    }

    public Mac48(byte b0, byte b1, byte b2, byte b3, byte b4, byte b5)
    {
        Bytes[0] = b0; Bytes[1] = b1; Bytes[2] = b2;
        Bytes[3] = b3; Bytes[4] = b4; Bytes[5] = b5;
    }

    public static readonly Mac48 Broadcast = new(0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF);

    public void CopyTo(Span<byte> dest)
    {
        fixed (byte* src = Bytes)
            new ReadOnlySpan<byte>(src, 6).CopyTo(dest);
    }

    public override string ToString()
    {
        fixed (byte* b = Bytes)
            return $"{b[0]:X2}:{b[1]:X2}:{b[2]:X2}:{b[3]:X2}:{b[4]:X2}:{b[5]:X2}";
    }
}

/// <summary>
/// IPv4 header (20 bytes minimum, no options).
/// All multi-byte fields are stored in network byte order.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 20)]
public struct IPv4Header
{
    /// <summary>Version (4) and IHL (5 for no-options) packed into one byte.</summary>
    public byte VersionIHL;
    public byte DSCP_ECN;
    public ushort TotalLengthBE;
    public ushort IdentificationBE;
    public ushort FlagsFragOffBE;
    public byte TTL;
    public byte Protocol;
    public ushort ChecksumBE;
    public uint SrcAddrBE;
    public uint DstAddrBE;

    public const int Size = 20;

    public static class Protocols
    {
        public const byte ICMP = 1;
        public const byte TCP  = 6;
        public const byte UDP  = 17;
    }

    public int Version    => (VersionIHL >> 4) & 0xF;
    public int IHL        => (VersionIHL & 0xF) * 4;  // header length in bytes

    public ushort TotalLength
    {
        get => BinaryPrimitives.ReverseEndianness(TotalLengthBE);
        set => TotalLengthBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public ushort Identification
    {
        get => BinaryPrimitives.ReverseEndianness(IdentificationBE);
        set => IdentificationBE = BinaryPrimitives.ReverseEndianness(value);
    }

    /// <summary>Source IP in host byte order (use <see cref="System.Net.IPAddress"/>).</summary>
    public uint SrcAddr
    {
        get => BinaryPrimitives.ReverseEndianness(SrcAddrBE);
        set => SrcAddrBE = BinaryPrimitives.ReverseEndianness(value);
    }

    /// <summary>Destination IP in host byte order.</summary>
    public uint DstAddr
    {
        get => BinaryPrimitives.ReverseEndianness(DstAddrBE);
        set => DstAddrBE = BinaryPrimitives.ReverseEndianness(value);
    }

    /// <summary>Fill in all standard fields for an outbound IPv4 packet.</summary>
    public static IPv4Header Create(byte protocol, uint srcIp, uint dstIp,
                                    int payloadLength, ushort id = 0)
    {
        var h = new IPv4Header
        {
            VersionIHL        = 0x45,   // version=4, IHL=5
            DSCP_ECN          = 0,
            IdentificationBE  = BinaryPrimitives.ReverseEndianness(id),
            FlagsFragOffBE    = BinaryPrimitives.ReverseEndianness((ushort)0x4000), // DF bit
            TTL               = 64,
            Protocol          = protocol,
            ChecksumBE        = 0,
            SrcAddrBE         = BinaryPrimitives.ReverseEndianness(srcIp),
            DstAddrBE         = BinaryPrimitives.ReverseEndianness(dstIp)
        };
        h.TotalLength = (ushort)(Size + payloadLength);
        return h;
    }

    /// <summary>Compute and store the one's complement checksum over the IP header.</summary>
    public void FillChecksum()
    {
        ChecksumBE = 0;
        ChecksumBE = BinaryPrimitives.ReverseEndianness(Checksum.Internet(
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref this, 1))));
    }

    /// <summary>Verify the IP header checksum.</summary>
    public bool IsChecksumValid()
    {
        return Checksum.Internet(
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref this, 1))) == 0;
    }
}

/// <summary>
/// UDP header (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 8)]
public struct UdpHeader
{
    public ushort SrcPortBE;
    public ushort DstPortBE;
    public ushort LengthBE;
    public ushort ChecksumBE;

    public const int Size = 8;

    public ushort SrcPort
    {
        get => BinaryPrimitives.ReverseEndianness(SrcPortBE);
        set => SrcPortBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public ushort DstPort
    {
        get => BinaryPrimitives.ReverseEndianness(DstPortBE);
        set => DstPortBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public ushort Length
    {
        get => BinaryPrimitives.ReverseEndianness(LengthBE);
        set => LengthBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public static UdpHeader Create(ushort srcPort, ushort dstPort, int payloadLength)
    {
        return new UdpHeader
        {
            SrcPortBE  = BinaryPrimitives.ReverseEndianness(srcPort),
            DstPortBE  = BinaryPrimitives.ReverseEndianness(dstPort),
            LengthBE   = BinaryPrimitives.ReverseEndianness((ushort)(Size + payloadLength)),
            ChecksumBE = 0  // optional for IPv4; fill via FillChecksum if required
        };
    }

    /// <summary>Compute UDP checksum using the IPv4 pseudo-header.</summary>
    public void FillChecksum(in IPv4Header ip, ReadOnlySpan<byte> payload)
    {
        ChecksumBE = 0;
        ChecksumBE = BinaryPrimitives.ReverseEndianness(Checksum.UdpOverIPv4(ip, this, payload));
    }
}

/// <summary>
/// TCP header (20 bytes, no options).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 20)]
public struct TcpHeader
{
    public ushort SrcPortBE;
    public ushort DstPortBE;
    public uint   SeqNumBE;
    public uint   AckNumBE;
    public byte   DataOffsetReserved;  // high nibble = data offset (×4 = header bytes)
    public TcpFlags Flags;
    public ushort WindowSizeBE;
    public ushort ChecksumBE;
    public ushort UrgentPtrBE;

    public const int MinSize = 20;

    public ushort SrcPort
    {
        get => BinaryPrimitives.ReverseEndianness(SrcPortBE);
        set => SrcPortBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public ushort DstPort
    {
        get => BinaryPrimitives.ReverseEndianness(DstPortBE);
        set => DstPortBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public uint SeqNum
    {
        get => BinaryPrimitives.ReverseEndianness(SeqNumBE);
        set => SeqNumBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public uint AckNum
    {
        get => BinaryPrimitives.ReverseEndianness(AckNumBE);
        set => AckNumBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public int HeaderLength => (DataOffsetReserved >> 4) * 4;

    public ushort WindowSize
    {
        get => BinaryPrimitives.ReverseEndianness(WindowSizeBE);
        set => WindowSizeBE = BinaryPrimitives.ReverseEndianness(value);
    }

    public static TcpHeader Create(ushort srcPort, ushort dstPort,
                                   uint seqNum, uint ackNum,
                                   TcpFlags flags, ushort windowSize)
    {
        return new TcpHeader
        {
            SrcPortBE          = BinaryPrimitives.ReverseEndianness(srcPort),
            DstPortBE          = BinaryPrimitives.ReverseEndianness(dstPort),
            SeqNumBE           = BinaryPrimitives.ReverseEndianness(seqNum),
            AckNumBE           = BinaryPrimitives.ReverseEndianness(ackNum),
            DataOffsetReserved = 0x50,   // 5 × 4 = 20 bytes, no options
            Flags              = flags,
            WindowSizeBE       = BinaryPrimitives.ReverseEndianness(windowSize),
            ChecksumBE         = 0,
            UrgentPtrBE        = 0
        };
    }

    public void FillChecksum(in IPv4Header ip, ReadOnlySpan<byte> payload)
    {
        ChecksumBE = 0;
        ChecksumBE = BinaryPrimitives.ReverseEndianness(Checksum.TcpOverIPv4(ip, this, payload));
    }
}

/// <summary>TCP control flag bits.</summary>
[Flags]
public enum TcpFlags : byte
{
    None = 0,
    FIN  = 0x01,
    SYN  = 0x02,
    RST  = 0x04,
    PSH  = 0x08,
    ACK  = 0x10,
    URG  = 0x20,
    ECE  = 0x40,
    CWR  = 0x80
}

/// <summary>
/// ARP packet (28 bytes for IPv4 over Ethernet).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 28)]
public unsafe struct ArpPacket
{
    public ushort HTypeBE;    // 1 = Ethernet
    public ushort PTypeBE;    // 0x0800 = IPv4
    public byte   HLen;       // 6 (MAC)
    public byte   PLen;       // 4 (IPv4)
    public ushort OperBE;     // 1 = request, 2 = reply
    public Mac48  SenderMac;
    public uint   SenderIpBE;
    public Mac48  TargetMac;
    public uint   TargetIpBE;

    public const int Size = 28;

    public ushort HType  { get => BinaryPrimitives.ReverseEndianness(HTypeBE);  set => HTypeBE  = BinaryPrimitives.ReverseEndianness(value); }
    public ushort PType  { get => BinaryPrimitives.ReverseEndianness(PTypeBE);  set => PTypeBE  = BinaryPrimitives.ReverseEndianness(value); }
    public ushort Oper   { get => BinaryPrimitives.ReverseEndianness(OperBE);   set => OperBE   = BinaryPrimitives.ReverseEndianness(value); }
    public uint   SenderIp { get => BinaryPrimitives.ReverseEndianness(SenderIpBE); set => SenderIpBE = BinaryPrimitives.ReverseEndianness(value); }
    public uint   TargetIp { get => BinaryPrimitives.ReverseEndianness(TargetIpBE); set => TargetIpBE = BinaryPrimitives.ReverseEndianness(value); }

    public const ushort OperRequest = 1;
    public const ushort OperReply   = 2;
}
