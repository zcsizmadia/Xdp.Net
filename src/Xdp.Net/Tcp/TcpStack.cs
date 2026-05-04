using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Xdp.Net.Core.Protocols;
using Xdp.Net.Core.Xsk;

namespace Xdp.Net.Tcp;

/// <summary>
/// User-space TCP stack backed by AF_XDP.
///
/// <para>
/// Implements the core RFC 793 state machine with:
/// <list type="bullet">
///   <item>Three-way handshake (active and passive open)</item>
///   <item>Sliding send window with retransmission and exponential back-off (RFC 6298)</item>
///   <item>In-order receive buffer with out-of-order segment reassembly</item>
///   <item>Graceful four-way close (FIN exchange)</item>
///   <item>RST handling</item>
///   <item>ARP resolution</item>
/// </list>
/// </para>
///
/// Usage:
/// <code>
/// // Server
/// using var stack = TcpStack.Create(config);
/// stack.OnAccept += conn => {
///     conn.OnData += (c, data) => c.Send(data.Span); // echo
/// };
/// stack.Listen(9000);
/// await stack.RunAsync(cts.Token);
///
/// // Client
/// var conn = await stack.ConnectAsync(remoteEp);
/// conn.Send("Hello"u8);
/// </code>
/// </summary>
public sealed class TcpStack : IDisposable
{
    private readonly IPacketTransport _xsk;
    private readonly TcpStackConfig _cfg;
    private readonly uint _localIpRaw;
    private readonly Mac48 _localMac;

    // Connection table keyed by (srcIp, srcPort, dstIp, dstPort)
    private readonly ConcurrentDictionary<ConnectionKey, TcpConnection> _connections = new();

    // Ports we are passively listening on
    private readonly ConcurrentDictionary<ushort, bool> _listenPorts = new();

    // ARP cache
    private readonly ConcurrentDictionary<uint, Mac48> _arpCache = new();

    // Pending ARP requests (IP → TaskCompletionSource resolving to Mac48)
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<Mac48>> _pendingArp = new();

    private bool _disposed;

    /// <summary>Raised when a new inbound connection reaches ESTABLISHED.</summary>
    public event Action<TcpConnection>? OnAccept;

    private TcpStack(IPacketTransport xsk, TcpStackConfig cfg, uint localIpRaw, Mac48 localMac)
    {
        _xsk        = xsk;
        _cfg        = cfg;
        _localIpRaw = localIpRaw;
        _localMac   = localMac;
    }

    // ── Factory ───────────────────────────────────────────────────────────

    /// <summary>Create a TCP stack bound to the specified interface.</summary>
    public static TcpStack Create(TcpStackConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (cfg.LocalIpAddress is null)
            throw new ArgumentException("LocalIpAddress must be set.", nameof(cfg));

        var xskConfig = new AfXdpConfig
        {
            Interface        = cfg.Interface,
            QueueId          = cfg.QueueId,
            FrameCount       = cfg.FrameCount,
            FrameSize        = cfg.FrameSize,
            FillCompRingSize = cfg.RingSize,
            RxTxRingSize     = cfg.RingSize,
            XdpMode          = cfg.XdpMode,
            CopyMode         = cfg.CopyMode,
            BatchSize        = cfg.BatchSize,
            PollTimeoutMs    = cfg.PollTimeoutMs,
            LocalIpAddress   = cfg.LocalIpAddress
        };

        var xsk = AfXdpSocket.Create(xskConfig);
        uint localIpRaw = IpToUint(cfg.LocalIpAddress);
        Mac48 mac       = ToMac48(xsk.MacAddress);

        return new TcpStack(xsk, cfg, localIpRaw, mac);
    }

    /// <summary>
    /// Create a TCP stack using a custom packet transport (primarily for unit testing).
    /// </summary>
    public static TcpStack CreateWithTransport(IPacketTransport transport, TcpStackConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(cfg);
        if (cfg.LocalIpAddress is null)
            throw new ArgumentException("LocalIpAddress must be set.", nameof(cfg));

        uint localIpRaw = IpToUint(cfg.LocalIpAddress);
        Mac48 mac       = ToMac48(transport.MacAddress);
        return new TcpStack(transport, cfg, localIpRaw, mac);
    }

    // ── Server API ────────────────────────────────────────────────────────

    /// <summary>Start accepting inbound connections on <paramref name="port"/>.</summary>
    public void Listen(ushort port) => _listenPorts[port] = true;

