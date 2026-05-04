using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xdp.Net.Core.Protocols;
using Xdp.Net.Core.Xsk;
using Xdp.Net.Tcp;
using Xdp.Net.Tests.Mocks;
using Xdp.Net.Udp;
using TcpState = Xdp.Net.Tcp.TcpState;

namespace Xdp.Net.Tests;

// ─────────────────────────────────────────────────────────────────────────
// Integration tests for the UDP stack using a paired LoopbackTransport.
// ─────────────────────────────────────────────────────────────────────────
[NotInParallel]
public class UdpSocketIntegrationTests
{
    private static readonly PhysicalAddress MacA = new(new byte[] { 0x02, 0, 0, 0, 0, 0x01 });
    private static readonly PhysicalAddress MacB = new(new byte[] { 0x02, 0, 0, 0, 0, 0x02 });
    private static readonly IPAddress IpA = IPAddress.Parse("10.0.0.1");
    private static readonly IPAddress IpB = IPAddress.Parse("10.0.0.2");

    private static (UdpSocket a, UdpSocket b, LoopbackTransport ta, LoopbackTransport tb) BuildPair(int port = 9000)
    {
        var ta = new LoopbackTransport(MacA);
        var tb = new LoopbackTransport(MacB);
        LoopbackTransport.Pair(ta, tb);

        var a = UdpSocket.CreateWithTransport(ta, new UdpSocketConfig
        {
            Interface = "lo", LocalIpAddress = IpA, LocalPort = port
        });
        var b = UdpSocket.CreateWithTransport(tb, new UdpSocketConfig
        {
            Interface = "lo", LocalIpAddress = IpB, LocalPort = port
        });

        a.AddArpEntry(IpB, MacB);
        b.AddArpEntry(IpA, MacA);
        return (a, b, ta, tb);
    }

    [Test]
    public async Task SendTo_DeliversDatagramToPeer()
    {
        var (a, b, _, _) = BuildPair();
        try
        {
            byte[]? received = null;
            IPEndPoint? from = null;
            b.OnReceive += (ep, data) =>
            {
                from = ep;
                received = data.ToArray();
            };

            byte[] payload = Encoding.ASCII.GetBytes("hello udp");
            bool ok = a.SendTo(new IPEndPoint(IpB, 9000), payload);
            int processed = b.ReceiveOnce();

            await Assert.That(ok).IsTrue();
            await Assert.That(processed).IsEqualTo(1);
            await Assert.That(received).IsNotNull();
            await Assert.That(received!).IsEquivalentTo(payload);
            await Assert.That(from).IsNotNull();
            await Assert.That(from!.Address).IsEqualTo(IpA);
        }
        finally { a.Dispose(); b.Dispose(); }
    }

    [Test]
    public async Task SendTo_FilterByLocalPort_DropsOtherPorts()
    {
        var (a, b, _, _) = BuildPair(port: 9001);
        try
        {
            int received = 0;
            b.OnReceive += (_, _) => received++;

            a.SendTo(new IPEndPoint(IpB, 7777), new byte[] { 1, 2, 3 });
            b.ReceiveOnce();
            await Assert.That(received).IsEqualTo(0);

            a.SendTo(new IPEndPoint(IpB, 9001), new byte[] { 4, 5, 6 });
            b.ReceiveOnce();
            await Assert.That(received).IsEqualTo(1);
        }
        finally { a.Dispose(); b.Dispose(); }
    }

    [Test]
    public async Task SendTo_WithoutArpEntry_ReturnsFalseAndSendsArpRequest()
    {
        var ta = new LoopbackTransport(MacA);
        var tb = new LoopbackTransport(MacB);
        LoopbackTransport.Pair(ta, tb);

        var a = UdpSocket.CreateWithTransport(ta, new UdpSocketConfig
        {
            Interface = "lo", LocalIpAddress = IpA, LocalPort = 9002
        });

        bool ok = a.SendTo(new IPEndPoint(IpB, 9002), new byte[] { 1 });

        await Assert.That(ok).IsFalse();
        await Assert.That(tb.PendingRx).IsGreaterThanOrEqualTo(1);
        a.Dispose();
    }

