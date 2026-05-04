using Xdp.Net.Core.Native;

namespace Xdp.Net.Core.Xsk;

/// <summary>
/// Configuration for an <see cref="AfXdpSocket"/>.
/// </summary>
public sealed class AfXdpConfig
{
    /// <summary>
    /// Network interface name, e.g. <c>"eth0"</c> or <c>"ens3"</c>.
    /// </summary>
    public string Interface { get; init; } = "eth0";

    /// <summary>
    /// Hardware queue (channel) index to bind to. Use queue 0 for single-queue NICs.
    /// For multi-queue NICs, bind one socket per queue for maximum throughput.
    /// </summary>
    public uint QueueId { get; init; } = 0;

    /// <summary>
    /// Total number of UMEM frames to allocate. Must be a power of two.
    /// Default: 4096 frames × <see cref="FrameSize"/> bytes each.
    /// </summary>
    public uint FrameCount { get; init; } = 4096;

    /// <summary>
    /// Size of each UMEM frame in bytes. Must be 2048 or 4096 (kernel requirement).
    /// </summary>
    public uint FrameSize { get; init; } = 4096;

    /// <summary>
    /// Per-frame headroom reserved before packet data. Useful for prepending headers.
    /// </summary>
    public uint FrameHeadroom { get; init; } = 0;

    /// <summary>
    /// Number of entries in the fill and completion rings. Must be a power of two.
    /// </summary>
    public uint FillCompRingSize { get; init; } = 2048;

    /// <summary>
    /// Number of entries in the RX and TX descriptor rings. Must be a power of two.
    /// </summary>
    public uint RxTxRingSize { get; init; } = 2048;

    /// <summary>
    /// XDP attachment mode. Use <see cref="XdpFlags.XDP_FLAGS_SKB_MODE"/> for broad
    /// compatibility or <see cref="XdpFlags.XDP_FLAGS_DRV_MODE"/> for native driver
    /// performance (requires driver support).
    /// </summary>
    public uint XdpMode { get; init; } = XdpFlags.XDP_FLAGS_SKB_MODE;

    /// <summary>
    /// Copy mode selection. Use <see cref="XdpFlags.XDP_COPY"/> for broad compatibility
    /// or <see cref="XdpFlags.XDP_ZEROCOPY"/> for zero-copy (requires driver support).
    /// Enables <c>XDP_USE_NEED_WAKEUP</c> alongside the selected copy mode.
    /// </summary>
    public ushort CopyMode { get; init; } = XdpFlags.XDP_COPY;

    /// <summary>
    /// Maximum number of packets processed in one receive batch.
    /// </summary>
    public int BatchSize { get; init; } = 64;

    /// <summary>
    /// Millisecond timeout passed to <c>poll()</c>. Use -1 to block indefinitely.
    /// </summary>
    public int PollTimeoutMs { get; init; } = 100;

    /// <summary>
    /// The local IPv4 address of this network interface.
    /// Required so the ARP responder can answer ARP requests for this host.
    /// </summary>
    public System.Net.IPAddress? LocalIpAddress { get; init; }
}
