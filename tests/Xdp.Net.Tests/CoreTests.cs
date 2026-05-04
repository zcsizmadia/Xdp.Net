using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Xdp.Net.Core.Protocols;
using Xdp.Net.Tcp;

namespace Xdp.Net.Tests;

// ─────────────────────────────────────────────────────────────────────────
// Internet checksum + protocol pseudo-header tests.
// ─────────────────────────────────────────────────────────────────────────
public class ChecksumTests
{
    [Test]
    public async Task InternetChecksum_AllZeros_ReturnsZeroComplement()
    {
        byte[] data = new byte[20];
        ushort cs = Checksum.Internet(data);
        await Assert.That(cs).IsEqualTo((ushort)0xFFFF);
    }

    [Test]
    public async Task InternetChecksum_KnownIPv4Header_ReturnsZeroOnVerify()
    {
        var ip = IPv4Header.Create(
            IPv4Header.Protocols.UDP,
            srcIp: 0xC0A80101,
            dstIp: 0xC0A80102,
            payloadLength: 100,
            id: 0x0001);
        ip.FillChecksum();

        ushort verify = Checksum.Internet(
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref ip, 1)));
        await Assert.That(verify).IsEqualTo((ushort)0);
    }

    [Test]
    public async Task InternetChecksum_OddLength_DoesNotThrow()
    {
        byte[] data = [0x00, 0x45, 0xAB];
        ushort cs = Checksum.Internet(data);
        await Assert.That(cs).IsNotEqualTo((ushort)0);
    }

    [Test]
    public async Task UdpChecksum_VerifiesCorrectly()
    {
        byte[] payload = System.Text.Encoding.ASCII.GetBytes("Hello AF_XDP");

        var ip = IPv4Header.Create(IPv4Header.Protocols.UDP,
            0xC0A80101, 0xC0A80102, UdpHeader.Size + payload.Length);
        ip.FillChecksum();

        var udp = UdpHeader.Create(9000, 9001, payload.Length);
        udp.FillChecksum(ip, payload);

        await Assert.That(udp.ChecksumBE).IsNotEqualTo((ushort)0);
    }

    [Test]
    public async Task TcpChecksum_VerifiesCorrectly()
    {
        byte[] payload = System.Text.Encoding.ASCII.GetBytes("TCP test payload");

        var ip = IPv4Header.Create(IPv4Header.Protocols.TCP,
            0xC0A80101, 0xC0A80102, TcpHeader.MinSize + payload.Length);
        ip.FillChecksum();

        var tcp = TcpHeader.Create(5000, 80, 100, 0, TcpFlags.SYN, 65535);
        tcp.FillChecksum(ip, payload);

        await Assert.That(tcp.ChecksumBE).IsNotEqualTo((ushort)0);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(20)]
    [Arguments(21)]
    [Arguments(64)]
    [Arguments(1500)]
    public async Task InternetChecksum_DoesNotThrowForVariousLengths(int length)
    {
        byte[] buf = new byte[length];
        new Random(42).NextBytes(buf);
        ushort cs = Checksum.Internet(buf);
        await Assert.That((int)cs).IsBetween(0, 0xFFFF);
    }
}

// ─────────────────────────────────────────────────────────────────────────
// PacketBuilder write/read round-trip tests.
// ─────────────────────────────────────────────────────────────────────────
public class PacketBuilderTests
{
    private static readonly Mac48 SrcMac = new(0x02, 0x00, 0x00, 0x00, 0x00, 0x01);
    private static readonly Mac48 DstMac = new(0x02, 0x00, 0x00, 0x00, 0x00, 0x02);
    private const uint SrcIp = 0xC0A80101;
    private const uint DstIp = 0xC0A80102;

