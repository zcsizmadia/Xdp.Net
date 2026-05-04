// UDP Echo Server / Client sample
//
// This sample runs either a server (--server) that echoes every datagram it
// receives, or a client (--client) that sends 10 messages and prints the
// echoed responses.
//
// Usage (requires root / CAP_NET_ADMIN):
//   sudo dotnet run -- --server --iface eth0 --ip 192.168.1.10 --port 9000
//   sudo dotnet run -- --client --iface eth0 --ip 192.168.1.10 --remote 192.168.1.11 --port 9000

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Xdp.Net.Udp;

bool isServer = args.Contains("--server");
bool isClient = args.Contains("--client");
string iface  = GetArg("--iface",  "eth0");
string localIp  = GetArg("--ip",   "192.168.1.10");
string remoteIp = GetArg("--remote","192.168.1.11");
int    port    = int.Parse(GetArg("--port", "9000"));

if (!isServer && !isClient)
{
    Console.Error.WriteLine("Usage: UdpEchoSample --server|--client [--iface eth0] [--ip x.x.x.x] [--port 9000] [--remote x.x.x.x]");
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var config = new UdpSocketConfig
{
    Interface      = iface,
    LocalIpAddress = IPAddress.Parse(localIp),
    LocalPort      = port,
    QueueId        = 0,
    // Use SKB (generic) mode so the sample runs on all NIC types.
    // Switch to XDP_FLAGS_DRV_MODE + XDP_ZEROCOPY on supported drivers for max perf.
    XdpMode        = Xdp.Net.Core.Native.XdpFlags.XDP_FLAGS_SKB_MODE,
    CopyMode       = Xdp.Net.Core.Native.XdpFlags.XDP_COPY,
};

using var socket = UdpSocket.Create(config);

if (isServer)
{
    Console.WriteLine($"[SERVER] Listening on {localIp}:{port} (AF_XDP, iface={iface})");

    socket.OnReceive += (remote, data) =>
    {
        string text = System.Text.Encoding.UTF8.GetString(data);
        Console.WriteLine($"  RX from {remote}: {text}");

        // Echo the datagram back
        Span<byte> copy = stackalloc byte[data.Length];
        data.CopyTo(copy);
        bool sent = socket.SendTo(remote, copy);
        if (!sent)
        {
            Console.WriteLine($"  [WARN] TX ring full, datagram dropped.");
        }
    };

    await socket.RunAsync(cts.Token);
}
else
{
    Console.WriteLine($"[CLIENT] Sending 10 messages to {remoteIp}:{port}");

    var remote = new IPEndPoint(IPAddress.Parse(remoteIp), port);

    // Pre-populate the ARP entry if known, otherwise let ARP resolve automatically.
    // socket.AddArpEntry(IPAddress.Parse(remoteIp), gatewayMac);

    int received = 0;
    socket.OnReceive += (ep, data) =>
    {
        string text = System.Text.Encoding.UTF8.GetString(data);
        Console.WriteLine($"  Echo from {ep}: {text}");
        Interlocked.Increment(ref received);
    };

    // Start receive loop in background
    var rxTask = socket.RunAsync(cts.Token);

    for (int i = 1; i <= 10; i++)
    {
        byte[] msg = System.Text.Encoding.UTF8.GetBytes($"message-{i}");
        bool ok = socket.SendTo(remote, msg);
        Console.WriteLine($"  TX [{i}]: {(ok ? "queued" : "dropped (ARP pending?)")}");
        await Task.Delay(50);
    }

    // Wait up to 2 seconds for all echoes
    var deadline = DateTime.UtcNow.AddSeconds(2);
    while (received < 10 && DateTime.UtcNow < deadline)
    {
        await Task.Delay(10);
    }

    cts.Cancel();
    await rxTask;
    Console.WriteLine($"[CLIENT] Done. Received {received}/10 echoes.");
}

return 0;

string GetArg(string flag, string defaultValue)
{
    int idx = Array.IndexOf(args, flag);
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : defaultValue;
}
