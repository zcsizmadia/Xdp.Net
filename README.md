# Xdp.Net

High-performance, user-space UDP and TCP network stacks for .NET 8+ on Linux, built on **AF_XDP** (eXpress Data Path). Xdp.Net bypasses the kernel TCP/IP stack entirely, delivering raw packet I/O from user-space with near-DPDK performance using only standard Linux kernel features (≥ 5.4) and the `libxdp`/`libbpf` shared libraries.

## Features

| Feature | Status |
|---|---|
| AF_XDP UMEM + ring management | ✅ |
| XDP SKB, driver, and zero-copy modes | ✅ |
| Ethernet + IPv4 + UDP + TCP header parsing/building | ✅ |
| One's-complement Internet checksum (incl. pseudo-headers) | ✅ |
| ARP request/reply + cache | ✅ |
| **UDP** send/receive with event-driven API | ✅ |
| **TCP** RFC 793 state machine | ✅ |
| TCP sliding send window | ✅ |
| TCP retransmission with exponential back-off (RFC 6298) | ✅ |
| TCP out-of-order receive reassembly | ✅ |
| TCP graceful close (4-way FIN exchange) | ✅ |
| TCP RST handling | ✅ |
| RTT estimation (Jacobson/Karels) | ✅ |
| .NET 8 / 9 / 10 | ✅ |

---

## Prerequisites

