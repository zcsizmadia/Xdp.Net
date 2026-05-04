#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
using System.Runtime.InteropServices;

namespace Xdp.Net.Core.Native;

/// <summary>
/// XDP packet descriptor. Describes a packet in the UMEM ring.
/// Layout matches the kernel's struct xdp_desc exactly (verified on 64-bit Linux).
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct XdpDesc
{
    /// <summary>Byte offset of the packet within the UMEM region.</summary>
    [FieldOffset(0)] public ulong Addr;
    /// <summary>Length of the packet data in bytes.</summary>
    [FieldOffset(8)] public uint Len;
    /// <summary>Reserved for future use; must be zero.</summary>
    [FieldOffset(12)] public uint Options;
}

/// <summary>
/// AF_XDP ring producer — mirrors libxdp's <c>xsk_ring_prod</c>.
/// <para>
/// Layout (64-bit Linux / GCC / clang):
/// offset  0: cached_prod  (4 bytes)
/// offset  4: cached_cons  (4 bytes)
/// offset  8: mask         (4 bytes)
/// offset 12: size         (4 bytes)
/// offset 16: *producer    (8 bytes, pointer into kernel-shared mmap)
/// offset 24: *ring        (8 bytes, pointer to the descriptor array)
/// offset 32: *consumer    (8 bytes, pointer into kernel-shared mmap)
/// offset 40: *flags       (8 bytes, pointer into kernel-shared mmap)
/// </para>
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 48)]
public unsafe struct XskRingProd
{
    /// <summary>Locally cached producer index. Not shared with the kernel.</summary>
    [FieldOffset(0)] public uint CachedProd;
    /// <summary>Locally cached consumer index read from kernel.</summary>
    [FieldOffset(4)] public uint CachedCons;
    /// <summary>Ring size mask (size - 1). Used for modular indexing.</summary>
    [FieldOffset(8)] public uint Mask;
    /// <summary>Total ring capacity (power of two).</summary>
    [FieldOffset(12)] public uint Size;
    /// <summary>Pointer to the kernel-shared producer head counter (mmap'd).</summary>
    [FieldOffset(16)] public uint* Producer;
    /// <summary>Pointer to the ring descriptor array (mmap'd).</summary>
    [FieldOffset(24)] public void* Ring;
    /// <summary>Pointer to the kernel-shared consumer tail counter (mmap'd).</summary>
    [FieldOffset(32)] public uint* Consumer;
    /// <summary>Pointer to the kernel-shared flags word (mmap'd).</summary>
    [FieldOffset(40)] public uint* Flags;
}

/// <summary>
/// AF_XDP ring consumer — mirrors libxdp's <c>xsk_ring_cons</c>.
/// Identical layout to <see cref="XskRingProd"/>.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 48)]
public unsafe struct XskRingCons
{
    [FieldOffset(0)] public uint CachedProd;
    [FieldOffset(4)] public uint CachedCons;
    [FieldOffset(8)] public uint Mask;
    [FieldOffset(12)] public uint Size;
    [FieldOffset(16)] public uint* Producer;
    [FieldOffset(24)] public void* Ring;
    [FieldOffset(32)] public uint* Consumer;
    [FieldOffset(40)] public uint* Flags;
}

/// <summary>
/// Configuration for UMEM registration — mirrors libxdp's <c>xsk_umem_config</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct XskUmemConfig
{
    /// <summary>Number of entries in the fill ring (power of two, e.g. 2048).</summary>
    public uint FillSize;
    /// <summary>Number of entries in the completion ring (power of two, e.g. 2048).</summary>
    public uint CompSize;
    /// <summary>Size of each UMEM frame in bytes (e.g. 2048 or 4096).</summary>
    public uint FrameSize;
    /// <summary>Per-frame headroom reserved before packet data.</summary>
    public uint FrameHeadroom;
    /// <summary>XDP_UMEM_* flags. Set to 0 for defaults.</summary>
    public uint Flags;
}

/// <summary>
/// Configuration for an AF_XDP socket — mirrors libxdp's <c>xsk_socket_config</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct XskSocketConfig
{
    /// <summary>RX ring size (power of two).</summary>
    public uint RxSize;
    /// <summary>TX ring size (power of two).</summary>
    public uint TxSize;
    /// <summary>XSK_LIBBPF_FLAGS__* flags (e.g. XSK_LIBBPF_FLAGS__INHIBIT_PROG_LOAD).</summary>
    public uint LibbpfFlags;
    /// <summary>XDP_FLAGS_* (XDP_FLAGS_SKB_MODE, XDP_FLAGS_DRV_MODE, etc.).</summary>
    public uint XdpFlags;
    /// <summary>XDP_COPY, XDP_ZEROCOPY, XDP_USE_NEED_WAKEUP bind flags.</summary>
    public ushort BindFlags;
}

/// <summary>Linux <c>pollfd</c> structure.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct PollFd
{
    public int Fd;
    public short Events;
    public short REvents;
}

/// <summary>Well-known XDP/AF_XDP flag constants.</summary>
public static class XdpFlags
{
    // XDP attachment flags (xdp_flags)
    public const uint XDP_FLAGS_UPDATE_IF_NOEXIST = 1u << 0;
    public const uint XDP_FLAGS_SKB_MODE          = 1u << 1;
    public const uint XDP_FLAGS_DRV_MODE          = 1u << 2;
    public const uint XDP_FLAGS_HW_MODE           = 1u << 3;
    public const uint XDP_FLAGS_REPLACE           = 1u << 4;

    // XDP socket bind flags
    public const ushort XDP_SHARED_UMEM     = 1 << 0;
    public const ushort XDP_COPY            = 1 << 1;
    public const ushort XDP_ZEROCOPY        = 1 << 2;
    public const ushort XDP_USE_NEED_WAKEUP = 1 << 3;

    // XDP ring flags (written to *Flags by the kernel)
    public const uint XDP_RING_NEED_WAKEUP = 1u;

    // XSK libbpf flags
    public const uint XSK_LIBBPF_FLAGS__INHIBIT_PROG_LOAD = 1u << 0;

    // poll events
    public const short POLLIN  = 0x0001;
    public const short POLLOUT = 0x0004;
    public const short POLLERR = 0x0008;

    // mmap prot
    public const int PROT_READ  = 0x1;
    public const int PROT_WRITE = 0x2;

    // mmap flags
    public const int MAP_SHARED    = 0x01;
    public const int MAP_ANONYMOUS = 0x20;
    public const int MAP_FAILED    = -1;
}