    /// <summary>Start accepting inbound connections on <paramref name="endpoint"/>.</summary>
    /// <remarks>
    /// Only the port is currently honored — the stack listens on its single configured local IP.
    /// </remarks>
    public void Listen(IPEndPoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        Listen((ushort)endpoint.Port);
    }

    /// <summary>Stop accepting inbound connections on <paramref name="port"/>.</summary>
    public void Unlisten(ushort port) => _listenPorts.TryRemove(port, out _);

    /// <summary>
    /// Forcefully terminate a connection by sending RST. Unlike <see cref="Close"/>
    /// this does not wait for the FIN handshake.
    /// </summary>
    public void Abort(TcpConnection conn)
    {
        ArgumentNullException.ThrowIfNull(conn);
        // Send RST with our current SND.NXT and an ACK for what we've received.
        SendRstAck(conn);
        var key = new ConnectionKey(_localIpRaw, (ushort)conn.Local.Port,
                                    IpToUint(conn.Remote.Address), (ushort)conn.Remote.Port);
        RemoveConnection(key, conn);
        conn.State = TcpState.Closed;
        conn.RaiseClosed();
    }

    /// <summary>
    /// Pre-populate the ARP cache (e.g. for unit tests or static neighbour tables).
    /// IP is in host byte order.
    /// </summary>
    public void AddArpEntry(uint ipHost, Mac48 mac)
    {
        _arpCache[ipHost] = mac;
        if (_pendingArp.TryRemove(ipHost, out var tcs))
            tcs.TrySetResult(mac);
    }

    /// <summary>Run all per-connection timers (retransmit, TIME_WAIT). Safe to call on a tick loop.</summary>
    public void Tick()
    {
        TickAllConnections();
        PurgeExpiredConnections();
    }

    // ── Client API ────────────────────────────────────────────────────────

    /// <summary>
    /// Initiate an active TCP connection to <paramref name="remote"/>.
    /// Resolves ARP if needed, sends SYN, and waits until ESTABLISHED or timeout.
    /// </summary>
    public async Task<TcpConnection> ConnectAsync(
        IPEndPoint remote,
        ushort localPort = 0,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(remote);

        if (localPort == 0)
            localPort = AllocEphemeralPort();

        uint remoteIp = IpToUint(remote.Address);
        Mac48 remoteMac = await ResolveArpAsync(remoteIp, ct);

        var local = new IPEndPoint(new IPAddress(UintToBytes(_localIpRaw)), localPort);
        var key   = new ConnectionKey(_localIpRaw, localPort, remoteIp, (ushort)remote.Port);

        uint isn = GenerateIsn();
        var conn = new TcpConnection(local, remote, _localMac, isn,
                                     _cfg.InitialReceiveWindow, 0, _cfg);
        conn.RemoteMac = remoteMac;
        conn.RetransmitSegmentAction = RetransmitSegment;
        conn.TimeWaitDurationMs = _cfg.TimeWaitMs;
        _connections[key] = conn;
        conn.State = TcpState.SynSent;
        EnqueueAndSendControl(conn, TcpFlags.SYN, ReadOnlySpan<byte>.Empty);

        // Wait for ESTABLISHED
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.OnEstablished += _ => tcs.TrySetResult(true);
        conn.OnClosed      += _ => tcs.TrySetException(new IOException("Connection refused or reset."));

        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        await tcs.Task;
        return conn;
    }

    // ── Send ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Send data on an established connection, segmenting at MSS boundaries.
    /// </summary>
    public bool Send(TcpConnection conn, ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(conn);
        if (conn.State != TcpState.Established)
            throw new InvalidOperationException($"Cannot send in state {conn.State}.");

        if (data.IsEmpty) return true;

        int mss   = EffectiveMss(conn);
        int offset = 0;
        bool allQueued = true;

        while (offset < data.Length)
        {
            int segLen = Math.Min(mss, data.Length - offset);
            var segData = data.Slice(offset, segLen).ToArray();

            bool last     = offset + segLen >= data.Length;
            TcpFlags flags = TcpFlags.ACK | (last ? TcpFlags.PSH : TcpFlags.None);

            if (!conn.SendQueue.TryEnqueue(segData, flags, conn.CurrentRtoMs, out var seg))
            {
                allQueued = false;
                break;
            }

            SendSegment(conn, seg.SeqNum, seg.Flags, segData, conn.RecvBuffer.NextExpected);
            offset += segLen;
        }

        return allQueued;
    }