    [Test]
    public async Task RoundTrip_PingPong_Succeeds()
    {
        var (a, b, _, _) = BuildPair(port: 9100);
        try
        {
            int aRx = 0, bRx = 0;
            a.OnReceive += (_, _) => aRx++;
            b.OnReceive += (ep, data) =>
            {
                bRx++;
                b.SendTo(ep, data);
            };

            for (int i = 0; i < 10; i++)
                a.SendTo(new IPEndPoint(IpB, 9100), new byte[] { (byte)i });

            for (int i = 0; i < 5; i++)
            {
                b.ReceiveOnce();
                a.ReceiveOnce();
            }

            await Assert.That(bRx).IsEqualTo(10);
            await Assert.That(aRx).IsEqualTo(10);
        }
        finally { a.Dispose(); b.Dispose(); }
    }

    [Test]
    public async Task DropFilter_LosesPackets()
    {
        var (a, b, ta, _) = BuildPair(port: 9200);
        try
        {
            int rx = 0;
            b.OnReceive += (_, _) => rx++;
            ta.DropFilter = _ => true;

            for (int i = 0; i < 3; i++)
                a.SendTo(new IPEndPoint(IpB, 9200), new byte[] { 1 });
            b.ReceiveOnce();

            await Assert.That(rx).IsEqualTo(0);
            await Assert.That(ta.DroppedCount).IsEqualTo(3);
        }
        finally { a.Dispose(); b.Dispose(); }
    }

    [Test]
    public async Task Duplicate_DeliversTwice()
    {
        var (a, b, ta, _) = BuildPair(port: 9300);
        try
        {
            int rx = 0;
            b.OnReceive += (_, _) => rx++;
            ta.DuplicateFrames = true;

            a.SendTo(new IPEndPoint(IpB, 9300), new byte[] { 1 });
            b.ReceiveOnce();

            await Assert.That(rx).IsEqualTo(2);
        }
        finally { a.Dispose(); b.Dispose(); }
    }

    [Test]
    public async Task LargePayload_PreservesContent()
    {
        var (a, b, _, _) = BuildPair(port: 9400);
        try
        {
            byte[]? received = null;
            b.OnReceive += (_, data) => received = data.ToArray();

            byte[] payload = new byte[1024];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i & 0xFF);

            a.SendTo(new IPEndPoint(IpB, 9400), payload);
            b.ReceiveOnce();

            await Assert.That(received).IsNotNull();
            await Assert.That(received!).IsEquivalentTo(payload);
        }
        finally { a.Dispose(); b.Dispose(); }
    }

    [Test]
    public async Task Burst_HighThroughput_AllDelivered()
    {
        var (a, b, _, _) = BuildPair(port: 9500);
        try
        {
            int rx = 0;
            b.OnReceive += (_, _) => rx++;

            const int N = 500;
            for (int i = 0; i < N; i++)
                a.SendTo(new IPEndPoint(IpB, 9500), new byte[] { (byte)i });

            for (int i = 0; i < 10; i++) b.ReceiveOnce();

            await Assert.That(rx).IsEqualTo(N);
        }
        finally { a.Dispose(); b.Dispose(); }
    }

    [Test]
    public async Task IncomingArpRequest_Replied()
    {
        var (a, b, _, _) = BuildPair(port: 9600);
        try
        {
            // Force an ARP exchange by clearing peer ARP and sending
            var ta2 = new LoopbackTransport(MacA);
            var tb2 = new LoopbackTransport(MacB);
            LoopbackTransport.Pair(ta2, tb2);
            using var x = UdpSocket.CreateWithTransport(ta2, new UdpSocketConfig
            {
                Interface = "lo", LocalIpAddress = IpA, LocalPort = 9600
            });
            using var y = UdpSocket.CreateWithTransport(tb2, new UdpSocketConfig
            {
                Interface = "lo", LocalIpAddress = IpB, LocalPort = 9600
            });

            // X has no ARP for Y → first send fails and emits ARP request.
            x.SendTo(new IPEndPoint(IpB, 9600), new byte[] { 0x42 });
            y.ReceiveOnce();          // Y reads ARP request, sends ARP reply
            x.ReceiveOnce();          // X reads ARP reply

            // Now ARP is populated → SendTo should succeed and be received
            byte[]? got = null;
            y.OnReceive += (_, data) => got = data.ToArray();
            bool ok = x.SendTo(new IPEndPoint(IpB, 9600), new byte[] { 0x99 });
            y.ReceiveOnce();

            await Assert.That(ok).IsTrue();
            await Assert.That(got).IsNotNull();
            await Assert.That(got![0]).IsEqualTo((byte)0x99);
        }
        finally { a.Dispose(); b.Dispose(); }
    }
}

