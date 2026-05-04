using System.Net;
using System.Net.NetworkInformation;
using Xdp.Net.Core.Native;
using Xdp.Net.Core.Xsk;

namespace Xdp.Net.Tcp;

/// <summary>
/// Configuration for the <see cref="TcpStack"/>.
/// </summary>
public sealed class TcpStackConfig
{
    /// <summary>Network interface name (e.g. <c>"eth0"</c>).</summary>
    public string Interface { get; init; } = "eth0";

    /// <summary>Hardware queue index.</summary>
    public uint QueueId { get; init; } = 0;

    /// <summary>Local IPv4 address.</summary>
    public IPAddress? LocalIpAddress { get; init; }

    /// <summary>UMEM frame count (power of two).</summary>
    public uint FrameCount { get; init; } = 8192;

    /// <summary>UMEM frame size in bytes (2048 or 4096).</summary>
    public uint FrameSize { get; init; } = 4096;

    /// <summary>Ring sizes for RX/TX/fill/completion (power of two).</summary>
    public uint RingSize { get; init; } = 2048;

    /// <summary>XDP attachment mode. Default: SKB/generic.</summary>
    public uint XdpMode { get; init; } = XdpFlags.XDP_FLAGS_SKB_MODE;

    /// <summary>Copy mode. Default: XDP_COPY.</summary>
    public ushort CopyMode { get; init; } = XdpFlags.XDP_COPY;

    /// <summary>Maximum packets per receive batch.</summary>
    public int BatchSize { get; init; } = 64;

    /// <summary>poll() timeout in milliseconds.</summary>
    public int PollTimeoutMs { get; init; } = 1;

    // ── TCP tuning ────────────────────────────────────────────────────────

    /// <summary>
    /// Initial receive window advertised to peers.
    /// Default: 65535 (maximum for unscaled window).
    /// </summary>
    public ushort InitialReceiveWindow { get; init; } = 65535;

    /// <summary>
    /// Maximum segment size (MSS) we announce in the SYN.
    /// Default: 1460 (Ethernet, IPv4, no options).
    /// </summary>
    public ushort Mss { get; init; } = 1460;

    /// <summary>
    /// Maximum number of retransmissions before dropping the connection.
    /// Default: 5 (matches Linux tcp_retries1 for early-stage retries).
    /// </summary>
    public int MaxRetransmits { get; init; } = 5;

    /// <summary>
    /// Initial retransmit timeout (RTO) in milliseconds. Will be adapted by RTT estimation.
    /// Default: 200 ms.
    /// </summary>
    public int InitialRtoMs { get; init; } = 200;

    /// <summary>Maximum RTO in milliseconds (caps exponential back-off).</summary>
    public int MaxRtoMs { get; init; } = 60_000;

    /// <summary>
    /// Maximum number of simultaneous connections the stack will track.
    /// </summary>
    public int MaxConnections { get; init; } = 1024;

    /// <summary>
    /// TIME-WAIT duration in milliseconds (RFC 793 recommends 2 × MSL = 240 s).
    /// Defaults to 30 s, which is what most Linux deployments use.
    /// Lower values speed up port reuse but risk delayed-segment confusion.
    /// </summary>
    public int TimeWaitMs { get; init; } = 30_000;

    /// <summary>
    /// If true, send the MSS option in SYN/SYN-ACK frames.
    /// Default true; only the MSS option is currently negotiated (no WS/SACK/TS).
    /// </summary>
    public bool EnableMssOption { get; init; } = true;
}