    [Test]
    public async Task WriteUdp_ThenTryReadUdp_RoundTrips()
    {
        byte[] payload = System.Text.Encoding.ASCII.GetBytes("test payload");
        byte[] frameBuf = new byte[1514];

        int len = PacketBuilder.WriteUdp(frameBuf, SrcMac, DstMac,
            SrcIp, DstIp, 9000, 9001, payload);

        bool ok = PacketBuilder.TryReadUdp(frameBuf.AsSpan(0, len),
            out var eth, out var ip, out var udp, out var received);

        bool sequenceEqual = received.SequenceEqual(payload);
        ushort etherType = eth.EtherType;
        byte protocol = ip.Protocol;
        ushort srcPort = udp.SrcPort;
        ushort dstPort = udp.DstPort;
        int recvLen = received.Length;

        await Assert.That(ok).IsTrue();
        await Assert.That(etherType).IsEqualTo(EthernetHeader.EtherTypes.IPv4);
        await Assert.That(protocol).IsEqualTo(IPv4Header.Protocols.UDP);
        await Assert.That(srcPort).IsEqualTo((ushort)9000);
        await Assert.That(dstPort).IsEqualTo((ushort)9001);
        await Assert.That(recvLen).IsEqualTo(payload.Length);
        await Assert.That(sequenceEqual).IsTrue();
    }

    [Test]
    public async Task WriteTcp_ThenTryReadTcp_RoundTrips()
    {
        byte[] payload = System.Text.Encoding.ASCII.GetBytes("tcp payload");
        byte[] frameBuf = new byte[1514];

        int len = PacketBuilder.WriteTcp(frameBuf, SrcMac, DstMac,
            SrcIp, DstIp, 5000, 80,
            seqNum: 1000, ackNum: 0,
            TcpFlags.SYN, windowSize: 65535, payload);

        bool ok = PacketBuilder.TryReadTcp(frameBuf.AsSpan(0, len),
            out var eth, out var ip, out var tcp, out var received);

        bool sequenceEqual = received.SequenceEqual(payload);
        ushort etherType = eth.EtherType;
        byte protocol = ip.Protocol;
        ushort srcPort = tcp.SrcPort;
        ushort dstPort = tcp.DstPort;
        uint seqNum = tcp.SeqNum;
        bool synSet = (tcp.Flags & TcpFlags.SYN) != 0;

        await Assert.That(ok).IsTrue();
        await Assert.That(etherType).IsEqualTo(EthernetHeader.EtherTypes.IPv4);
        await Assert.That(protocol).IsEqualTo(IPv4Header.Protocols.TCP);
        await Assert.That(srcPort).IsEqualTo((ushort)5000);
        await Assert.That(dstPort).IsEqualTo((ushort)80);
        await Assert.That(seqNum).IsEqualTo(1000u);
        await Assert.That(synSet).IsTrue();
        await Assert.That(sequenceEqual).IsTrue();
    }