    /// <summary>
    /// Send data and asynchronously wait until the peer acknowledges the entire payload
    /// (or the connection is reset / max retransmits exceeded).
    /// </summary>
    public Task SendAsync(TcpConnection conn, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conn);
        if (conn.State != TcpState.Established)
            throw new InvalidOperationException($"Cannot send in state {conn.State}.");
        if (data.IsEmpty) return Task.CompletedTask;

        uint seqGoal = conn.SendQueue.SndNxt + (uint)data.Length;
        if (!Send(conn, data.Span))
            throw new InvalidOperationException("Send window exhausted.");
        return conn.WaitForAck(seqGoal, ct);
    }

    private int EffectiveMss(TcpConnection conn)
    {
        int peer = conn.PeerMss ?? _cfg.Mss;
        return Math.Min(_cfg.Mss, peer);
    }

    // ── Close ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Initiate a graceful close by sending FIN.
    /// </summary>
    public void Close(TcpConnection conn)
    {
        ArgumentNullException.ThrowIfNull(conn);
        if (conn.State == TcpState.Established)
        {
            conn.State = TcpState.FinWait1;
            EnqueueAndSendControl(conn, TcpFlags.FIN | TcpFlags.ACK, ReadOnlySpan<byte>.Empty);
        }
        else if (conn.State == TcpState.CloseWait)
        {
            conn.State = TcpState.LastAck;
            EnqueueAndSendControl(conn, TcpFlags.FIN | TcpFlags.ACK, ReadOnlySpan<byte>.Empty);
        }
    }

    // ── Receive loop ──────────────────────────────────────────────────────

    /// <summary>
    /// Process one batch of incoming frames. Call from the run loop.
    /// </summary>
    public int ReceiveOnce()
    {
        int processed = 0;
        _xsk.Receive(frame =>
        {
            if (PacketBuilder.TryReadArp(frame, out _, out ArpPacket arp))
            {
                HandleArp(arp);
                return;
            }

            if (!PacketBuilder.TryReadTcp(frame,
                    out EthernetHeader eth, out IPv4Header ip,
                    out TcpHeader tcp, out ReadOnlySpan<byte> options,
                    out ReadOnlySpan<byte> payload))
                return;

            // Learn sender's MAC
            _arpCache[ip.SrcAddr] = eth.Source;

            ProcessTcpSegment(ip, tcp, options, payload);
            processed++;
        });
        return processed;
    }

    /// <summary>
    /// Run the receive loop and retransmit timer until <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        long lastTickMs = Environment.TickCount64;

        while (!ct.IsCancellationRequested)
        {
            int received = ReceiveOnce();

            // Timer tick every 1 ms
            long now = Environment.TickCount64;
            if (now - lastTickMs >= 1)
            {
                TickAllConnections();
                PurgeExpiredConnections();
                lastTickMs = now;
            }

            if (received == 0)
                await Task.Yield();
        }
    }

    // ── TCP segment processing (RFC 793 §3.9) ────────────────────────────

    private void ProcessTcpSegment(in IPv4Header ip, in TcpHeader tcp,
                                   ReadOnlySpan<byte> options,
                                   ReadOnlySpan<byte> payload)
    {
        var key = new ConnectionKey(ip.DstAddr, tcp.DstPort, ip.SrcAddr, tcp.SrcPort);

        if (!_connections.TryGetValue(key, out TcpConnection? conn))
        {
            // No connection: check for passive open (LISTEN state)
            if ((tcp.Flags & TcpFlags.SYN) != 0 &&
                _listenPorts.ContainsKey(tcp.DstPort))
            {
                HandleIncomingSyn(ip, tcp, options);
            }
            else if ((tcp.Flags & TcpFlags.RST) == 0)
            {
                // Send RST for unknown connections that aren't SYN or RST
                SendRst(ip, tcp);
            }
            return;
        }

        // RST handling — abort immediately
        if ((tcp.Flags & TcpFlags.RST) != 0)
        {
            RemoveConnection(key, conn);
            conn.State = TcpState.Closed;
            conn.RaiseClosed();
            return;
        }

        switch (conn.State)
        {
            case TcpState.SynSent:      HandleSynSent(conn, key, ip, tcp, options);      break;
            case TcpState.SynReceived:  HandleSynReceived(conn, key, ip, tcp);           break;
            case TcpState.Established:  HandleEstablished(conn, ip, tcp, payload);       break;
            case TcpState.FinWait1:     HandleFinWait1(conn, key, ip, tcp, payload);     break;
            case TcpState.FinWait2:     HandleFinWait2(conn, key, ip, tcp, payload);     break;
            case TcpState.CloseWait:    HandleEstablished(conn, ip, tcp, payload);       break;
            case TcpState.LastAck:      HandleLastAck(conn, key, ip, tcp);               break;
            case TcpState.Closing:      HandleClosing(conn, key, ip, tcp);               break;
        }

        // Notify any pending SendAsync waiters that SND.UNA may have advanced.
        conn.OnAckAdvanced(conn.SendQueue.SndUna);
    }

    // ── Handshake helpers ─────────────────────────────────────────────────

    private void HandleIncomingSyn(in IPv4Header ip, in TcpHeader tcp,
                                   ReadOnlySpan<byte> options)
    {
        uint remoteIp   = ip.SrcAddr;
        ushort dstPort  = tcp.DstPort;
        ushort srcPort  = tcp.SrcPort;

        // Resolve MAC from ARP cache (should already be populated from the SYN frame)
        if (!_arpCache.TryGetValue(remoteIp, out Mac48 remoteMac))
            return; // drop; we'll get another SYN after ARP completes

        var local  = new IPEndPoint(new IPAddress(UintToBytes(_localIpRaw)), dstPort);
        var remote = new IPEndPoint(new IPAddress(UintToBytes(BEToHost(ip.SrcAddrBE))), srcPort);
        var key    = new ConnectionKey(_localIpRaw, dstPort, remoteIp, srcPort);

        uint isn = GenerateIsn();
        var conn = new TcpConnection(local, remote, _localMac, isn,
                                     _cfg.InitialReceiveWindow, tcp.WindowSize, _cfg);
        conn.RemoteMac = remoteMac;
        conn.RetransmitSegmentAction = RetransmitSegment;
        conn.TimeWaitDurationMs = _cfg.TimeWaitMs;

        // Parse peer's TCP options (MSS)
        if (!options.IsEmpty)
        {
            var opts = TcpOptions.Parse(options);
            if (opts.Mss is ushort peerMss) conn.PeerMss = peerMss;
        }

        _connections[key] = conn;
        conn.State = TcpState.SynReceived;

        // Initialize RCV.NXT to peer's ISN + 1 (SYN consumes one sequence number)
        conn.RecvBuffer.Reset(tcp.SeqNum + 1);

        // Send SYN-ACK
        SendSynAck(conn, tcp.SeqNum + 1);
    }

    private void HandleSynSent(TcpConnection conn, ConnectionKey key,
                                in IPv4Header ip, in TcpHeader tcp,
                                ReadOnlySpan<byte> options)
    {
        if ((tcp.Flags & (TcpFlags.SYN | TcpFlags.ACK)) != (TcpFlags.SYN | TcpFlags.ACK))
            return;

        // Parse peer's TCP options (MSS)
        if (!options.IsEmpty)
        {
            var opts = TcpOptions.Parse(options);
            if (opts.Mss is ushort peerMss) conn.PeerMss = peerMss;
        }

        // Acknowledge our SYN
        conn.SendQueue.Acknowledge(tcp.AckNum, tcp.WindowSize);
        conn.OnAckAdvanced(conn.SendQueue.SndUna);

        // RCV.NXT = peer's ISN + 1
        conn.RecvBuffer.Reset(tcp.SeqNum + 1);

        conn.State = TcpState.Established;

        // Send ACK to complete handshake
        SendAck(conn, tcp.SeqNum + 1);
        conn.RaiseEstablished();
    }

    private void HandleSynReceived(TcpConnection conn, ConnectionKey key,
                                   in IPv4Header ip, in TcpHeader tcp)
    {
        if ((tcp.Flags & TcpFlags.ACK) == 0)
            return;

        conn.SendQueue.Acknowledge(tcp.AckNum, tcp.WindowSize);
        conn.State = TcpState.Established;
        conn.RaiseEstablished();
        OnAccept?.Invoke(conn);
    }

    private void HandleEstablished(TcpConnection conn, in IPv4Header ip,
                                   in TcpHeader tcp, ReadOnlySpan<byte> payload)
    {
        // Process ACK
        if ((tcp.Flags & TcpFlags.ACK) != 0)
            conn.SendQueue.Acknowledge(tcp.AckNum, tcp.WindowSize);

        // Deliver data
        if (!payload.IsEmpty)
        {
            var (data, len) = conn.RecvBuffer.Insert(tcp.SeqNum, payload);
            conn.RaiseData(data ?? [], len);
            // Send cumulative ACK
            SendAck(conn, conn.RecvBuffer.NextExpected);
        }

        // Handle FIN (peer initiates close)
        if ((tcp.Flags & TcpFlags.FIN) != 0)
        {
            conn.RecvBuffer.Insert(tcp.SeqNum + (uint)payload.Length,
                                   ReadOnlySpan<byte>.Empty); // FIN consumes 1 seq
            SendAck(conn, conn.RecvBuffer.NextExpected + 1);
            conn.State = TcpState.CloseWait;
        }
    }

    private void HandleFinWait1(TcpConnection conn, ConnectionKey key,
                                 in IPv4Header ip, in TcpHeader tcp,
                                 ReadOnlySpan<byte> payload)
    {
        if ((tcp.Flags & TcpFlags.ACK) != 0)
            conn.SendQueue.Acknowledge(tcp.AckNum, tcp.WindowSize);

        if (!payload.IsEmpty)
        {
            var (data, len) = conn.RecvBuffer.Insert(tcp.SeqNum, payload);
            conn.RaiseData(data ?? [], len);
            SendAck(conn, conn.RecvBuffer.NextExpected);
        }

        if ((tcp.Flags & TcpFlags.FIN) != 0)
        {
            SendAck(conn, conn.RecvBuffer.NextExpected + 1);

            // Simultaneous close → CLOSING; normal close path → FIN-WAIT-2 then TIME-WAIT
            if (conn.SendQueue.SndUna == conn.SendQueue.SndNxt)
            {
                conn.EnterTimeWait();
            }
            else
            {
                conn.State = TcpState.Closing;
            }
        }
        else if (conn.SendQueue.SndUna == conn.SendQueue.SndNxt)
        {
            conn.State = TcpState.FinWait2;
        }
    }

    private void HandleFinWait2(TcpConnection conn, ConnectionKey key,
                                 in IPv4Header ip, in TcpHeader tcp,
                                 ReadOnlySpan<byte> payload)
    {
        if (!payload.IsEmpty)
        {
            var (data, len) = conn.RecvBuffer.Insert(tcp.SeqNum, payload);
            conn.RaiseData(data ?? [], len);
            SendAck(conn, conn.RecvBuffer.NextExpected);
        }

        if ((tcp.Flags & TcpFlags.FIN) != 0)
        {
            SendAck(conn, conn.RecvBuffer.NextExpected + 1);
            conn.EnterTimeWait();
        }
    }

    private void HandleLastAck(TcpConnection conn, ConnectionKey key,
                                in IPv4Header ip, in TcpHeader tcp)
    {
        if ((tcp.Flags & TcpFlags.ACK) != 0)
        {
            conn.SendQueue.Acknowledge(tcp.AckNum, tcp.WindowSize);
            RemoveConnection(key, conn);
            conn.State = TcpState.Closed;
            conn.RaiseClosed();
        }
    }

    private void HandleClosing(TcpConnection conn, ConnectionKey key,
                                in IPv4Header ip, in TcpHeader tcp)
    {
        if ((tcp.Flags & TcpFlags.ACK) != 0 &&
            conn.SendQueue.SndUna == conn.SendQueue.SndNxt)
        {
            conn.EnterTimeWait();
        }
    }

    // ── Segment transmission ──────────────────────────────────────────────

    private void SendSynAck(TcpConnection conn, uint ackNum)
    {
        conn.SendQueue.TryEnqueue([], TcpFlags.SYN | TcpFlags.ACK,
                                  conn.CurrentRtoMs, out var seg);
        // Include MSS option in SYN-ACK
        Span<byte> opts = stackalloc byte[40];
        int optsLen = _cfg.EnableMssOption
            ? TcpOptions.WriteSynOptions(opts, (ushort)_cfg.Mss)
            : 0;
        SendSegmentWithOptions(conn, seg.SeqNum, seg.Flags, opts.Slice(0, optsLen),
                               ReadOnlySpan<byte>.Empty, ackNum);
    }

    private void SendAck(TcpConnection conn, uint ackNum)
    {
        Span<byte> frame = stackalloc byte[
            EthernetHeader.Size + IPv4Header.Size + TcpHeader.MinSize];
        int len = PacketBuilder.WriteTcp(
            frame,
            conn.LocalMac, conn.RemoteMac,
            _localIpRaw, IpToUint(conn.Remote.Address),
            (ushort)conn.Local.Port, (ushort)conn.Remote.Port,
            conn.SendQueue.SndNxt, ackNum,
            TcpFlags.ACK, conn.RcvWnd,
            ReadOnlySpan<byte>.Empty);
        _xsk.Send(frame.Slice(0, len));
    }

    private void EnqueueAndSendControl(TcpConnection conn, TcpFlags flags,
                                        ReadOnlySpan<byte> payload)
    {
        byte[] data = payload.IsEmpty ? [] : payload.ToArray();
        conn.SendQueue.TryEnqueue(data, flags, conn.CurrentRtoMs, out var seg);
        uint ackNum = conn.RecvBuffer.NextExpected;

        // For initial SYN (active open), include the MSS option
        if (flags == TcpFlags.SYN && _cfg.EnableMssOption)
        {
            Span<byte> opts = stackalloc byte[40];
            int optsLen = TcpOptions.WriteSynOptions(opts, (ushort)_cfg.Mss);
            SendSegmentWithOptions(conn, seg.SeqNum, flags, opts.Slice(0, optsLen), data, ackNum);
        }
        else
        {
            SendSegment(conn, seg.SeqNum, flags, data, ackNum);
        }
    }

    private void SendSegmentWithOptions(TcpConnection conn, uint seqNum, TcpFlags flags,
                                        ReadOnlySpan<byte> options, ReadOnlySpan<byte> payload,
                                        uint ackNum)
    {
        int hdrLen = TcpHeader.MinSize + options.Length;
        int frameLen = EthernetHeader.Size + IPv4Header.Size + hdrLen + payload.Length;
        Span<byte> frame = frameLen <= 1514 ? stackalloc byte[frameLen] : new byte[frameLen];

        PacketBuilder.WriteTcp(
            frame,
            conn.LocalMac, conn.RemoteMac,
            _localIpRaw, IpToUint(conn.Remote.Address),
            (ushort)conn.Local.Port, (ushort)conn.Remote.Port,
            seqNum, ackNum,
            flags, conn.RcvWnd,
            options, payload);
        _xsk.Send(frame.Slice(0, frameLen));
    }

    private void SendSegment(TcpConnection conn, uint seqNum, TcpFlags flags,
                              ReadOnlySpan<byte> payload, uint ackNum = 0)
    {
        int frameLen = EthernetHeader.Size + IPv4Header.Size + TcpHeader.MinSize + payload.Length;
        Span<byte> frame = frameLen <= 1514
            ? stackalloc byte[frameLen]
            : new byte[frameLen]; // heap only for jumbo

        PacketBuilder.WriteTcp(
            frame,
            conn.LocalMac, conn.RemoteMac,
            _localIpRaw, IpToUint(conn.Remote.Address),
            (ushort)conn.Local.Port, (ushort)conn.Remote.Port,
            seqNum, ackNum,
            flags, conn.RcvWnd,
            payload);
        _xsk.Send(frame.Slice(0, frameLen));
    }

    private void RetransmitSegment(TcpConnection conn, UnackedSegment seg)
        => SendSegment(conn, seg.SeqNum, seg.Flags, seg.Data,
                       conn.RecvBuffer.NextExpected);

    private void SendRst(in IPv4Header ip, in TcpHeader tcp)
    {
        if (!_arpCache.TryGetValue(ip.SrcAddr, out Mac48 mac))
            return;

        Span<byte> frame = stackalloc byte[
            EthernetHeader.Size + IPv4Header.Size + TcpHeader.MinSize];
        PacketBuilder.WriteTcp(
            frame,
            _localMac, mac,
            ip.DstAddr, ip.SrcAddr,
            tcp.DstPort, tcp.SrcPort,
            tcp.AckNum, tcp.SeqNum + 1,
            TcpFlags.RST | TcpFlags.ACK,
            0,
            ReadOnlySpan<byte>.Empty);
        _xsk.Send(frame);
    }

    private void SendRstAck(TcpConnection conn)
    {
        Span<byte> frame = stackalloc byte[
            EthernetHeader.Size + IPv4Header.Size + TcpHeader.MinSize];
        int len = PacketBuilder.WriteTcp(
            frame,
            conn.LocalMac, conn.RemoteMac,
            _localIpRaw, IpToUint(conn.Remote.Address),
            (ushort)conn.Local.Port, (ushort)conn.Remote.Port,
            conn.SendQueue.SndNxt, conn.RecvBuffer.NextExpected,
            TcpFlags.RST | TcpFlags.ACK, 0,
            ReadOnlySpan<byte>.Empty);
        _xsk.Send(frame.Slice(0, len));
    }

    // ── ARP ───────────────────────────────────────────────────────────────

    private void HandleArp(in ArpPacket arp)
    {
        _arpCache[arp.SenderIp] = arp.SenderMac;

        // Resolve pending tasks
        if (_pendingArp.TryRemove(arp.SenderIp, out var tcs))
            tcs.TrySetResult(arp.SenderMac);

        if (arp.Oper == ArpPacket.OperRequest && arp.TargetIp == _localIpRaw)
        {
            Span<byte> frame = stackalloc byte[EthernetHeader.Size + ArpPacket.Size];
            PacketBuilder.WriteArpReply(frame, _localMac, _localIpRaw,
                                        arp.SenderMac, arp.SenderIp);
            _xsk.Send(frame);
        }
    }

    private async Task<Mac48> ResolveArpAsync(uint targetIp, CancellationToken ct)
    {
        if (_arpCache.TryGetValue(targetIp, out Mac48 mac))
            return mac;

        var tcs = _pendingArp.GetOrAdd(targetIp,
            _ => new TaskCompletionSource<Mac48>(TaskCreationOptions.RunContinuationsAsynchronously));

        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

        // Send ARP request
        Span<byte> frame = stackalloc byte[EthernetHeader.Size + ArpPacket.Size];
        PacketBuilder.WriteArpReply(frame, _localMac, _localIpRaw, Mac48.Broadcast, targetIp);
        ref ArpPacket req = ref System.Runtime.InteropServices.MemoryMarshal
            .AsRef<ArpPacket>(frame.Slice(EthernetHeader.Size));
        req.Oper      = ArpPacket.OperRequest;
        req.TargetMac = default;
        _xsk.Send(frame);

        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    // ── Timers / maintenance ──────────────────────────────────────────────

    private void TickAllConnections()
    {
        foreach (var conn in _connections.Values)
            conn.Tick();
    }

    private void PurgeExpiredConnections()
    {
        foreach (var (key, conn) in _connections)
        {
            if (conn.IsTimeWaitExpired())
                RemoveConnection(key, conn);
        }
    }

    private void RemoveConnection(ConnectionKey key, TcpConnection conn)
    {
        _connections.TryRemove(key, out _);
        conn.Dispose();
    }

    // ── Port allocation ───────────────────────────────────────────────────

    private ushort _nextEphemeral = 49152;
    private readonly object _portLock = new();

    private ushort AllocEphemeralPort()
    {
        lock (_portLock)
        {
            ushort p = _nextEphemeral++;
            if (_nextEphemeral > 65535)
                _nextEphemeral = 49152;
            return p;
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static uint IpToUint(IPAddress ip)
    {
        Span<byte> b = stackalloc byte[4];
        ip.TryWriteBytes(b, out _);
        return BinaryPrimitives.ReadUInt32BigEndian(b);
    }

    private static byte[] UintToBytes(uint ip)
        => [(byte)(ip >> 24), (byte)(ip >> 16), (byte)(ip >> 8), (byte)ip];

    // ip.SrcAddrBE is already big-endian uint; SrcAddr is host-order
    private static uint BEToHost(uint be) => BinaryPrimitives.ReverseEndianness(be);

    private static Mac48 ToMac48(PhysicalAddress pa)
    {
        byte[] b = pa.GetAddressBytes();
        if (b.Length < 6) return default;
        return new Mac48(b[0], b[1], b[2], b[3], b[4], b[5]);
    }

    private static uint GenerateIsn()
    {
        Span<byte> buf = stackalloc byte[4];
        RandomNumberGenerator.Fill(buf);
        return BinaryPrimitives.ReadUInt32LittleEndian(buf);
    }

    // ── Disposal ─────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var conn in _connections.Values)
            conn.Dispose();

        _xsk.Dispose();
    }

    // ── Inner types ───────────────────────────────────────────────────────

    private readonly record struct ConnectionKey(
        uint LocalIp, ushort LocalPort, uint RemoteIp, ushort RemotePort);
}
