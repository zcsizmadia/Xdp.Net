using System;
using System.Buffers.Binary;

namespace Xdp.Net.Core.Protocols;

/// <summary>
/// TCP option kinds (RFC 793 §3.1, RFC 7323).
/// </summary>
public static class TcpOptionKind
{
    /// <summary>End-of-Option-List.</summary>
    public const byte EndOfList = 0;
    /// <summary>No-operation (used for padding to 4-byte boundary).</summary>
    public const byte NoOp      = 1;
    /// <summary>Maximum Segment Size (RFC 879). Length 4.</summary>
    public const byte Mss       = 2;
    /// <summary>Window Scale (RFC 7323). Length 3.</summary>
    public const byte WindowScale = 3;
    /// <summary>SACK permitted (RFC 2018). Length 2.</summary>
    public const byte SackPermitted = 4;
    /// <summary>Timestamps (RFC 7323). Length 10.</summary>
    public const byte Timestamps = 8;
}

/// <summary>
/// Parsed TCP option set (only common options are extracted).
/// </summary>
public readonly struct TcpOptions
{
    /// <summary>Peer-advertised MSS (or null if absent).</summary>
    public ushort? Mss { get; init; }
    /// <summary>Peer-advertised window scale shift (or null if absent).</summary>
    public byte? WindowScale { get; init; }
    /// <summary>True if peer permits SACK.</summary>
    public bool SackPermitted { get; init; }

    /// <summary>Parse a TCP options blob (the bytes between the fixed 20-byte header and payload).</summary>
    public static TcpOptions Parse(ReadOnlySpan<byte> options)
    {
        ushort? mss = null;
        byte? ws = null;
        bool sack = false;

        int i = 0;
        while (i < options.Length)
        {
            byte kind = options[i];
            if (kind == TcpOptionKind.EndOfList) break;
            if (kind == TcpOptionKind.NoOp) { i++; continue; }

            if (i + 1 >= options.Length) break;
            byte len = options[i + 1];
            if (len < 2 || i + len > options.Length) break;

            switch (kind)
            {
                case TcpOptionKind.Mss when len == 4:
                    mss = BinaryPrimitives.ReadUInt16BigEndian(options.Slice(i + 2, 2));
                    break;
                case TcpOptionKind.WindowScale when len == 3:
                    ws = options[i + 2];
                    break;
                case TcpOptionKind.SackPermitted when len == 2:
                    sack = true;
                    break;
            }
            i += len;
        }
        return new TcpOptions { Mss = mss, WindowScale = ws, SackPermitted = sack };
    }

    /// <summary>
    /// Write a SYN-style options blob (MSS [+ WindowScale] [+ SackPermitted]) into <paramref name="dest"/>.
    /// Returns the number of bytes written, padded with NOP to a multiple of 4.
    /// </summary>
    public static int WriteSynOptions(Span<byte> dest, ushort mss, byte? windowScale = null, bool sackPermitted = false)
    {
        int i = 0;
        // MSS (always 4 bytes)
        dest[i++] = TcpOptionKind.Mss;
        dest[i++] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(i, 2), mss);
        i += 2;

        if (windowScale.HasValue)
        {
            dest[i++] = TcpOptionKind.NoOp;          // pad
            dest[i++] = TcpOptionKind.WindowScale;
            dest[i++] = 3;
            dest[i++] = windowScale.Value;
        }

        if (sackPermitted)
        {
            dest[i++] = TcpOptionKind.NoOp;
            dest[i++] = TcpOptionKind.NoOp;
            dest[i++] = TcpOptionKind.SackPermitted;
            dest[i++] = 2;
        }

        // Pad with NOPs / EOL to 4-byte boundary
        while ((i & 3) != 0) dest[i++] = TcpOptionKind.EndOfList;
        return i;
    }
}
