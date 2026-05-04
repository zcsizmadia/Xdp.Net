using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Xdp.Net.Tcp;

namespace Xdp.Net.AspNetCore;

/// <summary>
/// Kestrel <see cref="IConnectionListenerFactory"/> backed by an <see cref="Xdp.Net.Tcp.TcpStack"/>.
/// Register with <c>builder.WebHost.UseXdpNetTransport(stack)</c>.
/// </summary>
/// <remarks>Create a new factory bound to <paramref name="stack"/>.</remarks>
public sealed class XdpConnectionListenerFactory(TcpStack stack) : IConnectionListenerFactory
{
    private readonly TcpStack _stack = stack;

    /// <inheritdoc/>
    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
    {
        IConnectionListener listener = new XdpConnectionListener(_stack, endpoint);
        return new ValueTask<IConnectionListener>(listener);
    }
}
