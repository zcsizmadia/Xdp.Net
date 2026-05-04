// TCP Echo Server / Client sample
//
// Server echoes every byte it receives back to the sender.
// Client connects, sends 5 messages, and verifies the echoes.
//
// Usage (requires root / CAP_NET_ADMIN):
//   sudo dotnet run -- --server --iface eth0 --ip 192.168.1.10 --port 7
//   sudo dotnet run -- --client --iface eth0 --ip 192.168.1.10 --remote 192.168.1.11 --port 7

using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Xdp.Net.Tcp;

bool isServer = args.Contains("--server");
bool isClient = args.Contains("--client");
string iface    = GetArg("--iface",  "eth0");
string localIp  = GetArg("--ip",     "192.168.1.10");
string remoteIp = GetArg("--remote", "192.168.1.11");
int    port     = int.Parse(GetArg("--port", "7"));

if (!isServer && !isClient)
{
    Console.Error.WriteLine(
        "Usage: TcpEchoSample --server|--client " +
        "[--iface eth0] [--ip x.x.x.x] [--port 7] [--remote x.x.x.x]");
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var cfg = new TcpStackConfig
{
    Interface        = iface,
    LocalIpAddress   = IPAddress.Parse(localIp),
    XdpMode          = Xdp.Net.Core.Native.XdpFlags.XDP_FLAGS_SKB_MODE,
    CopyMode         = Xdp.Net.Core.Native.XdpFlags.XDP_COPY,
    InitialReceiveWindow = 65535,
    Mss              = 1460,
    MaxRetransmits   = 5,
    InitialRtoMs     = 200,
};

using var stack = TcpStack.Create(cfg);

if (isServer)
{
    Console.WriteLine($"[SERVER] Listening on {localIp}:{port} (AF_XDP TCP, iface={iface})");

    stack.OnAccept += conn =>
    {
        Console.WriteLine($"  [+] Connection from {conn.Remote}");

        conn.OnData += (c, data) =>
        {
            string text = Encoding.UTF8.GetString(data.Span);
            Console.WriteLine($"  RX from {c.Remote}: {text}");

            // Echo back
            bool sent = stack.Send(c, data.Span);
            if (!sent)
            {
                Console.WriteLine("  [WARN] Send buffer full.");
            }
        };

        conn.OnClosed += c =>
            Console.WriteLine($"  [-] Connection closed: {c.Remote}");
    };

    stack.Listen((ushort)port);
    await stack.RunAsync(cts.Token);
}
else
{
    Console.WriteLine($"[CLIENT] Connecting to {remoteIp}:{port}");

    var remote = new IPEndPoint(IPAddress.Parse(remoteIp), port);

    // Start RX loop
    var rxTask = stack.RunAsync(cts.Token);

    TcpConnection conn;
    try
    {
        conn = await stack.ConnectAsync(remote, ct: cts.Token);
        Console.WriteLine($"[CLIENT] Connected! Local={conn.Local}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[CLIENT] Connect failed: {ex.Message}");
        cts.Cancel();
        await rxTask;
        return 1;
    }

    int echoed = 0;
    conn.OnData += (c, data) =>
    {
        string text = Encoding.UTF8.GetString(data.Span);
        Console.WriteLine($"  Echo: {text}");
        Interlocked.Increment(ref echoed);
    };

    conn.OnClosed += _ => Console.WriteLine("[CLIENT] Connection closed by peer.");

    string[] messages = ["Hello", "World", "AF_XDP", "TCP", "Rocks!"];

    foreach (string msg in messages)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(msg);
        bool ok = stack.Send(conn, bytes);
        Console.WriteLine($"  TX: {msg} [{(ok ? "queued" : "failed")}]");
        await Task.Delay(50);
    }

    // Wait for echoes
    var deadline = DateTime.UtcNow.AddSeconds(3);
    while (echoed < messages.Length && DateTime.UtcNow < deadline)
    {
        await Task.Delay(10);
    }

    Console.WriteLine($"[CLIENT] Echoed {echoed}/{messages.Length}. Closing...");
    stack.Close(conn);

    await Task.Delay(500); // allow FIN exchange
    cts.Cancel();
    await rxTask;
}

return 0;

string GetArg(string flag, string defaultValue)
{
    int idx = Array.IndexOf(args, flag);
    return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : defaultValue;
}
