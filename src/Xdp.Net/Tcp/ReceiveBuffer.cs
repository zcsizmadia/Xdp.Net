using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Xdp.Net.Tcp;

/// <summary>
/// Re-order buffer used by the receive path.
/// Stores out-of-order TCP segments keyed by their sequence number and
/// delivers contiguous data to the application once gaps are filled.
/// </summary>
internal sealed class ReceiveBuffer : IDisposable
{
    private readonly int _capacity;

    // Key: starting sequence number (uint, wrapping arithmetic)
    private readonly SortedDictionary<uint, byte[]> _ooo
        = new(WrappingUInt32Comparer.Instance);
    private readonly MemoryStream _inOrder = new();

    internal ReceiveBuffer(uint initialSeq, int capacity = 262144)
    {
        NextExpected = initialSeq;
        _capacity     = capacity;
    }

    /// <summary>
    /// Insert a received segment. Returns all newly deliverable in-order bytes
    /// as a byte array and the actual byte count.
    /// Returns null if no new data can be delivered yet.
    /// </summary>
    internal (byte[]? data, int length) Insert(uint seqNum, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return (null, 0);
        }

        // ── Reject duplicates and already-acknowledged data ─────────────
        uint seqEnd = seqNum + (uint)data.Length;
        if (SeqLe(seqEnd, NextExpected))
        {
            return (null, 0);  // fully duplicate
        }

        // Trim already-seen prefix
        ReadOnlySpan<byte> trimmed = data;
        if (SeqLt(seqNum, NextExpected))
        {
            int skip = (int)(NextExpected - seqNum);
            trimmed  = data[skip..];
            seqNum   = NextExpected;
        }

        // ── Store this segment ───────────────────────────────────────────
        if (!_ooo.ContainsKey(seqNum))
        {
            byte[] copy = new byte[trimmed.Length];
            trimmed.CopyTo(copy);
            _ooo[seqNum] = copy;
        }

        // ── Drain contiguous segments into the in-order buffer ───────────
        int delivered = 0;
        while (_ooo.Count > 0)
        {
            var first = _ooo.First();
            if (first.Key != NextExpected)
            {
                break;
            }

            byte[] seg = first.Value;
            _inOrder.Write(seg, 0, seg.Length);
            NextExpected += (uint)seg.Length;
            delivered     += seg.Length;
            _ooo.Remove(first.Key);
        }

        if (delivered == 0)
        {
            return (null, 0);
        }

        byte[] result = _inOrder.ToArray();
        _inOrder.SetLength(0);
        _inOrder.Position = 0;
        return (result, result.Length);
    }

    /// <summary>The sequence number we expect next (= RCV.NXT in RFC 793).</summary>
    internal uint NextExpected { get; private set; }

    /// <summary>
    /// Reset the next-expected sequence number. Called once on connection setup
    /// (when the peer's ISN becomes known via SYN/SYN-ACK).
    /// </summary>
    internal void Reset(uint nextExpected)
    {
        NextExpected = nextExpected;
        _ooo.Clear();
        _inOrder.SetLength(0);
        _inOrder.Position = 0;
    }

    public void Dispose() => _inOrder.Dispose();

    // ── Sequence number arithmetic (RFC 793 §3.3) ─────────────────────

    private static bool SeqLt(uint a, uint b)  => (int)(a - b) < 0;
    private static bool SeqLe(uint a, uint b)  => (int)(a - b) <= 0;

    private sealed class WrappingUInt32Comparer : IComparer<uint>
    {
        internal static readonly WrappingUInt32Comparer Instance = new();
        public int Compare(uint x, uint y) => (int)(x - y);
    }
}
