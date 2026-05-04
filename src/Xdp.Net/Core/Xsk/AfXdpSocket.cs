using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xdp.Net.Core.Native;

namespace Xdp.Net.Core.Xsk;

/// <summary>
/// Represents a bound AF_XDP socket attached to a single hardware queue of a
/// network interface. Provides the core send/receive loop used by both the UDP
/// and TCP stacks.
///
/// <para>
/// Lifetime: create → use (send/receive) → dispose. Not thread-safe for send
/// and receive concurrently from multiple threads; use one socket per thread or
/// synchronise externally.
/// </para>
/// </summary>
public sealed unsafe class AfXdpSocket : IPacketTransport
{
    private readonly AfXdpConfig _config;
    private readonly Umem _umem;
    private nint _xskHandle;

    // RX / TX rings
    private XskRingCons _rxRing;
    private XskRingProd _txRing;

    // Local addressing (populated from the NIC)
    private readonly PhysicalAddress _mac;
    private readonly IPAddress? _localIp;

    private bool _disposed;

    // ── Construction ─────────────────────────────────────────────────────

    private AfXdpSocket(AfXdpConfig config, Umem umem, nint xskHandle,
                        XskRingCons rxRing, XskRingProd txRing,
                        PhysicalAddress mac)
    {
        _config    = config;
        _umem      = umem;
        _xskHandle = xskHandle;
        _rxRing    = rxRing;
        _txRing    = txRing;
        _mac       = mac;
        _localIp   = config.LocalIpAddress;
    }

    /// <summary>
    /// Create and bind an AF_XDP socket to the specified interface and queue.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">Thrown on non-Linux platforms.</exception>
    /// <exception cref="InvalidOperationException">Thrown when UMEM or socket creation fails.</exception>
    public static AfXdpSocket Create(AfXdpConfig config)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            throw new PlatformNotSupportedException("AF_XDP is only supported on Linux.");

        NativeLoader.Initialize();

        var umem = Umem.Create(config);

        XskSocketConfig sockCfg = new()
        {
            RxSize       = config.RxTxRingSize,
            TxSize       = config.RxTxRingSize,
            LibbpfFlags  = 0,
            XdpFlags     = config.XdpMode,
            BindFlags    = (ushort)(config.CopyMode | XdpFlags.XDP_USE_NEED_WAKEUP)
        };

        XskRingCons rxRing = default;
        XskRingProd txRing = default;

        int rc = LibXdp.SocketCreate(
            out nint xskHandle,
            config.Interface,
            config.QueueId,
            umem.Handle,
            &rxRing,
            &txRing,
            &sockCfg);

        if (rc != 0)
        {
            umem.Dispose();
            throw new InvalidOperationException(
                $"xsk_socket__create failed on interface '{config.Interface}' " +
                $"queue {config.QueueId}: error {-rc}. " +
                "Ensure the process has CAP_NET_ADMIN / CAP_SYS_ADMIN capabilities " +
                "and the interface exists.");
        }