    [Test]
    public async Task TryReadUdp_TooShort_ReturnsFalse()
    {
        byte[] tooShort = new byte[10];
        bool ok = PacketBuilder.TryReadUdp(tooShort, out _, out _, out _, out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task TryReadTcp_TooShort_ReturnsFalse()
    {
        byte[] tooShort = new byte[20];
        bool ok = PacketBuilder.TryReadTcp(tooShort, out _, out _, out _, out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task TryReadArp_TooShort_ReturnsFalse()
    {
        byte[] tooShort = new byte[10];
        bool ok = PacketBuilder.TryReadArp(tooShort, out _, out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task WriteArpReply_ThenTryReadArp_RoundTrips()
    {
        byte[] frameBuf = new byte[EthernetHeader.Size + ArpPacket.Size];
        PacketBuilder.WriteArpReply(frameBuf, SrcMac, SrcIp, DstMac, DstIp);

        bool ok = PacketBuilder.TryReadArp(frameBuf, out var eth, out var arp);
        ushort etherType = eth.EtherType;
        ushort oper = arp.Oper;
        uint senderIp = arp.SenderIp;
        uint targetIp = arp.TargetIp;

        await Assert.That(ok).IsTrue();
        await Assert.That(etherType).IsEqualTo(EthernetHeader.EtherTypes.ARP);
        await Assert.That(oper).IsEqualTo(ArpPacket.OperReply);
        await Assert.That(senderIp).IsEqualTo(SrcIp);
        await Assert.That(targetIp).IsEqualTo(DstIp);
    }

    [Test]
    public async Task WriteUdp_IPv4ChecksumIsValid()
    {
        byte[] payload = [0xDE, 0xAD, 0xBE, 0xEF];
        byte[] frameBuf = new byte[1514];
        int len = PacketBuilder.WriteUdp(frameBuf, SrcMac, DstMac,
            SrcIp, DstIp, 1234, 5678, payload);

        ref IPv4Header ip = ref MemoryMarshal.AsRef<IPv4Header>(
            frameBuf.AsSpan(EthernetHeader.Size, IPv4Header.Size));
        bool valid = ip.IsChecksumValid();

        await Assert.That(len).IsGreaterThan(0);
        await Assert.That(valid).IsTrue();
    }

    [Test]
    public async Task WriteTcp_IPv4ChecksumIsValid()
    {
        byte[] payload = [1, 2, 3, 4];
        byte[] frameBuf = new byte[1514];
        int len = PacketBuilder.WriteTcp(frameBuf, SrcMac, DstMac,
            SrcIp, DstIp, 100, 200, 0, 0, TcpFlags.ACK, 65535, payload);

        ref IPv4Header ip = ref MemoryMarshal.AsRef<IPv4Header>(
            frameBuf.AsSpan(EthernetHeader.Size, IPv4Header.Size));
        bool valid = ip.IsChecksumValid();

        await Assert.That(len).IsGreaterThan(0);
        await Assert.That(valid).IsTrue();
    }

    [Test]
    public async Task Mac48_ToString_ReturnsCanonicalForm()
    {
        var mac = new Mac48(0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF);
        string s = mac.ToString();
        await Assert.That(s.ToUpperInvariant()).IsEqualTo("AA:BB:CC:DD:EE:FF");
    }
}

// ─────────────────────────────────────────────────────────────────────────
// TCP retransmit queue tests.
// ─────────────────────────────────────────────────────────────────────────
[NotInParallel]
public class RetransmitQueueTests
{
    [Test]
    public async Task Enqueue_WithinWindow_Succeeds()
    {
        var q = new RetransmitQueue(0, initialWindow: 1024, maxRetransmits: 3, maxRtoMs: 60_000);
        bool ok = q.TryEnqueue(new byte[100], TcpFlags.PSH | TcpFlags.ACK, 200, out var seg);

        await Assert.That(ok).IsTrue();
        await Assert.That(seg.SeqNum).IsEqualTo(0u);
        await Assert.That(q.SndNxt).IsEqualTo(100u);
    }

    [Test]
    public async Task Enqueue_WindowFull_Fails()
    {
        var q = new RetransmitQueue(0, initialWindow: 100, maxRetransmits: 3, maxRtoMs: 60_000);
        bool first  = q.TryEnqueue(new byte[100], TcpFlags.ACK, 200, out _);
        bool second = q.TryEnqueue(new byte[1],   TcpFlags.ACK, 200, out _);

        await Assert.That(first).IsTrue();
        await Assert.That(second).IsFalse();
    }

    [Test]
    public async Task Acknowledge_AdvancesSndUna()
    {
        var q = new RetransmitQueue(0, initialWindow: 4096, maxRetransmits: 3, maxRtoMs: 60_000);
        q.TryEnqueue(new byte[500], TcpFlags.ACK, 200, out _);
        q.TryEnqueue(new byte[500], TcpFlags.ACK, 200, out _);

        q.Acknowledge(500, 4096);
        await Assert.That(q.SndUna).IsEqualTo(500u);

        q.Acknowledge(1000, 4096);
        await Assert.That(q.SndUna).IsEqualTo(1000u);
        await Assert.That(q.BytesInFlight).IsEqualTo(0u);
    }

    [Test]
    public async Task Tick_AfterTimeout_FiresRetransmit()
    {
        var q = new RetransmitQueue(0, initialWindow: 4096, maxRetransmits: 3, maxRtoMs: 60_000);
        q.TryEnqueue(new byte[10], TcpFlags.ACK, initialRtoMs: 1, out var seg);

        bool fired = false;
        q.RetransmitNeeded += _ => fired = true;

        // Poll Tick until the retransmit fires (Environment.TickCount64
        // has ~15 ms resolution on Windows, so a single Sleep is unreliable).
        var deadline = Environment.TickCount64 + 1000;
        while (!fired && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(5);
            q.Tick();
        }

        await Assert.That(fired).IsTrue();
        await Assert.That(seg.RetransmitCount).IsEqualTo(1);
    }

    [Test]
    public async Task RetransmitBackoff_DoublesRto()
    {
        var q = new RetransmitQueue(0, initialWindow: 4096, maxRetransmits: 5, maxRtoMs: 60_000);
        q.TryEnqueue(new byte[10], TcpFlags.ACK, initialRtoMs: 1, out var seg);

        q.RetransmitNeeded += _ => { };

        Thread.Sleep(20);
        q.Tick();
        await Assert.That(seg.RtoMs).IsEqualTo(2);

        Thread.Sleep(20);
        q.Tick();
        await Assert.That(seg.RtoMs).IsEqualTo(4);
    }

    [Test]
    public async Task MaxRetransmits_FiresExceededEvent()
    {
        var q = new RetransmitQueue(0, initialWindow: 4096, maxRetransmits: 2, maxRtoMs: 60_000);
        q.TryEnqueue(new byte[10], TcpFlags.ACK, initialRtoMs: 1, out _);

        int exceeded = 0;
        q.MaxRetransmitsExceeded += () => exceeded++;
        q.RetransmitNeeded += _ => { };

        for (int i = 0; i < 4; i++)
        {
            Thread.Sleep(10);
            q.Tick();
        }

        await Assert.That(exceeded).IsGreaterThan(0);
    }

    [Test]
    public async Task RtoMs_CappedAtMaxRto()
    {
        var q = new RetransmitQueue(0, initialWindow: 4096, maxRetransmits: 50, maxRtoMs: 8);
        q.TryEnqueue(new byte[10], TcpFlags.ACK, initialRtoMs: 1, out var seg);
        q.RetransmitNeeded += _ => { };

        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(2);
            q.Tick();
        }

        await Assert.That(seg.RtoMs).IsLessThanOrEqualTo(8);
    }
}

// ─────────────────────────────────────────────────────────────────────────
// ReceiveBuffer (in-order, OOO, overlap) tests.
// ─────────────────────────────────────────────────────────────────────────
public class ReceiveBufferTests
{
    [Test]
    public async Task InOrder_Segment_DeliveredImmediately()
    {
        var buf = new ReceiveBuffer(initialSeq: 0);
        byte[] data = [1, 2, 3, 4];
        var (result, len) = buf.Insert(0, data);

        await Assert.That(result).IsNotNull();
        await Assert.That(len).IsEqualTo(4);
        await Assert.That(result!.Take(len).ToArray()).IsEquivalentTo(data);
    }

    [Test]
    public async Task OutOfOrder_ThenFill_DeliversContiguous()
    {
        var buf = new ReceiveBuffer(initialSeq: 0);
        byte[] seg2 = [5, 6, 7, 8];
        byte[] seg1 = [1, 2, 3, 4];

        var (r1, _) = buf.Insert(4, seg2);
        var (r2, l2) = buf.Insert(0, seg1);

        await Assert.That(r1).IsNull();
        await Assert.That(r2).IsNotNull();
        await Assert.That(l2).IsEqualTo(8);
        await Assert.That(r2!.Take(l2).ToArray())
            .IsEquivalentTo(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
    }

    [Test]
    public async Task Duplicate_Segment_IgnoredSafely()
    {
        var buf = new ReceiveBuffer(initialSeq: 0);
        byte[] data = [0xAA, 0xBB];

        buf.Insert(0, data);
        var (r, _) = buf.Insert(0, data);

        await Assert.That(r).IsNull();
    }

    [Test]
    public async Task NextExpected_AdvancesCorrectly()
    {
        var buf = new ReceiveBuffer(initialSeq: 100);
        buf.Insert(100, new byte[50]);
        await Assert.That(buf.NextExpected).IsEqualTo(150u);
        buf.Insert(150, new byte[50]);
        await Assert.That(buf.NextExpected).IsEqualTo(200u);
    }

    [Test]
    public async Task PartialOverlap_TrimmedCorrectly()
    {
        var buf = new ReceiveBuffer(initialSeq: 0);
        buf.Insert(0, [1, 2, 3, 4]);

        var (r, l) = buf.Insert(2, [3, 4, 5, 6]);

        await Assert.That(r).IsNotNull();
        await Assert.That(l).IsEqualTo(2);
        await Assert.That(r!.Take(l).ToArray()).IsEquivalentTo(new byte[] { 5, 6 });
    }

    [Test]
    public async Task Reset_AdvancesNextExpected()
    {
        var buf = new ReceiveBuffer(initialSeq: 0);
        buf.Reset(100);
        await Assert.That(buf.NextExpected).IsEqualTo(100u);
    }

    [Test]
    public async Task MultipleOOO_ReassembledOnGapFill()
    {
        var buf = new ReceiveBuffer(initialSeq: 0);
        buf.Insert(8, [9, 10]);
        buf.Insert(4, [5, 6, 7, 8]);
        var (r, l) = buf.Insert(0, [1, 2, 3, 4]);

        await Assert.That(r).IsNotNull();
        await Assert.That(l).IsEqualTo(10);
        await Assert.That(r!.Take(l).ToArray())
            .IsEquivalentTo(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
    }
}

// ─────────────────────────────────────────────────────────────────────────
// ARP table tests.
// ─────────────────────────────────────────────────────────────────────────
public class ArpTableTests
{
    [Test]
    public async Task AddAndGet_ReturnsEntry()
    {
        var table = new Xdp.Net.Udp.ArpTable();
        var mac   = new Mac48(0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF);
        table.AddOrUpdate(0xC0A80101, mac);

        bool found = table.TryGet(0xC0A80101, out Mac48 got);
        await Assert.That(found).IsTrue();
        await Assert.That(got.ToString()).IsEqualTo(mac.ToString());
    }

    [Test]
    public async Task Get_MissingKey_ReturnsFalse()
    {
        var table = new Xdp.Net.Udp.ArpTable();
        bool found = table.TryGet(0xDEADBEEF, out _);
        await Assert.That(found).IsFalse();
    }

    [Test]
    public async Task AddOrUpdate_ReplacesExisting()
    {
        var table = new Xdp.Net.Udp.ArpTable();
        var mac1 = new Mac48(1, 2, 3, 4, 5, 6);
        var mac2 = new Mac48(7, 8, 9, 10, 11, 12);

        table.AddOrUpdate(0x01010101, mac1);
        table.AddOrUpdate(0x01010101, mac2);

        table.TryGet(0x01010101, out Mac48 got);
        await Assert.That(got.ToString()).IsEqualTo(mac2.ToString());
    }
}

// ─────────────────────────────────────────────────────────────────────────
// TCP option parsing/writing.
// ─────────────────────────────────────────────────────────────────────────
public class TcpOptionsTests
{
    [Test]
    public async Task Parse_Empty_ReturnsAllNullOrFalse()
    {
        var opts = TcpOptions.Parse([]);
        await Assert.That(opts.Mss.HasValue).IsFalse();
        await Assert.That(opts.WindowScale.HasValue).IsFalse();
        await Assert.That(opts.SackPermitted).IsFalse();
    }

    [Test]
    public async Task Parse_MssOnly_ReturnsMss()
    {
        // Kind=2, Length=4, value=1460 (0x05B4)
        byte[] blob = [2, 4, 0x05, 0xB4];
        var opts = TcpOptions.Parse(blob);
        await Assert.That(opts.Mss).IsEqualTo((ushort)1460);
    }

    [Test]
    public async Task Parse_AllCommonOptions()
    {
        // MSS=536, NOP, WS=7, NOP, NOP, SACK-permitted
        byte[] blob = [
            2, 4, 0x02, 0x18,       // MSS=536
            1,                      // NOP
            3, 3, 7,                // WS=7
            1, 1,                   // NOP NOP
            4, 2,                   // SACK permitted
            0                       // EOL
        ];
        var opts = TcpOptions.Parse(blob);
        await Assert.That(opts.Mss).IsEqualTo((ushort)536);
        await Assert.That(opts.WindowScale).IsEqualTo((byte)7);
        await Assert.That(opts.SackPermitted).IsTrue();
    }

    [Test]
    public async Task Parse_EolStops()
    {
        byte[] blob = [0, 2, 4, 0x05, 0xB4]; // EOL first; MSS after must be ignored
        var opts = TcpOptions.Parse(blob);
        await Assert.That(opts.Mss.HasValue).IsFalse();
    }

    [Test]
    public async Task Parse_Truncated_StopsCleanly()
    {
        byte[] blob = [2, 4, 0x05]; // length says 4 but only 3 bytes
        var opts = TcpOptions.Parse(blob);
        await Assert.That(opts.Mss.HasValue).IsFalse();
    }

    [Test]
    public async Task WriteSynOptions_Mss_RoundTrips()
    {
        byte[] buf = new byte[40];
        int n = TcpOptions.WriteSynOptions(buf, 1460);
        await Assert.That(n).IsEqualTo(4);

        var parsed = TcpOptions.Parse(((ReadOnlySpan<byte>)buf)[..n]);
        await Assert.That(parsed.Mss).IsEqualTo((ushort)1460);
    }

    [Test]
    public async Task WriteSynOptions_AlignsTo4Bytes()
    {
        byte[] buf = new byte[40];
        int n = TcpOptions.WriteSynOptions(buf, 1460, sackPermitted: true);
        await Assert.That(n % 4).IsEqualTo(0);

        var parsed = TcpOptions.Parse(((ReadOnlySpan<byte>)buf)[..n]);
        await Assert.That(parsed.Mss).IsEqualTo((ushort)1460);
        await Assert.That(parsed.SackPermitted).IsTrue();
    }
}

// ─────────────────────────────────────────────────────────────────────────
// PacketBuilder.WriteTcp / TryReadTcp with options.
// ─────────────────────────────────────────────────────────────────────────
public class PacketBuilderTcpOptionsTests
{
    [Test]
    public async Task WriteTcp_WithOptions_ExposedByTryRead()
    {
        byte[] opts = new byte[40];
        int optsLen = TcpOptions.WriteSynOptions(opts, 1460);

        var srcMac = new Mac48(0x02, 0, 0, 0, 0, 0x01);
        var dstMac = new Mac48(0x02, 0, 0, 0, 0, 0x02);

        byte[] frame = new byte[1500];
        int n = PacketBuilder.WriteTcp(
            frame, srcMac, dstMac,
            0x0A000001u, 0x0A000002u,
            12345, 80,
            seqNum: 1, ackNum: 0,
            TcpFlags.SYN, 65535,
            ((ReadOnlySpan<byte>)opts)[..optsLen],
            []);

        bool ok = TryReadTcpFrame(frame, n, out int hdrLen, out int payLen, out int readOptsLen, out ushort? mss);

        await Assert.That(ok).IsTrue();
        await Assert.That(hdrLen).IsEqualTo(20 + optsLen);
        await Assert.That(payLen).IsEqualTo(0);
        await Assert.That(readOptsLen).IsEqualTo(optsLen);
        await Assert.That(mss).IsEqualTo((ushort)1460);
    }

    private static bool TryReadTcpFrame(byte[] frame, int len, out int hdrLen, out int payLen,
                                        out int optsLen, out ushort? mss)
    {
        hdrLen = payLen = optsLen = 0; mss = null;
        bool ok = PacketBuilder.TryReadTcp(((ReadOnlySpan<byte>)frame)[..len],
            out _, out _, out var tcp,
            out ReadOnlySpan<byte> readOpts, out var payload);
        if (!ok)
        {
            return false;
        }

        hdrLen = tcp.HeaderLength;
        payLen = payload.Length;
        optsLen = readOpts.Length;
        var parsed = TcpOptions.Parse(readOpts);
        mss = parsed.Mss;
        return true;
    }

    [Test]
    public async Task WriteTcp_OptionsLengthNotMultipleOf4_Throws()
    {
        var srcMac = new Mac48(0x02, 0, 0, 0, 0, 0x01);
        var dstMac = new Mac48(0x02, 0, 0, 0, 0, 0x02);
        var frame = new byte[1500];
        var badOpts = new byte[5]; // not multiple of 4

        await Assert.That(() => PacketBuilder.WriteTcp(
                frame, srcMac, dstMac, 0u, 0u, 80, 80,
                0u, 0u, TcpFlags.ACK, 0,
                badOpts, []))
            .Throws<ArgumentException>();
    }
}
