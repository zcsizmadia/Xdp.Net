using System.Runtime.CompilerServices;
using System.Threading;
using Xdp.Net.Core.Native;

namespace Xdp.Net.Core.Xsk;

/// <summary>
/// Implements AF_XDP ring producer operations, mirroring libxdp's inline
/// functions (<c>xsk_ring_prod__*</c>) from <c>xsk.h</c>.
///
/// Memory ordering follows the Linux documentation:
/// - A store-release (Volatile.Write) is used when publishing new entries
///   so all descriptor writes are visible before the producer counter advances.
/// - A load-acquire (Volatile.Read) is used when sampling the kernel's
///   consumer counter to know how many slots are free.
/// </summary>
internal static unsafe class RingProducer
{
    /// <summary>
    /// Reserve <paramref name="count"/> slots in a producer ring.
    /// Returns the number of slots actually reserved (0 or <paramref name="count"/>).
    /// On success, <paramref name="idx"/> holds the base index for the caller to write.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Reserve(XskRingProd* prod, uint count, out uint idx)
    {
        uint free = prod->CachedCons - prod->CachedProd;
        if (free < count)
        {
            // Re-read the kernel's consumer counter with acquire semantics
            // (smp_load_acquire equivalent).
            uint kernelCons = Volatile.Read(ref Unsafe.AsRef<uint>(prod->Consumer));
            prod->CachedCons = kernelCons + prod->Size;
            free = prod->CachedCons - prod->CachedProd;
        }

        if (free < count)
        {
            idx = 0;
            return 0;
        }

        idx = prod->CachedProd;
        prod->CachedProd += count;
        return count;
    }

    /// <summary>
    /// Commit <paramref name="count"/> entries to the ring, making them visible to the kernel.
    /// Uses a store-release to guarantee all prior descriptor writes are ordered before
    /// the producer-counter update (equivalent to <c>smp_wmb()</c> + <c>*producer += nb</c>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Submit(XskRingProd* prod, uint count)
    {
        Volatile.Write(ref Unsafe.AsRef<uint>(prod->Producer),
                       *prod->Producer + count);
    }

    /// <summary>
    /// Returns true when the kernel has set the NEED_WAKEUP flag, meaning a
    /// <c>sendto()</c> / <c>poll()</c> syscall is required to kick the TX path.
    /// Only meaningful when <c>XDP_USE_NEED_WAKEUP</c> is set in bind flags.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool NeedsWakeup(XskRingProd* prod)
    {
        // Load-acquire to synchronise with the kernel's flag write.
        uint flags = Volatile.Read(ref Unsafe.AsRef<uint>(prod->Flags));
        return (flags & XdpFlags.XDP_RING_NEED_WAKEUP) != 0;
    }

    /// <summary>
    /// Returns a pointer to the TX descriptor at ring position <paramref name="idx"/>.
    /// The caller must have reserved the slot via <see cref="Reserve"/> first.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static XdpDesc* TxDesc(XskRingProd* tx, uint idx)
    {
        XdpDesc* descs = (XdpDesc*)tx->Ring;
        return &descs[idx & tx->Mask];
    }

    /// <summary>
    /// Returns a pointer to the fill-ring address slot at position <paramref name="idx"/>.
    /// The fill ring carries 64-bit UMEM frame addresses (not descriptors).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong* FillAddr(XskRingProd* fill, uint idx)
    {
        ulong* addrs = (ulong*)fill->Ring;
        return &addrs[idx & fill->Mask];
    }
}

/// <summary>
/// Implements AF_XDP ring consumer operations, mirroring libxdp's
/// <c>xsk_ring_cons__*</c> inline functions.
/// </summary>
internal static unsafe class RingConsumer
{
    /// <summary>
    /// Peek at up to <paramref name="count"/> available entries in a consumer ring.
    /// Returns the actual number available (0 … <paramref name="count"/>).
    /// On return, <paramref name="idx"/> holds the base index for the caller to read.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Peek(XskRingCons* cons, uint count, out uint idx)
    {
        uint avail = cons->CachedProd - cons->CachedCons;
        if (avail == 0)
        {
            // Load-acquire: read the kernel's producer counter.
            cons->CachedProd = Volatile.Read(ref Unsafe.AsRef<uint>(cons->Producer));
            avail = cons->CachedProd - cons->CachedCons;
        }

        if (avail > count) avail = count;

        idx = cons->CachedCons;
        if (avail > 0)
            cons->CachedCons += avail;

        return avail;
    }

    /// <summary>
    /// Release <paramref name="count"/> entries back to the kernel, advancing the
    /// consumer tail with store-release semantics.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Release(XskRingCons* cons, uint count)
    {
        Volatile.Write(ref Unsafe.AsRef<uint>(cons->Consumer),
                       *cons->Consumer + count);
    }

    /// <summary>
    /// Returns a pointer to the RX descriptor at ring position <paramref name="idx"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static XdpDesc* RxDesc(XskRingCons* rx, uint idx)
    {
        XdpDesc* descs = (XdpDesc*)rx->Ring;
        return &descs[idx & rx->Mask];
    }

    /// <summary>
    /// Returns a pointer to the completion-ring address slot at position <paramref name="idx"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong* CompAddr(XskRingCons* comp, uint idx)
    {
        ulong* addrs = (ulong*)comp->Ring;
        return &addrs[idx & comp->Mask];
    }
}
