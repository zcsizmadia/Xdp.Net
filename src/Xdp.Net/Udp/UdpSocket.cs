using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using Xdp.Net.Core.Protocols;
using Xdp.Net.Core.Xsk;

namespace Xdp.Net.Udp;

/// <summary>
/// A high-performance user-space UDP socket backed by AF_XDP.
///
/// Usage pattern:
/// <code>
/// var config = new UdpSocketConfig { Interface = "eth0", LocalPort = 9000, ... };
/// using var socket = UdpSocket.Create(config);
/// socket.OnReceive += (ep, data) => Console.WriteLine($"From {ep}: {data.Length} bytes");
/// await socket.RunAsync(cts.Token);
/// </code>
/// </summary>
public sealed class UdpSocket : IDisposable
{
    private readonly IPacketTransport _xsk;
    private readonly UdpSocketConfig _config;
    private readonly uint _localIpRaw;
    private readonly Mac48 _localMac;

    // ARP table: IP → MAC (populated on first send or from received ARPs)
    private readonly ArpTable _arp;

    private bool _disposed;

    /// <summary>
    /// Raised for every received UDP datagram addressed to our IP:port.
    /// The span is only valid inside the handler;
    /// copy data if you need to hold it beyond the callback.
    /// </summary>
    public event UdpReceiveHandler? OnReceive;

    /// <summary>Delegate for received UDP datagrams.</summary>
    public delegate void UdpReceiveHandler(IPEndPoint remoteEndpoint, ReadOnlySpan<byte> data);

    private UdpSocket(IPacketTransport xsk, UdpSocketConfig config,
                      uint localIpRaw, Mac48 localMac)
    {
        _xsk        = xsk;
        _config     = config;
        _localIpRaw = localIpRaw;
        _localMac   = localMac;
        _arp        = new ArpTable();
    }

    // ── Factory ───────────────────────────────────────────────────────────

    /// <summary>Create and bind a UDP socket on the specified interface.</summary>
    public static UdpSocket Create(UdpSocketConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.LocalIpAddress is null)
        {
            throw new ArgumentException("LocalIpAddress must be set.", nameof(config));
        }

        var xskConfig = new AfXdpConfig
        {
            Interface      = config.Interface,
            QueueId        = config.QueueId,
            FrameCount     = config.FrameCount,
            FrameSize      = config.FrameSize,
            FillCompRingSize = config.RingSize,
            RxTxRingSize   = config.RingSize,
            XdpMode        = config.XdpMode,
            CopyMode       = config.CopyMode,
            BatchSize      = config.BatchSize,
            PollTimeoutMs  = config.PollTimeoutMs,
            LocalIpAddress = config.LocalIpAddress
        };

        var xsk = AfXdpSocket.Create(xskConfig);
        uint localIpRaw = IpToUint(config.LocalIpAddress);
        Mac48 mac = ToMac48(xsk.MacAddress);