// ─────────────────────────────────────────────────────────────────────────
// Integration tests for the TCP stack using a paired LoopbackTransport.
// ─────────────────────────────────────────────────────────────────────────
[NotInParallel]
public class TcpStackIntegrationTests
{
    private static readonly PhysicalAddress MacA = new(new byte[] { 0x02, 0, 0, 0, 0, 0x01 });
    private static readonly PhysicalAddress MacB = new(new byte[] { 0x02, 0, 0, 0, 0, 0x02 });
    private static readonly IPAddress IpA = IPAddress.Parse("10.0.0.1");
    private static readonly IPAddress IpB = IPAddress.Parse("10.0.0.2");

    private sealed class Pair : IDisposable
    {
        public TcpStack A { get; }
        public TcpStack B { get; }
        public LoopbackTransport Ta { get; }
        public LoopbackTransport Tb { get; }

        public Pair(TcpStack a, TcpStack b, LoopbackTransport ta, LoopbackTransport tb)
        { A = a; B = b; Ta = ta; Tb = tb; }

        public void Pump(int maxIter = 50)
        {
            for (int i = 0; i < maxIter; i++)
            {
                int n = A.ReceiveOnce() + B.ReceiveOnce();
                A.Tick();
                B.Tick();
                if (n == 0 && Ta.PendingRx == 0 && Tb.PendingRx == 0) return;
            }
        }

        public void Dispose() { A.Dispose(); B.Dispose(); }

        public TcpConnection ConnectWithPump(TcpStack client, IPEndPoint remote, ushort localPort = 0,
                                             int maxIterations = 200)
        {
            var task = client.ConnectAsync(remote, localPort);
            for (int i = 0; i < maxIterations && !task.IsCompleted; i++)
            {
                A.ReceiveOnce();
                B.ReceiveOnce();
                A.Tick();
                B.Tick();
                Thread.Sleep(1);
            }
            if (!task.IsCompletedSuccessfully)
                throw new TimeoutException($"ConnectAsync did not complete (status={task.Status}).");
            return task.Result;
        }
    }

    private static Pair Build()
    {
        var ta = new LoopbackTransport(MacA);
        var tb = new LoopbackTransport(MacB);
        LoopbackTransport.Pair(ta, tb);

        var a = TcpStack.CreateWithTransport(ta, new TcpStackConfig { Interface = "lo", LocalIpAddress = IpA });
        var b = TcpStack.CreateWithTransport(tb, new TcpStackConfig { Interface = "lo", LocalIpAddress = IpB });

        var ab = MacA.GetAddressBytes();
        var bb = MacB.GetAddressBytes();
        var mac48A = new Mac48(ab[0], ab[1], ab[2], ab[3], ab[4], ab[5]);
        var mac48B = new Mac48(bb[0], bb[1], bb[2], bb[3], bb[4], bb[5]);
        a.AddArpEntry(IpToHost(IpB), mac48B);
        b.AddArpEntry(IpToHost(IpA), mac48A);
        return new Pair(a, b, ta, tb);
    }

    private static uint IpToHost(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        return (uint)((bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3]);
    }

