using System.Runtime.InteropServices;

namespace Xdp.Net.Core.Native;

/// <summary>
/// P/Invoke bindings for libc system calls used by the AF_XDP path.
/// </summary>
internal static unsafe partial class LibC
{
    private const string Lib = "libc";

    // ── Memory mapping ───────────────────────────────────────────────────

    /// <summary>
    /// Map pages of memory. Used to allocate page-aligned UMEM buffers.
    /// Returns <c>(void*)-1</c> (<see cref="MAP_FAILED"/>) on error.
    /// </summary>
    [DllImport(Lib, EntryPoint = "mmap", SetLastError = true)]
    internal static extern void* Mmap(
        void* addr,
        nuint length,
        int prot,
        int flags,
        int fd,
        long offset);

    /// <summary>Unmap a region previously mapped with <see cref="Mmap"/>.</summary>
    [DllImport(Lib, EntryPoint = "munmap", SetLastError = true)]
    internal static extern int Munmap(void* addr, nuint length);

    // ── I/O multiplexing ─────────────────────────────────────────────────

    /// <summary>
    /// Wait for events on one or more file descriptors.
    /// Returns the number of fds with events, 0 on timeout, -1 on error.
    /// </summary>
    [DllImport(Lib, EntryPoint = "poll", SetLastError = true)]
    internal static extern int Poll(PollFd* fds, uint nfds, int timeoutMs);

    // ── Socket I/O ───────────────────────────────────────────────────────

    /// <summary>
    /// Send data on a socket file descriptor.
    /// Used to wake up the kernel TX path when <c>XDP_USE_NEED_WAKEUP</c> is set.
    /// </summary>
    [DllImport(Lib, EntryPoint = "sendto", SetLastError = true)]
    internal static extern nint SendTo(
        int sockfd,
        void* buf,
        nuint len,
        int flags,
        void* destAddr,
        int addrLen);

    // ── Interface info ───────────────────────────────────────────────────

    /// <summary>Returns the index of the named network interface, or 0 on error.</summary>
    [DllImport(Lib, EntryPoint = "if_nametoindex", SetLastError = true)]
    internal static extern uint IfNameToIndex([MarshalAs(UnmanagedType.LPStr)] string ifname);

    /// <summary>
    /// Populates <paramref name="ifr"/> for the given interface name.
    /// Used to retrieve the interface MAC address via <c>SIOCGIFHWADDR</c>.
    /// </summary>
    [DllImport(Lib, EntryPoint = "ioctl", SetLastError = true)]
    internal static extern int Ioctl(int fd, uint request, void* arg);

    /// <summary>Open a socket (AF_INET, SOCK_DGRAM, 0) for ioctl calls.</summary>
    [DllImport(Lib, EntryPoint = "socket", SetLastError = true)]
    internal static extern int Socket(int domain, int type, int protocol);

    /// <summary>Close a file descriptor.</summary>
    [DllImport(Lib, EntryPoint = "close", SetLastError = true)]
    internal static extern int Close(int fd);

    // ── Errno ────────────────────────────────────────────────────────────

    /// <summary>Retrieve the calling thread's current <c>errno</c> value.</summary>
    [DllImport(Lib, EntryPoint = "__errno_location", SetLastError = false)]
    internal static extern int* ErrnoLocation();

    internal static int Errno => *ErrnoLocation();

    // ── Constants ────────────────────────────────────────────────────────

    internal const int PROT_READ    = 0x1;
    internal const int PROT_WRITE   = 0x2;
    internal const int MAP_SHARED   = 0x01;
    internal const int MAP_ANON     = 0x20;   // MAP_ANONYMOUS
    internal const int MAP_POPULATE = 0x08000; // pre-fault pages

    internal const int AF_INET   = 2;
    internal const int AF_PACKET = 17;
    internal const int SOCK_DGRAM = 2;

    internal const uint SIOCGIFHWADDR = 0x8927u;

    internal const int MSG_DONTWAIT = 0x40;
}

/// <summary><c>struct ifreq</c> used by <c>ioctl(SIOCGIFHWADDR)</c>.</summary>
[StructLayout(LayoutKind.Explicit, Size = 40)]
internal unsafe struct IfReq
{
    // ifr_name: first 16 bytes
    [FieldOffset(0)] public fixed byte Name[16];
    // ifr_hwaddr (struct sockaddr): sa_family at +16, sa_data at +18 (6 MAC bytes)
    [FieldOffset(16)] public ushort HwAddrFamily;
    [FieldOffset(18)] public fixed byte HwAddr[14]; // sa_data (MAC is first 6 bytes)
}