        return new UdpSocket(xsk, config, localIpRaw, mac);
    }

    /// <summary>
    /// Create a UDP socket using a custom packet transport (primarily for unit testing).
    /// The caller is responsible for ensuring the transport's MAC matches the local IP
    /// and for disposing the transport (which happens via <see cref="Dispose"/>).
    /// </summary>
    public static UdpSocket CreateWithTransport(IPacketTransport transport, UdpSocketConfig config)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(config);
        if (config.LocalIpAddress is null)
        {
            throw new ArgumentException("LocalIpAddress must be set.", nameof(config));
        }

        uint localIpRaw = IpToUint(config.LocalIpAddress);
        Mac48 mac = ToMac48(transport.MacAddress);
        return new UdpSocket(transport, config, localIpRaw, mac);
    }

    // ── Send ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Send a UDP datagram to <paramref name="remote"/>.
    /// Requires that the destination MAC is known (via ARP) or that the
    /// <paramref name="remote"/> IP is on the same subnet.
    /// </summary>
    /// <returns><c>true</c> if the frame was enqueued; <c>false</c> if no free TX slot.</returns>
    public bool SendTo(IPEndPoint remote, ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(remote);

        uint dstIp = IpToUint(remote.Address);

        if (!_arp.TryGet(dstIp, out Mac48 dstMac))
        {
            // MAC unknown: send ARP request and drop this datagram.
            // The caller should retry after a short delay.
            SendArpRequest(dstIp);
            return false;
        }

        // Frame buffer on the stack (max Ethernet frame = 1514 bytes for standard MTU)
        Span<byte> frame = stackalloc byte[1514];
        int len = PacketBuilder.WriteUdp(
            frame,
            _localMac, dstMac,
            _localIpRaw, dstIp,
            (ushort)_config.LocalPort, (ushort)remote.Port,
            data);

        return _xsk.Send(frame[..len]);
    }

    /// <summary>
    /// Convenience overload: send to an IP string and port.
    /// </summary>
    public bool SendTo(string remoteIp, int remotePort, ReadOnlySpan<byte> data)
        => SendTo(new IPEndPoint(IPAddress.Parse(remoteIp), remotePort), data);

    // ── Receive loop ──────────────────────────────────────────────────────

    /// <summary>
    /// Process up to one batch of received frames. Call in a tight loop or from a
    /// dedicated thread. Returns the number of UDP datagrams dispatched.
    /// </summary>
    public int ReceiveOnce()
    {
        int dispatched = 0;
        _xsk.Receive(frame =>
        {
            if (PacketBuilder.TryReadArp(frame, out _, out ArpPacket arp))
            {
                HandleArp(arp);
                return;
            }

            if (!PacketBuilder.TryReadUdp(frame,
                    out EthernetHeader eth, out IPv4Header ip,
                    out UdpHeader udp, out ReadOnlySpan<byte> payload))
            {
                return;
            }

            // Learn the sender's MAC
            _arp.AddOrUpdate(ip.SrcAddr, eth.Source);

            // Deliver only datagrams addressed to our IP and configured port(s)
            if (ip.DstAddr != _localIpRaw && ip.DstAddr != 0xFFFFFFFF) // also accept broadcast
            {
                return;
            }

            if (_config.LocalPort != 0 && udp.DstPort != _config.LocalPort)
            {
                return;
            }

            var remote = new IPEndPoint(new IPAddress(BEToHostBytes(ip.SrcAddrBE)), udp.SrcPort);
            OnReceive?.Invoke(remote, payload);
            dispatched++;
        });
        return dispatched;
    }

    /// <summary>
    /// Run the receive loop until <paramref name="cancellationToken"/> is cancelled.
    /// Yields the thread when no packets are available to avoid busy-spinning at 100% CPU.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            int received = ReceiveOnce();
            if (received == 0)
            {
                await Task.Yield(); // back-off to avoid hot-spin
            }
        }
    }

    // ── ARP ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Manually add an ARP entry. Use this to pre-populate the gateway MAC.
    /// </summary>
    public void AddArpEntry(IPAddress ip, PhysicalAddress mac)
        => _arp.AddOrUpdate(IpToUint(ip), ToMac48(mac));

    private void HandleArp(in ArpPacket arp)
    {
        // Learn the sender
        _arp.AddOrUpdate(arp.SenderIp, arp.SenderMac);

        // If this is an ARP request for our IP, send a reply
        if (arp.Oper == ArpPacket.OperRequest && arp.TargetIp == _localIpRaw)
        {
            Span<byte> frame = stackalloc byte[EthernetHeader.Size + ArpPacket.Size];
            PacketBuilder.WriteArpReply(frame, _localMac, _localIpRaw, arp.SenderMac, arp.SenderIp);
            _xsk.Send(frame);
        }
    }

    private void SendArpRequest(uint targetIp)
    {
        Span<byte> frame = stackalloc byte[EthernetHeader.Size + ArpPacket.Size];
        PacketBuilder.WriteArpReply(
            frame,
            _localMac, _localIpRaw,
            Mac48.Broadcast, targetIp);
        // rewrite oper to request
        ref ArpPacket arp = ref System.Runtime.InteropServices.MemoryMarshal
            .AsRef<ArpPacket>(frame[EthernetHeader.Size..]);
        arp.Oper = ArpPacket.OperRequest;
        arp.TargetMac = default; // zeros for request
        _xsk.Send(frame);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static uint IpToUint(IPAddress ip)
    {
        Span<byte> b = stackalloc byte[4];
        ip.TryWriteBytes(b, out _);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b);
    }

    private static byte[] BEToHostBytes(uint ipBE)
    {
        // ipBE holds the uint as read from big-endian bytes on a little-endian host,
        // so the wire bytes are the LE byte representation of ipBE.
        return [(byte)ipBE, (byte)(ipBE >> 8), (byte)(ipBE >> 16), (byte)(ipBE >> 24)];
    }

    private static Mac48 ToMac48(PhysicalAddress pa)
    {
        byte[] b = pa.GetAddressBytes();
        return b.Length < 6 ? default : new Mac48(b[0], b[1], b[2], b[3], b[4], b[5]);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _xsk.Dispose();
    }
}