    [Test]
    public async Task Handshake_Connects_BothSidesEstablished()
    {
        using var p = Build();
        p.B.Listen(8080);

        TcpConnection? accepted = null;
        p.B.OnAccept += c => accepted = c;

        var client = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8080), localPort: 49152);
        p.Pump();

        await Assert.That(accepted).IsNotNull();
        await Assert.That(client.State).IsEqualTo(TcpState.Established);
        await Assert.That(accepted!.State).IsEqualTo(TcpState.Established);
    }

    [Test]
    public async Task DataTransfer_ClientToServer_Delivered()
    {
        using var p = Build();
        p.B.Listen(8081);

        TcpConnection? srv = null;
        p.B.OnAccept += c => srv = c;

        var client = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8081));
        p.Pump();

        var received = new System.IO.MemoryStream();
        srv!.OnData += (_, mem) => received.Write(mem.Span);

        byte[] payload = Encoding.ASCII.GetBytes("hello tcp world");
        bool sent = p.A.Send(client, payload);
        p.Pump();

        await Assert.That(srv).IsNotNull();
        await Assert.That(sent).IsTrue();
        await Assert.That(received.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task DataTransfer_LargePayload_SplitsAtMss_AndReassembles()
    {
        using var p = Build();
        p.B.Listen(8082);
        TcpConnection? srv = null;
        p.B.OnAccept += c => srv = c;

        var ct = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8082));
        p.Pump();

        var received = new System.IO.MemoryStream();
        srv!.OnData += (_, mem) => received.Write(mem.Span);

        byte[] payload = new byte[4096];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);

        bool sent = p.A.Send(ct, payload);
        for (int i = 0; i < 10; i++) p.Pump();

        await Assert.That(sent).IsTrue();
        await Assert.That(received.Length).IsEqualTo(payload.Length);
        await Assert.That(received.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task DataTransfer_PacketLoss_Retransmits()
    {
        using var p = Build();
        p.B.Listen(8083);
        TcpConnection? srv = null;
        p.B.OnAccept += c => srv = c;

        var ct = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8083));
        p.Pump();

        var received = new System.IO.MemoryStream();
        srv!.OnData += (_, mem) => received.Write(mem.Span);

        int dataDrops = 0;
        p.Ta.DropFilter = frame =>
        {
            if (frame.Length < EthernetHeader.Size + IPv4Header.Size + TcpHeader.MinSize) return false;
            int ipStart = EthernetHeader.Size;
            byte protocol = frame[ipStart + 9];
            if (protocol != IPv4Header.Protocols.TCP) return false;
            int ihl = (frame[ipStart] & 0x0F) * 4;
            int totalLen = (frame[ipStart + 2] << 8) | frame[ipStart + 3];
            int tcpStart = ipStart + ihl;
            int dataOffset = (frame[tcpStart + 12] >> 4) * 4;
            int payloadLen = totalLen - ihl - dataOffset;
            if (payloadLen > 0 && dataDrops == 0) { dataDrops++; return true; }
            return false;
        };

        byte[] payload = Encoding.ASCII.GetBytes("retransmit-me");
        p.A.Send(ct, payload);

        for (int i = 0; i < 30; i++)
        {
            Thread.Sleep(20);
            p.Pump();
        }

        await Assert.That(dataDrops).IsEqualTo(1);
        await Assert.That(received.ToArray()).IsEquivalentTo(payload);
    }

    [Test]
    public async Task GracefulClose_FromClient_ReachesClosed()
    {
        using var p = Build();
        p.B.Listen(8084);
        TcpConnection? srv = null;
        p.B.OnAccept += c => srv = c;

        var ct = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8084));
        p.Pump();

        bool srvClosed = false;
        srv!.OnClosed += _ => srvClosed = true;

        p.A.Close(ct);
        for (int i = 0; i < 10; i++) p.Pump();

        p.B.Close(srv);
        for (int i = 0; i < 10; i++) p.Pump();

        bool acceptableState = ct.State is TcpState.TimeWait or TcpState.Closed or TcpState.FinWait2;

        await Assert.That(srvClosed).IsTrue();
        await Assert.That(acceptableState).IsTrue();
    }

    [Test]
    public async Task Bidirectional_Echo_Server_Works()
    {
        using var p = Build();
        p.B.Listen(8085);
        TcpConnection? srv = null;
        p.B.OnAccept += c =>
        {
            srv = c;
            c.OnData += (conn, mem) => p.B.Send(conn, mem.Span);
        };

        var ct = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8085));
        p.Pump();

        var clientRx = new System.IO.MemoryStream();
        ct.OnData += (_, mem) => clientRx.Write(mem.Span);

        byte[] msg = Encoding.ASCII.GetBytes("ping");
        p.A.Send(ct, msg);
        for (int i = 0; i < 200 && clientRx.Length < msg.Length; i++)
        {
            p.Pump();
            Thread.Sleep(1);
        }

        await Assert.That(srv).IsNotNull();
        await Assert.That(clientRx.ToArray()).IsEquivalentTo(msg);
    }

    [Test]
    public async Task ConnectAsync_NoListener_TimesOut()
    {
        using var p = Build();
        // No Listen() called on B → SYN gets RST.

        Exception? caught = null;
        try
        {
            p.ConnectWithPump(p.A, new IPEndPoint(IpB, 9999), maxIterations: 50);
        }
        catch (Exception ex) { caught = ex; }

        await Assert.That(caught).IsNotNull();
    }

    [Test]
    public async Task MultipleConcurrentConnections_AllEstablished()
    {
        using var p = Build();
        p.B.Listen(8090);

        int accepted = 0;
        p.B.OnAccept += _ => Interlocked.Increment(ref accepted);

        var c1 = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8090), localPort: 50001);
        p.Pump();
        var c2 = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8090), localPort: 50002);
        p.Pump();
        var c3 = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8090), localPort: 50003);
        p.Pump();

        await Assert.That(c1.State).IsEqualTo(TcpState.Established);
        await Assert.That(c2.State).IsEqualTo(TcpState.Established);
        await Assert.That(c3.State).IsEqualTo(TcpState.Established);
        await Assert.That(accepted).IsEqualTo(3);
    }

    [Test]
    public async Task Listen_AcceptsByIPEndPoint()
    {
        using var p = Build();
        p.B.Listen(new IPEndPoint(IpB, 8100));

        TcpConnection? accepted = null;
        p.B.OnAccept += c => accepted = c;

        var client = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8100), localPort: 50100);
        p.Pump();

        await Assert.That(accepted).IsNotNull();
        await Assert.That(client.State).IsEqualTo(TcpState.Established);
    }

    [Test]
    public async Task MssOption_NegotiatedFromPeer()
    {
        // Server uses small MSS; verify both sides observe the peer's MSS.
        var ta = new LoopbackTransport(MacA);
        var tb = new LoopbackTransport(MacB);
        LoopbackTransport.Pair(ta, tb);

        var a = TcpStack.CreateWithTransport(ta, new TcpStackConfig
            { Interface = "lo", LocalIpAddress = IpA, Mss = 1460 });
        var b = TcpStack.CreateWithTransport(tb, new TcpStackConfig
            { Interface = "lo", LocalIpAddress = IpB, Mss = 536 });

        var ab = MacA.GetAddressBytes(); var bb = MacB.GetAddressBytes();
        a.AddArpEntry(IpToHost(IpB), new Mac48(bb[0], bb[1], bb[2], bb[3], bb[4], bb[5]));
        b.AddArpEntry(IpToHost(IpA), new Mac48(ab[0], ab[1], ab[2], ab[3], ab[4], ab[5]));

        using var disposeA = a; using var disposeB = b;

        b.Listen(8200);

        TcpConnection? accepted = null;
        b.OnAccept += c => accepted = c;

        var task = a.ConnectAsync(new IPEndPoint(IpB, 8200), localPort: 50200);
        for (int i = 0; i < 200 && !task.IsCompleted; i++)
        { a.ReceiveOnce(); b.ReceiveOnce(); a.Tick(); b.Tick(); Thread.Sleep(1); }

        var client = task.Result;
        for (int i = 0; i < 50; i++) { a.ReceiveOnce(); b.ReceiveOnce(); }

        await Assert.That(accepted).IsNotNull();
        // The server saw the client's MSS (1460)
        await Assert.That(accepted!.PeerMss).IsEqualTo((ushort)1460);
        // The client saw the server's MSS (536)
        await Assert.That(client.PeerMss).IsEqualTo((ushort)536);
    }

    [Test]
    public async Task Abort_SendsRst_AndCloses()
    {
        using var p = Build();
        p.B.Listen(8300);

        TcpConnection? accepted = null;
        p.B.OnAccept += c => accepted = c;

        var client = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8300), localPort: 50300);
        p.Pump();

        bool clientClosed = false;
        client.OnClosed += _ => clientClosed = true;
        bool serverClosed = false;
        accepted!.OnClosed += _ => serverClosed = true;

        // Server forcefully aborts
        p.B.Abort(accepted);
        p.Pump();

        await Assert.That(serverClosed).IsTrue();
        await Assert.That(clientClosed).IsTrue();
        await Assert.That(client.State).IsEqualTo(TcpState.Closed);
    }

    [Test]
    public async Task SendAsync_CompletesWhenAcked()
    {
        using var p = Build();
        p.B.Listen(8400);

        TcpConnection? accepted = null;
        p.B.OnAccept += c => accepted = c;

        var client = p.ConnectWithPump(p.A, new IPEndPoint(IpB, 8400), localPort: 50400);
        p.Pump();

        var payload = Encoding.UTF8.GetBytes("hello-async");
        var sendTask = p.A.SendAsync(client, payload);

        for (int i = 0; i < 200 && !sendTask.IsCompleted; i++)
        { p.A.ReceiveOnce(); p.B.ReceiveOnce(); p.A.Tick(); p.B.Tick(); Thread.Sleep(1); }

        await Assert.That(sendTask.IsCompletedSuccessfully).IsTrue();
        await Assert.That(accepted).IsNotNull();
    }
}

