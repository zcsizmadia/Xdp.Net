using System.Net;
using Xdp.Net.Core.Native;
using Xdp.Net.Core.Xsk;

namespace Xdp.Net.Udp;

/// <summary>
/// Configuration for <see cref="UdpSocket"/>.
/// </summary>
public sealed class UdpSocketConfig
{
    /// <summary>Network interface name (e.g. <c>"eth0"</c>).</summary>
    public string Interface { get; init; } = "eth0";

    /// <summary>Hardware queue index (0 for single-queue NICs).</summary>
    public uint QueueId { get; init; } = 0;

    /// <summary>Local IPv4 address to receive on.</summary>
    public IPAddress? LocalIpAddress { get; init; }

    /// <summary>
    /// Local UDP port to receive on. Set to <c>0</c> to receive all UDP traffic
    /// (raw capture mode).
    /// </summary>
    public int LocalPort { get; init; } = 0;

    /// <summary>UMEM frame count (power of two).</summary>
    public uint FrameCount { get; init; } = 4096;

    /// <summary>UMEM frame size in bytes (2048 or 4096).</summary>
    public uint FrameSize { get; init; } = 4096;

    /// <summary>Ring size for RX, TX, fill and completion rings (power of two).</summary>
    public uint RingSize { get; init; } = 2048;

    /// <summary>XDP attachment mode flags. Default: SKB (generic) mode.</summary>
    public uint XdpMode { get; init; } = XdpFlags.XDP_FLAGS_SKB_MODE;

    /// <summary>Copy mode flags. Default: XDP_COPY (safe/fallback).</summary>
    public ushort CopyMode { get; init; } = XdpFlags.XDP_COPY;

    /// <summary>Maximum packets per receive batch.</summary>
    public int BatchSize { get; init; } = 64;

    /// <summary>poll() timeout in milliseconds. -1 = block, 0 = non-blocking.</summary>
    public int PollTimeoutMs { get; init; } = 1;
}
