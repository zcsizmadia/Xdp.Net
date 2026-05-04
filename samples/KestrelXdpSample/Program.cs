// Sample: ASP.NET Core (Kestrel) hosted on top of the Xdp.Net AF_XDP TCP stack.
//
// Run on Linux as root with an interface attached to AF_XDP:
//
//   sudo dotnet run --project samples/KestrelXdpSample -- --iface eth0 --ip 10.0.0.1 --port 8080
//
// Then from another machine:  curl http://10.0.0.1:8080/

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

using Xdp.Net.AspNetCore;
using Xdp.Net.Tcp;

string iface  = GetArg("--iface", "eth0");
string ipText = GetArg("--ip",    "10.0.0.1");
int    port   = int.Parse(GetArg("--port", "8080"));

var cfg = new TcpStackConfig
{
    Interface            = iface,
    LocalIpAddress       = IPAddress.Parse(ipText),
    XdpMode              = Xdp.Net.Core.Native.XdpFlags.XDP_FLAGS_SKB_MODE,
    CopyMode             = Xdp.Net.Core.Native.XdpFlags.XDP_COPY,
    InitialReceiveWindow = 65535,
    Mss                  = 1460,
};

using var stack = TcpStack.Create(cfg);
using var cts   = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

// Run the AF_XDP receive/timer loop in the background.
_ = Task.Run(() => stack.RunAsync(cts.Token));

// Build the ASP.NET Core host using the Xdp.Net Kestrel transport.
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseXdpNetTransport(stack);
builder.WebHost.UseUrls($"http://{ipText}:{port}");

var app = builder.Build();

app.MapGet("/",        () => Results.Text("Hello from Kestrel over AF_XDP!\n", "text/plain"));
app.MapGet("/ping",    () => Results.Json(new { ok = true, ts = DateTimeOffset.UtcNow }));
app.MapGet("/echo/{*tail}", (string tail) => Results.Text($"echo: {tail}\n"));

Console.WriteLine($"Listening on http://{ipText}:{port}/  (Ctrl-C to stop)");
await app.RunAsync(cts.Token);

static string GetArg(string name, string @default)
{
    var args = Environment.GetCommandLineArgs();
    for (int i = 1; i < args.Length - 1; i++)
    {
        if (args[i] == name)
        {
            return args[i + 1];
        }
    }
    return @default;
}