| Requirement | Details |
|---|---|
| Linux kernel | ≥ 5.4 with `CONFIG_XDP_SOCKETS=y` |
| libxdp | `apt install libxdp-dev` or build from [xdp-tools](https://github.com/xdp-project/xdp-tools) |
| libbpf | `apt install libbpf-dev` |
| .NET SDK | 8.0 or later |
| Capabilities | `CAP_NET_ADMIN` + `CAP_SYS_ADMIN` (or run as root) |

### Install dependencies on Ubuntu/Debian

```bash
sudo apt update
sudo apt install -y libxdp-dev libbpf-dev linux-tools-generic clang llvm
```

---

## Project Layout

```
Xdp.Net.sln
├── src/
│   ├── Xdp.Net.Core/         # AF_XDP interop, UMEM, ring ops, packet headers
│   ├── Xdp.Net.Udp/          # High-level UDP socket API
│   └── Xdp.Net.Tcp/          # High-level TCP stack API
├── tests/
│   └── Xdp.Net.Tests/        # xUnit unit tests (no kernel required)
└── samples/
    ├── UdpEchoSample/        # UDP echo server + client
    └── TcpEchoSample/        # TCP echo server + client
```

---

## Quick Start

### Build

```bash
cd /path/to/Xdp.Net
dotnet build -c Release
```

### Run Tests

The unit tests exercise checksums, packet builders, retransmit logic, and the receive buffer. **No kernel or NIC required.**

```bash
dotnet test tests/Xdp.Net.Tests
```

### UDP Echo Server

```bash
# Terminal 1 — server (requires root)
sudo dotnet run --project samples/UdpEchoSample -- \
    --server --iface eth0 --ip 192.168.1.10 --port 9000
```

```bash
# Terminal 2 — client
sudo dotnet run --project samples/UdpEchoSample -- \
    --client --iface eth0 --ip 192.168.1.11 --remote 192.168.1.10 --port 9000
```

### TCP Echo Server

```bash
# Terminal 1 — server
sudo dotnet run --project samples/TcpEchoSample -- \
    --server --iface eth0 --ip 192.168.1.10 --port 7

# Terminal 2 — client
sudo dotnet run --project samples/TcpEchoSample -- \
    --client --iface eth0 --ip 192.168.1.11 --remote 192.168.1.10 --port 7
```

---

## API Reference

### UDP

```csharp
var config = new UdpSocketConfig
{
    Interface      = "eth0",
    LocalIpAddress = IPAddress.Parse("192.168.1.10"),
    LocalPort      = 9000,
    // Optional tuning
    FrameCount     = 4096,
    FrameSize      = 4096,
    RingSize       = 2048,
    XdpMode        = XdpFlags.XDP_FLAGS_DRV_MODE,   // native driver mode
    CopyMode       = XdpFlags.XDP_ZEROCOPY,          // zero-copy
};

using var socket = UdpSocket.Create(config);

// Register receive handler
socket.OnReceive += (remoteEp, data) =>
{
    Console.WriteLine($"Received {data.Length} bytes from {remoteEp}");
    // data is only valid during this callback — copy if needed:
    byte[] copy = data.ToArray();
};

// Send
var remote = new IPEndPoint(IPAddress.Parse("192.168.1.20"), 9000);
socket.SendTo(remote, "Hello!"u8);

// Receive loop (blocking until cancellation)
await socket.RunAsync(cancellationToken);
```

**Notes:**
- `OnReceive` is called synchronously on the polling thread. Keep it fast or dispatch to a channel/queue.
- If the destination MAC is not in the ARP cache, `SendTo` sends an ARP request and returns `false`. Retry after ≈10 ms.
- Pre-populate the ARP cache with `socket.AddArpEntry(ip, mac)` to avoid the first-send drop.

---

### TCP

```csharp
var cfg = new TcpStackConfig
{
    Interface            = "eth0",
    LocalIpAddress       = IPAddress.Parse("192.168.1.10"),
    InitialReceiveWindow = 65535,
    Mss                  = 1460,
    MaxRetransmits       = 5,
    InitialRtoMs         = 200,
};
using var stack = TcpStack.Create(cfg);

// ── Server ────────────────────────────────────────────────────────────────
stack.OnAccept += conn =>
{
    conn.OnData   += (c, data) => stack.Send(c, data.Span);  // echo
    conn.OnClosed += c => Console.WriteLine($"Closed: {c.Remote}");
};
stack.Listen(port: 80);

var runTask = stack.RunAsync(cts.Token);

// ── Client ────────────────────────────────────────────────────────────────
TcpConnection conn = await stack.ConnectAsync(
    new IPEndPoint(IPAddress.Parse("192.168.1.20"), 80),
    ct: cts.Token);

conn.OnData += (c, data) => Console.WriteLine(Encoding.UTF8.GetString(data.Span));

stack.Send(conn, "GET / HTTP/1.0\r\n\r\n"u8);

stack.Close(conn);   // graceful FIN
await runTask;
```

---

## Architecture

```
Application
    │
    ▼
Xdp.Net.Udp / Xdp.Net.Tcp          ← high-level API (namespaces)
    │
    ▼
Xdp.Net.Core.Protocols              ← EthernetHeader, IPv4Header, TcpHeader …
Xdp.Net.Core.Xsk.AfXdpSocket       ← UMEM, fill/completion/rx/tx rings
    │
    ▼  P/Invoke via NativeLoader (NativeLibrary.TryLoad)
libxdp.so.1   libbpf.so.1   libc.so.6
    │
    ▼
AF_XDP socket (kernel)
    │
    ▼  DMA / zero-copy
Network Interface Card
```

### UMEM and Ring Lifecycle

1. `Umem.Create()` allocates a page-aligned memory region via `mmap(MAP_ANONYMOUS|MAP_POPULATE)` and registers it with the kernel via `xsk_umem__create`.
2. At startup, half the UMEM frames are placed in the **fill ring** so the kernel has space to DMA incoming packets.
3. On RX: frames are read from the **RX ring**, processed, then returned to the fill ring.
4. On TX: frames are allocated from the free pool, written with packet data, placed in the **TX ring**. The kernel drains them to the NIC and writes their addresses to the **completion ring**, where we return them to the free pool.

### TCP Windowing and Retransmission

- **Send window (RFC 793 §3.7):** `TcpStack.Send` segments data at MSS boundaries. Each segment is added to `RetransmitQueue` which tracks `SND.UNA`, `SND.NXT`, and the peer-advertised `SND.WND`. Segments beyond the window boundary are rejected with `false`.
- **Retransmission (RFC 6298):** Each segment has a per-segment RTO initialised from `TcpStackConfig.InitialRtoMs`. On timeout the RTO is doubled (exponential back-off) up to `MaxRtoMs`. After `MaxRetransmits` failures the connection is aborted.
- **RTT estimation:** ACK timestamps are fed into Jacobson/Karels SRTT/RTTVAR to adapt the RTO dynamically.
- **Receive reassembly:** `ReceiveBuffer` stores out-of-order segments in a sorted dictionary keyed by sequence number and delivers contiguous runs to the application.

---

## Environment Variables

| Variable | Purpose |
|---|---|
| `LIBXDP_PATH` | Override path to `libxdp.so` |
| `LIBBPF_PATH` | Override path to `libbpf.so` |

---

## Limitations (v1)

- IPv4 only (no IPv6).
- No TCP options (window scaling, SACK, timestamps).
- Single-queue per socket (multi-queue: create one `TcpStack`/`UdpSocket` per queue and use RSS).
- No TLS/DTLS.
- Linux only (AF_XDP is a Linux kernel feature).

---

## License

MIT