// ─────────────────────────────────────────────────────────────────────────
// LoopbackTransport unit tests (mock infrastructure itself).
// ─────────────────────────────────────────────────────────────────────────
[NotInParallel]
public class LoopbackTransportTests
{
    private static readonly PhysicalAddress MacA = new(new byte[] { 0x02, 0, 0, 0, 0, 0x01 });
    private static readonly PhysicalAddress MacB = new(new byte[] { 0x02, 0, 0, 0, 0, 0x02 });

    [Test]
    public async Task Send_WithoutPeer_ReturnsFalse()
    {
        var t = new LoopbackTransport(MacA);
        bool ok = t.Send(new byte[] { 1, 2, 3 });
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task Send_DeliversToPeerRxQueue()
    {
        var ta = new LoopbackTransport(MacA);
        var tb = new LoopbackTransport(MacB);
        LoopbackTransport.Pair(ta, tb);

        ta.Send(new byte[] { 0xAB, 0xCD });

        await Assert.That(tb.PendingRx).IsEqualTo(1);
        await Assert.That(ta.SentCount).IsEqualTo(1);
        await Assert.That(ta.DeliveredCount).IsEqualTo(1);
    }

    [Test]
    public async Task DropFilter_Drops_MatchingFrames()
    {
        var ta = new LoopbackTransport(MacA);
        var tb = new LoopbackTransport(MacB);
        LoopbackTransport.Pair(ta, tb);
        ta.DropFilter = f => f[0] == 0xFF;

        ta.Send(new byte[] { 0xFF });
        ta.Send(new byte[] { 0x01 });

        await Assert.That(ta.DroppedCount).IsEqualTo(1);
        await Assert.That(tb.PendingRx).IsEqualTo(1);
    }

    [Test]
    public async Task DuplicateFrames_DeliversTwice()
    {
        var ta = new LoopbackTransport(MacA);
        var tb = new LoopbackTransport(MacB);
        LoopbackTransport.Pair(ta, tb);
        ta.DuplicateFrames = true;

        ta.Send(new byte[] { 0x42 });

        await Assert.That(tb.PendingRx).IsEqualTo(2);
        await Assert.That(ta.DeliveredCount).IsEqualTo(2);
    }

    [Test]
    public async Task Receive_DequeuesAllPendingFrames()
    {
        var ta = new LoopbackTransport(MacA);
        var tb = new LoopbackTransport(MacB);
        LoopbackTransport.Pair(ta, tb);

        ta.Send(new byte[] { 1 });
        ta.Send(new byte[] { 2 });
        ta.Send(new byte[] { 3 });

        int count = 0;
        int total = tb.Receive(_ => count++);

        await Assert.That(total).IsEqualTo(3);
        await Assert.That(count).IsEqualTo(3);
        await Assert.That(tb.PendingRx).IsEqualTo(0);
    }
}