        // Prime the fill ring with half the available frames so the kernel can
        // immediately DMA incoming packets into them.
        var socket = new AfXdpSocket(config, umem, xskHandle, rxRing, txRing,
                                     GetMacAddress(config.Interface));
        socket.PrimeFillRing();
        return socket;
    }

    // ── Public properties ─────────────────────────────────────────────────

    /// <summary>MAC address of the bound network interface.</summary>
    public PhysicalAddress MacAddress => _mac;

    /// <summary>Local IPv4 address configured for this socket.</summary>
    public IPAddress? LocalIpAddress => _localIp;

    /// <summary>The socket file descriptor. Pass to epoll/poll for readiness.</summary>
    public int FileDescriptor => LibXdp.SocketFd(_xskHandle);

    /// <summary>Underlying UMEM. Advanced use: share UMEM across sockets.</summary>
    internal Umem Umem => _umem;

    // ── Receive ───────────────────────────────────────────────────────────

    /// <summary>
    /// Poll the RX ring for incoming packets, invoking <paramref name="handler"/> for
    /// each received packet. The span passed to the handler is only
    /// valid for the duration of the callback — copy data out if you need to keep it.
    ///
    /// Returns the number of packets processed.
    /// </summary>
    public int Receive(PacketHandler handler)
    {
        fixed (XskRingCons* rx = &_rxRing)
        fixed (XskRingCons* comp = &_umem.CompRing)
        {
            uint idx = 0;
            uint rcvd = RingConsumer.Peek(rx, (uint)_config.BatchSize, out idx);

            if (rcvd == 0)
            {
                MaybePoll(POLLIN);
                return 0;
            }

            for (uint i = 0; i < rcvd; i++)
            {
                XdpDesc* desc = RingConsumer.RxDesc(rx, idx + i);
                Span<byte> frame = new(_umem.GetFramePtr(desc->Addr), (int)desc->Len);
                handler(frame);
                // Return frame to fill ring after processing
            }

            RingConsumer.Release(rx, rcvd);
            ReplenishFillRing(rcvd);
            DrainCompletionRing(comp);

            return (int)rcvd;
        }
    }

    // ── Send ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Send a raw Ethernet frame. The library copies <paramref name="frameData"/> into
    /// a free UMEM frame and enqueues it on the TX ring.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the frame was enqueued; <c>false</c> if no free UMEM frames or
    /// TX ring slots are available.
    /// </returns>
    public bool Send(ReadOnlySpan<byte> frameData)
    {
        if (frameData.Length == 0 || frameData.Length > (int)_umem.FrameSize)
            return false;

        if (!_umem.TryAllocFrame(out ulong addr))
            return false;

        // Copy payload into the UMEM frame
        byte* dst = _umem.GetFramePtr(addr);
        frameData.CopyTo(new Span<byte>(dst, frameData.Length));

        fixed (XskRingProd* tx = &_txRing)
        {
            uint reserved = RingProducer.Reserve(tx, 1, out uint idx);
            if (reserved == 0)
            {
                _umem.FreeFrame(addr);
                return false;
            }

            XdpDesc* desc = RingProducer.TxDesc(tx, idx);
            desc->Addr    = addr;
            desc->Len     = (uint)frameData.Length;
            desc->Options = 0;

            RingProducer.Submit(tx, 1);

            // Kick the kernel TX path when required
            if (RingProducer.NeedsWakeup(tx))
                KickTx();
        }

        return true;
    }

    // ── Internal helpers ──────────────────────────────────────────────────

    /// <summary>
    /// Prime the fill ring at startup with the first half of the available frames,
    /// giving the kernel slots to receive into immediately.
    /// </summary>
    private void PrimeFillRing()
    {
        uint count = _config.FillCompRingSize / 2;
        fixed (XskRingProd* fill = &_umem.FillRing)
        {
            uint reserved = RingProducer.Reserve(fill, count, out uint idx);
            for (uint i = 0; i < reserved; i++)
            {
                if (_umem.TryAllocFrame(out ulong frameAddr))
                    *RingProducer.FillAddr(fill, idx + i) = frameAddr;
            }
            RingProducer.Submit(fill, reserved);
        }
    }

    /// <summary>
    /// Add <paramref name="count"/> free frames back to the fill ring after RX processing.
    /// </summary>
    private void ReplenishFillRing(uint count)
    {
        fixed (XskRingProd* fill = &_umem.FillRing)
        {
            uint reserved = RingProducer.Reserve(fill, count, out uint idx);
            uint added = 0;
            for (uint i = 0; i < reserved; i++)
            {
                if (_umem.TryAllocFrame(out ulong frameAddr))
                {
                    *RingProducer.FillAddr(fill, idx + i) = frameAddr;
                    added++;
                }
                else break;
            }
            if (added > 0)
                RingProducer.Submit(fill, added);
        }
    }

    /// <summary>
    /// Return TX-completed UMEM frames to the free pool by draining the completion ring.
    /// </summary>
    private void DrainCompletionRing(XskRingCons* comp)
    {
        uint idx = 0;
        uint completed = RingConsumer.Peek(comp, (uint)_config.BatchSize, out idx);
        for (uint i = 0; i < completed; i++)
            _umem.FreeFrame(*RingConsumer.CompAddr(comp, idx + i));
        if (completed > 0)
            RingConsumer.Release(comp, completed);
    }

    private const short POLLIN  = 0x0001;
    private const short POLLOUT = 0x0004;

    private void MaybePoll(short events)
    {
        PollFd pfd = new()
        {
            Fd     = LibXdp.SocketFd(_xskHandle),
            Events = events
        };
        LibC.Poll(&pfd, 1, _config.PollTimeoutMs);
    }

    /// <summary>
    /// Wake up the kernel TX thread via a no-op sendto().
    /// Required when <c>XDP_USE_NEED_WAKEUP</c> is set and the need-wakeup flag fires.
    /// </summary>
    private void KickTx()
    {
        int fd = LibXdp.SocketFd(_xskHandle);
        LibC.SendTo(fd, null, 0, LibC.MSG_DONTWAIT, null, 0);
    }

    // ── MAC address retrieval ─────────────────────────────────────────────

    private static PhysicalAddress GetMacAddress(string ifname)
    {
        // Use managed NetworkInterface first (no privilege needed)
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.Name == ifname)
                return nic.GetPhysicalAddress();
        }
        return PhysicalAddress.None;
    }

    // ── Disposal ─────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_xskHandle != nint.Zero)
        {
            LibXdp.SocketDelete(_xskHandle);
            _xskHandle = nint.Zero;
        }

        _umem.Dispose();
    }
}
