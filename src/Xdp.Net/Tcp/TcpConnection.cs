using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Xdp.Net.Core.Protocols;

namespace Xdp.Net.Tcp;

/// <summary>
/// Represents a single TCP connection (half-open or established).
/// Tracks the full RFC 793 TCB (Transmission Control Block) including sequence
/// numbers, windows, state machine, and the retransmit/receive queues.
/// </summary>
public sealed class TcpConnection : IDisposable
{
    // ── Identity ──────────────────────────────────────────────────────────
    /// <summary>Unique connection identifier.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    public IPEndPoint Local  { get; }
    public IPEndPoint Remote { get; }

    // ── State ─────────────────────────────────────────────────────────────
#if NET9_0_OR_GREATER
    private readonly Lock _stateLock = new();
#else
    private readonly object _stateLock = new();
#endif

    public TcpState State
    {
        get
        {
            lock (_stateLock)
            {
                return field;
            }
        }
        internal set
        {
            lock (_stateLock)
            {
                field = value;
            }
        }
    } = TcpState.Closed;

    // ── Send window / sequence numbers ────────────────────────────────────
    internal readonly RetransmitQueue SendQueue;
    internal Mac48 RemoteMac;        // filled in after ARP resolution
    internal Mac48 LocalMac;

    // ── Receive window ────────────────────────────────────────────────────
    internal readonly ReceiveBuffer RecvBuffer;
    internal ushort RcvWnd;          // our advertised receive window

    // ── RTT estimation (RFC 6298) ─────────────────────────────────────────
    private double _srtt   = -1;   // smoothed RTT
    private double _rttVar = 0;
    private const double Alpha = 0.125;
    private const double Beta  = 0.25;

    // ── Connection lifetime ───────────────────────────────────────────────
    private long _timeWaitEnterMs;
    internal int TimeWaitDurationMs { get; set; } = 30_000;

    // ── Peer-advertised options ───────────────────────────────────────────
    /// <summary>The MSS announced by the peer in its SYN/SYN-ACK (if any).</summary>
    public ushort? PeerMss { get; internal set; }

    // ── Pending SendAsync waiters: SeqNum we want acked → TCS ─────────────
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<bool>> _ackWaiters = new();

    // ── Events ───────────────────────────────────────────────────────────
    /// <summary>Raised when the connection is fully established (three-way handshake complete).</summary>
    public event Action<TcpConnection>? OnEstablished;
    /// <summary>Raised for each in-order application data chunk received.</summary>
    public event Action<TcpConnection, ReadOnlyMemory<byte>>? OnData;
    /// <summary>Raised when the connection is closed (FIN or RST received/sent).</summary>
    public event Action<TcpConnection>? OnClosed;

    internal TcpConnection(
        IPEndPoint local, IPEndPoint remote,
        Mac48 localMac,
        uint isn, ushort rcvWnd,
        ushort peerWindow,
        TcpStackConfig cfg)
    {
        Local    = local;
        Remote   = remote;
        LocalMac = localMac;
        RcvWnd   = rcvWnd;

        SendQueue  = new RetransmitQueue(isn, peerWindow,
                                         cfg.MaxRetransmits, cfg.MaxRtoMs);
        RecvBuffer = new ReceiveBuffer(0, capacity: rcvWnd * 4); // will be updated on SYN-ACK

        SendQueue.RetransmitNeeded      += OnRetransmitNeeded;
        SendQueue.MaxRetransmitsExceeded += OnMaxRetransmitsExceeded;
    }

    // ── RTT update ────────────────────────────────────────────────────────

    /// <summary>
    /// Update the smoothed RTT estimate using Jacobson/Karels algorithm (RFC 6298).
    /// Call when an ACK arrives with the send timestamp of the acknowledged segment.
    /// </summary>
    internal void UpdateRtt(long sentAtMs)
    {
        double sample = Environment.TickCount64 - sentAtMs;
        if (_srtt < 0)
        {
            _srtt   = sample;
            _rttVar = sample / 2.0;
        }
        else
        {
            _rttVar = (1 - Beta) * _rttVar + Beta * Math.Abs(_srtt - sample);
            _srtt   = (1 - Alpha) * _srtt   + Alpha * sample;
        }
    }

    /// <summary>Current RTO in milliseconds derived from the RTT estimate (RFC 6298 §2.3).</summary>
    internal int CurrentRtoMs =>
        _srtt < 0 ? 200 : Math.Max(1, (int)(_srtt + 4 * _rttVar));

    // ── State transitions ─────────────────────────────────────────────────

    internal void RaiseEstablished() => OnEstablished?.Invoke(this);

    internal void RaiseData(byte[] data, int length)
    {
        if (length > 0)
        {
            OnData?.Invoke(this, new ReadOnlyMemory<byte>(data, 0, length));
        }
    }

    internal void RaiseClosed()
    {
        OnClosed?.Invoke(this);
    }

    internal void EnterTimeWait()
    {
        State = TcpState.TimeWait;
        _timeWaitEnterMs = Environment.TickCount64;
    }

    /// <summary>Returns true when TIME-WAIT has expired and the TCB can be deleted.</summary>
    internal bool IsTimeWaitExpired()
        => State == TcpState.TimeWait &&
           Environment.TickCount64 - _timeWaitEnterMs >= TimeWaitDurationMs;

    // ── Ack-wait helpers (used by SendAsync) ──────────────────────────────

    /// <summary>Wait until the peer ACKs sequence number <paramref name="seqGoal"/>.</summary>
    internal Task WaitForAck(uint seqGoal, CancellationToken ct = default)
    {
        if (SendQueue.SndUna == seqGoal || SeqLe(seqGoal, SendQueue.SndUna))
        {
            return Task.CompletedTask;
        }

        var tcs = _ackWaiters.GetOrAdd(seqGoal,
            _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (ct.CanBeCanceled)
        {
            ct.Register(() => tcs.TrySetCanceled(ct));
        }
        return tcs.Task;
    }

    /// <summary>Notify pending ack-waiters of the new SND.UNA value.</summary>
    internal void OnAckAdvanced(uint sndUna)
    {
        foreach (var kvp in _ackWaiters)
        {
            if (SeqLe(kvp.Key, sndUna))
            {
                if (_ackWaiters.TryRemove(kvp.Key, out var tcs))
                {
                    tcs.TrySetResult(true);
                }
            }
        }
    }

    private static bool SeqLe(uint a, uint b) => (int)(a - b) <= 0;

    // ── Retransmit callbacks ──────────────────────────────────────────────

    /// <summary>Invoked by the stack when a retransmit is needed.</summary>
    internal Action<TcpConnection, UnackedSegment>? RetransmitSegmentAction { get; set; }

    private void OnRetransmitNeeded(UnackedSegment seg)
        => RetransmitSegmentAction?.Invoke(this, seg);

    private void OnMaxRetransmitsExceeded()
    {
        State = TcpState.Closed;
        foreach (var w in _ackWaiters.Values)
        {
            w.TrySetException(new System.IO.IOException("Connection lost (max retransmits exceeded)."));
        }
        _ackWaiters.Clear();
        RaiseClosed();
    }

    // ── Timer tick ────────────────────────────────────────────────────────
    internal void Tick() => SendQueue.Tick();

    public void Dispose()
    {
        RecvBuffer.Dispose();
    }
}
