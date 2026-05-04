using System.Runtime.InteropServices;

namespace Xdp.Net.Core.Native;

/// <summary>
/// P/Invoke declarations for <c>libxdp</c> (xdp-tools project).
/// All functions use the dynamic loader registered by <see cref="NativeLoader"/>.
/// </summary>
internal static unsafe partial class LibXdp
{
    private const string Lib = "libxdp";

    // ── UMEM ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Register a region of memory as AF_XDP UMEM with the kernel.
    /// </summary>
    /// <param name="umem">Output: opaque UMEM handle. Pass to SocketCreate and UmemDelete.</param>
    /// <param name="umemArea">Pointer to the start of the pinned memory region.</param>
    /// <param name="size">Total size of the region in bytes.</param>
    /// <param name="fill">Output: fill ring structure (populated by libxdp).</param>
    /// <param name="comp">Output: completion ring structure (populated by libxdp).</param>
    /// <param name="config">UMEM configuration or NULL for defaults.</param>
    /// <returns>0 on success, negative errno on failure.</returns>
    [DllImport(Lib, EntryPoint = "xsk_umem__create", SetLastError = false)]
    internal static extern int UmemCreate(
        out nint umem,
        void* umemArea,
        ulong size,
        XskRingProd* fill,
        XskRingCons* comp,
        XskUmemConfig* config);

    /// <summary>Unregister UMEM and release all kernel resources.</summary>
    [DllImport(Lib, EntryPoint = "xsk_umem__delete", SetLastError = false)]
    internal static extern int UmemDelete(nint umem);

    /// <summary>Returns the file descriptor associated with the UMEM.</summary>
    [DllImport(Lib, EntryPoint = "xsk_umem__fd", SetLastError = false)]
    internal static extern int UmemFd(nint umem);

    // ── Socket ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Create an AF_XDP socket bound to a specific network interface queue.
    /// </summary>
    /// <param name="xsk">Output: opaque socket handle.</param>
    /// <param name="ifname">Network interface name (e.g. "eth0").</param>
    /// <param name="queueId">RX/TX hardware queue index.</param>
    /// <param name="umem">UMEM handle obtained from <see cref="UmemCreate"/>.</param>
    /// <param name="rx">Output: RX ring consumer structure.</param>
    /// <param name="tx">Output: TX ring producer structure.</param>
    /// <param name="config">Socket configuration or NULL for defaults.</param>
    /// <returns>0 on success, negative errno on failure.</returns>
    [DllImport(Lib, EntryPoint = "xsk_socket__create", SetLastError = false)]
    internal static extern int SocketCreate(
        out nint xsk,
        [MarshalAs(UnmanagedType.LPStr)] string ifname,
        uint queueId,
        nint umem,
        XskRingCons* rx,
        XskRingProd* tx,
        XskSocketConfig* config);

    /// <summary>
    /// Create an AF_XDP socket sharing an existing UMEM with a separate fill/completion ring.
    /// Use when multiple sockets share one UMEM region.
    /// </summary>
    [DllImport(Lib, EntryPoint = "xsk_socket__create_shared", SetLastError = false)]
    internal static extern int SocketCreateShared(
        out nint xsk,
        [MarshalAs(UnmanagedType.LPStr)] string ifname,
        uint queueId,
        nint umem,
        XskRingCons* rx,
        XskRingProd* tx,
        XskRingProd* fill,
        XskRingCons* comp,
        XskSocketConfig* config);

    /// <summary>Close the socket and release resources. Safe to call with null handle.</summary>
    [DllImport(Lib, EntryPoint = "xsk_socket__delete", SetLastError = false)]
    internal static extern void SocketDelete(nint xsk);

    /// <summary>Returns the file descriptor for the AF_XDP socket (use with poll/epoll).</summary>
    [DllImport(Lib, EntryPoint = "xsk_socket__fd", SetLastError = false)]
    internal static extern int SocketFd(nint xsk);

    // ── XDP program / map wiring ─────────────────────────────────────────

    /// <summary>
    /// Update the XSK map entry so the kernel's XDP program redirects frames
    /// into this socket (identified by <paramref name="xskmapFd"/>).
    /// </summary>
    [DllImport(Lib, EntryPoint = "xsk_socket__update_xskmap", SetLastError = false)]
    internal static extern int SocketUpdateXskMap(nint xsk, int xskmapFd);

    // ── Utility ─────────────────────────────────────────────────────────────

    /// <summary>Return the libxdp version string (e.g. "1.4.0").</summary>
    [DllImport(Lib, EntryPoint = "xsk_umem__version", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.LPStr)]
    internal static extern string? Version();
}
