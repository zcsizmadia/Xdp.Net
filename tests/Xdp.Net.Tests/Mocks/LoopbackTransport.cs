using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using Xdp.Net.Core.Xsk;

namespace Xdp.Net.Tests.Mocks;

/// <summary>
/// In-memory <see cref="IPacketTransport"/> implementation that pairs two ends
/// of a virtual wire. Frames sent on one end appear on the other end's RX queue.
/// Used to unit-test the UDP and TCP stacks without requiring AF_XDP/Linux.
///
/// <para>Optional drop / duplicate / latency hooks make it easy to test
/// retransmission, out-of-order delivery and ARP fallback.</para>
/// </summary>
public sealed class LoopbackTransport : IPacketTransport
{
    private readonly Queue<byte[]> _rx = new();
    private readonly object _gate = new();

    /// <summary>The transport this one transmits to. Set after construction via <see cref="Pair"/>.</summary>
    public LoopbackTransport? Peer { get; private set; }

    /// <inheritdoc/>
    public PhysicalAddress MacAddress { get; }

    /// <summary>If set, frames matching this filter are dropped before reaching the peer's RX queue.</summary>
    public Func<byte[], bool>? DropFilter { get; set; }

    /// <summary>If true, every sent frame is duplicated on the peer.</summary>
    public bool DuplicateFrames { get; set; }

    /// <summary>Number of frames sent (including duplicates and dropped frames).</summary>
    public int SentCount { get; private set; }

    /// <summary>Number of frames the peer received (delivered).</summary>
    public int DeliveredCount { get; private set; }

    /// <summary>Number of frames dropped by <see cref="DropFilter"/>.</summary>
    public int DroppedCount { get; private set; }

    /// <summary>Construct a transport with the specified MAC address.</summary>
    public LoopbackTransport(PhysicalAddress mac)
    {
        MacAddress = mac;
    }

    /// <summary>Pair two transports together (their RX/TX become each other's mirrors).</summary>
    public static void Pair(LoopbackTransport a, LoopbackTransport b)
    {
        a.Peer = b;
        b.Peer = a;
    }

    /// <inheritdoc/>
    public bool Send(ReadOnlySpan<byte> frameData)
    {
        if (Peer is null) return false;
        SentCount++;

        byte[] copy = frameData.ToArray();
        if (DropFilter is not null && DropFilter(copy))
        {
            DroppedCount++;
            return true; // accepted but dropped on the wire
        }

        Peer.EnqueueRx(copy);
        DeliveredCount++;

        if (DuplicateFrames)
        {
            Peer.EnqueueRx((byte[])copy.Clone());
            DeliveredCount++;
        }
        return true;
    }

    private void EnqueueRx(byte[] frame)
    {
        lock (_gate) _rx.Enqueue(frame);
    }

    /// <inheritdoc/>
    public int Receive(PacketHandler handler)
    {
        int count = 0;
        while (true)
        {
            byte[]? frame;
            lock (_gate)
            {
                if (_rx.Count == 0) break;
                frame = _rx.Dequeue();
            }
            handler(frame);
            count++;
        }
        return count;
    }

    /// <summary>Number of frames currently waiting in the RX queue.</summary>
    public int PendingRx { get { lock (_gate) return _rx.Count; } }

    /// <inheritdoc/>
    public void Dispose() { /* nothing to do */ }
}
