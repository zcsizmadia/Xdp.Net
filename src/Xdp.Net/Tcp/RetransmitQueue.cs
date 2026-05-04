using System;
using System.Collections.Generic;
using Xdp.Net.Core.Protocols;

namespace Xdp.Net.Tcp;

/// <summary>
/// A segment waiting for acknowledgement in the retransmit queue.
/// </summary>
internal sealed class UnackedSegment
{
    internal uint          SeqNum;
    internal byte[]        Data;           // TCP payload (may be empty for control segs)
    internal TcpFlags      Flags;
    internal long          SentAtMs;       // Environment.TickCount64 at original send
    internal long          RetransmitAt;   // Environment.TickCount64 deadline for next resend
    internal int           RetransmitCount;
    internal int           RtoMs;          // current RTO for this segment (doubles on each retry)

    internal UnackedSegment(uint seqNum, byte[] data, TcpFlags flags, int initialRtoMs)
    {
        SeqNum          = seqNum;
        Data            = data;
        Flags           = flags;
        SentAtMs        = Environment.TickCount64;
        RetransmitAt    = SentAtMs + initialRtoMs;
        RtoMs           = initialRtoMs;
        RetransmitCount = 0;
    }

    /// <summary>Sequence number just past the last byte of this segment.</summary>
    internal uint SeqEnd => SeqNum + (uint)Data.Length +
                            ((Flags & (TcpFlags.SYN | TcpFlags.FIN)) != 0 ? 1u : 0u);
}

/// <summary>
/// Sliding-window retransmit queue (send buffer) for a single TCP connection.
///
/// <para>
/// Implements RFC 793 § 3.7:
/// <list type="bullet">
///   <item>Only bytes within the congestion/send window are transmitted.</item>
///   <item>Unacknowledged bytes are stored until their ACK arrives.</item>
///   <item>On timeout the segment is retransmitted with exponential back-off (RFC 6298).</item>
///   <item>On ACK receipt the window advances and buffered bytes are released.</item>
/// </list>
/// </para>
/// </summary>
internal sealed class RetransmitQueue
{
    // Ordered by sequence number; the head is the oldest unacked segment.
    private readonly LinkedList<UnackedSegment> _queue = new();

    private readonly int _maxRetransmits;
    private readonly int _maxRtoMs;

    /// <summary>
    /// SND.UNA — the oldest unacknowledged sequence number (RFC 793 §3.2).
    /// </summary>
    internal uint SndUna { get; private set; }

    /// <summary>
    /// SND.NXT — the next sequence number to use for a new segment.
    /// </summary>
    internal uint SndNxt { get; private set; }

    /// <summary>
    /// SND.WND — the send window size advertised by the peer.
    /// </summary>
    internal uint SndWnd { get; set; }

    /// <summary>Fires when a segment must be resent. Provides the segment to retransmit.</summary>
    internal event Action<UnackedSegment>? RetransmitNeeded;

    /// <summary>Fires when the retransmit limit is exceeded (connection should be aborted).</summary>
    internal event Action? MaxRetransmitsExceeded;

    internal RetransmitQueue(uint isn, ushort initialWindow, int maxRetransmits, int maxRtoMs)
    {
        SndUna         = isn;
        SndNxt         = isn;
        SndWnd         = initialWindow;
        _maxRetransmits = maxRetransmits;
        _maxRtoMs       = maxRtoMs;
    }

    // ── Enqueue ──────────────────────────────────────────────────────────

    /// <summary>
    /// Enqueue a new segment for transmission.
    /// Returns <c>false</c> if the send window is full (caller must buffer and retry).
    /// </summary>
    internal bool TryEnqueue(byte[] data, TcpFlags flags, int initialRtoMs,
                             out UnackedSegment segment)
    {
        uint dataLen = (uint)data.Length +
                       ((flags & (TcpFlags.SYN | TcpFlags.FIN)) != 0 ? 1u : 0u);

        // Window check: don't exceed SND.UNA + SND.WND
        if (SndNxt + dataLen - SndUna > SndWnd && SndWnd > 0)
        {
            segment = null!;
            return false;
        }

        segment = new UnackedSegment(SndNxt, data, flags, initialRtoMs);
        _queue.AddLast(segment);
        SndNxt += dataLen;
        return true;
    }

    // ── Acknowledge ──────────────────────────────────────────────────────

    /// <summary>
    /// Process an incoming ACK number, removing all segments fully acknowledged
    /// by <paramref name="ackNum"/> from the queue.
    /// </summary>
    internal void Acknowledge(uint ackNum, ushort windowSize)
    {
        SndWnd = windowSize;

        // Per RFC 793: ignore ACKs that don't advance SND.UNA or that exceed SND.NXT.
        if (!SeqLt(SndUna, ackNum) || SeqLt(SndNxt, ackNum))
            return;

        var node = _queue.First;
        while (node is not null)
        {
            var next = node.Next;
            if (SeqLe(node.Value.SeqEnd, ackNum))
                _queue.Remove(node);
            node = next;
        }

        SndUna = ackNum;
    }

    // ── Timer tick ───────────────────────────────────────────────────────

    /// <summary>
    /// Called periodically (e.g. every millisecond) to check for timed-out segments.
    /// Fires <see cref="RetransmitNeeded"/> or <see cref="MaxRetransmitsExceeded"/> as needed.
    /// </summary>
    internal void Tick()
    {
        long now = Environment.TickCount64;

        foreach (var seg in _queue)
        {
            if (now < seg.RetransmitAt)
                continue;

            if (seg.RetransmitCount >= _maxRetransmits)
            {
                MaxRetransmitsExceeded?.Invoke();
                return;
            }

            seg.RetransmitCount++;
            // Exponential back-off (RFC 6298 §5.5): double RTO, cap at MaxRtoMs
            seg.RtoMs        = Math.Min(seg.RtoMs * 2, _maxRtoMs);
            seg.RetransmitAt = now + seg.RtoMs;
            RetransmitNeeded?.Invoke(seg);
        }
    }

    /// <summary>Number of bytes currently in-flight (sent but not yet acknowledged).</summary>
    internal uint BytesInFlight => SndNxt - SndUna;

    /// <summary>Available send window in bytes.</summary>
    internal uint AvailableWindow => SndWnd > BytesInFlight ? SndWnd - BytesInFlight : 0;

    // ── Seq arithmetic ───────────────────────────────────────────────────
    private static bool SeqLt(uint a, uint b)  => (int)(a - b) < 0;
    private static bool SeqLe(uint a, uint b)  => (int)(a - b) <= 0;
}
