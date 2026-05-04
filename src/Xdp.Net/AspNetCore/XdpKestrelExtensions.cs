using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xdp.Net.Tcp;

namespace Xdp.Net.AspNetCore;

/// <summary>Extensions for plugging the Xdp.Net Kestrel transport into a web host.</summary>
public static class XdpKestrelExtensions
{
    /// <summary>
    /// Replace Kestrel's default sockets transport with the Xdp.Net AF_XDP user-space TCP transport.
    /// The provided <paramref name="stack"/> must already have its receive loop running
    /// (e.g. via <see cref="TcpStack.RunAsync"/>).
    /// </summary>
    public static IWebHostBuilder UseXdpNetTransport(this IWebHostBuilder builder, TcpStack stack)
    {
        return builder.ConfigureServices(services =>
        {
            services.RemoveAll<IConnectionListenerFactory>();
            services.AddSingleton(stack);
            services.AddSingleton<IConnectionListenerFactory, XdpConnectionListenerFactory>();
        });
    }
}
