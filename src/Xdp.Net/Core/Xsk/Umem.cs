using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Xdp.Net.Core.Native;

namespace Xdp.Net.Core.Xsk;

/// <summary>
/// Manages the AF_XDP UMEM region: a pinned, page-aligned memory buffer shared with
/// the kernel. Tracks free frames using a lock-free stack so that both the RX
/// replenishment path and the TX send path can allocate/return frames without
/// contention.
/// </summary>
internal sealed unsafe class Umem : IDisposable
{
    private readonly void* _base;
    private readonly nuint _totalSize;
    private readonly uint _frameSize;
    private readonly uint _frameCount;

    // Lock-free frame pool: stores UMEM offsets of free frames.
    // ConcurrentStack gives O(1) push/pop with minimal contention.
    private readonly System.Collections.Concurrent.ConcurrentStack<ulong> _freeFrames;

    private bool _disposed;

    /// <summary>Opaque libxdp UMEM handle returned by <c>xsk_umem__create</c>.</summary>
    internal nint Handle { get; }

    /// <summary>Pointer to the start of the UMEM memory region.</summary>
    internal void* BasePointer => _base;

    /// <summary>Total size of the UMEM region in bytes.</summary>
    internal nuint TotalSize => _totalSize;

    /// <summary>Size of each UMEM frame in bytes.</summary>
    internal uint FrameSize => _frameSize;

    /// <summary>Total number of frames in the UMEM.</summary>
    internal uint FrameCount => _frameCount;

    /// <summary>
    /// The fill ring (producer). The RX pump writes free frame addresses here so the
    /// kernel can use them for incoming packets.
    /// </summary>
    internal XskRingProd FillRing;

    /// <summary>
    /// The completion ring (consumer). The kernel writes TX-completed frame addresses
    /// here so we can return them to the free pool.
    /// </summary>
    internal XskRingCons CompRing;

    private Umem(void* basePtr, nuint totalSize, nint handle,
                 uint frameSize, uint frameCount)
    {
        _base = basePtr;
        _totalSize = totalSize;
        Handle = handle;
        _frameSize = frameSize;
        _frameCount = frameCount;
        _freeFrames = new();
    }

    /// <summary>
    /// Allocate page-aligned memory and register it as AF_XDP UMEM with the kernel.
    /// </summary>
    internal static Umem Create(AfXdpConfig cfg)
    {
        NativeLoader.Initialize();

        uint frameCount = cfg.FrameCount;
        uint frameSize  = cfg.FrameSize;
        nuint totalSize = (nuint)(frameCount * frameSize);

        // Allocate page-aligned memory via anonymous mmap.
        // mmap with MAP_POPULATE pre-faults pages, avoiding page-faults at runtime.
        void* mem = LibC.Mmap(
            null,
            totalSize,
            LibC.PROT_READ | LibC.PROT_WRITE,
            LibC.MAP_ANON | LibC.MAP_SHARED | LibC.MAP_POPULATE,
            -1,
            0);

        if ((nint)mem == -1)
            throw new InvalidOperationException(
                $"mmap failed to allocate {totalSize} bytes for UMEM. errno={LibC.Errno}");

        XskUmemConfig umemCfg = new()
        {
            FillSize      = cfg.FillCompRingSize,
            CompSize      = cfg.FillCompRingSize,
            FrameSize     = frameSize,
            FrameHeadroom = cfg.FrameHeadroom,
            Flags         = 0
        };

        // Stack-allocate ring structures; libxdp will populate their internal pointers.
        XskRingProd fillRing = default;
        XskRingCons compRing = default;

        int rc = LibXdp.UmemCreate(out nint handle, mem, (ulong)totalSize,
                                   &fillRing, &compRing, &umemCfg);

        if (rc != 0)
        {
            LibC.Munmap(mem, totalSize);
            throw new InvalidOperationException(
                $"xsk_umem__create failed with error {-rc} ({ErrnoName(-rc)}).");
        }

        var umem = new Umem(mem, totalSize, handle, frameSize, frameCount);
        umem.FillRing = fillRing;
        umem.CompRing = compRing;

        // Populate the free-frame pool with all frame offsets.
        // Frame i starts at offset i * frameSize within the UMEM.
        var frames = new ulong[frameCount];
        for (uint i = 0; i < frameCount; i++)
            frames[i] = (ulong)(i * frameSize);
        umem._freeFrames.PushRange(frames);

        return umem;
    }

    // ── Frame allocation ────────────────────────────────────────────────

    /// <summary>
    /// Try to allocate a free UMEM frame. Returns <c>true</c> on success with
    /// <paramref name="addr"/> set to the frame's byte offset within the UMEM.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal bool TryAllocFrame(out ulong addr) => _freeFrames.TryPop(out addr);

    /// <summary>Return a frame address to the free pool.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal void FreeFrame(ulong addr) => _freeFrames.Push(addr);

    /// <summary>Number of frames currently available in the free pool.</summary>
    internal int FreeFrameCount => _freeFrames.Count;

    // ── Packet data access ───────────────────────────────────────────────

    /// <summary>
    /// Returns a <see cref="Span{T}"/> over the packet data stored at the given UMEM
    /// frame address. The span covers exactly <paramref name="length"/> bytes.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal Span<byte> GetFrameData(ulong addr, int length)
    {
        byte* ptr = (byte*)_base + addr + FillRing.Size; // skip any headroom
        return new Span<byte>(ptr, length);
    }

    /// <summary>
    /// Returns a raw pointer to the start of a frame (including headroom).
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal byte* GetFramePtr(ulong addr) => (byte*)_base + addr;

    // ── Disposal ─────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        LibXdp.UmemDelete(Handle);
        LibC.Munmap(_base, _totalSize);
    }

    private static string ErrnoName(int errno) => errno switch
    {
        1  => "EPERM",
        2  => "ENOENT",
        12 => "ENOMEM",
        13 => "EACCES",
        16 => "EBUSY",
        22 => "EINVAL",
        95 => "EOPNOTSUPP",
        _  => $"errno={errno}"
    };
}
