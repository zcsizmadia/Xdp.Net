using System;
using System.Net;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Xdp.Net.Tcp;

namespace Xdp.Net.AspNetCore;

/// <summary>
/// <see cref="IConnectionListener"/> that surfaces accepted <see cref="TcpConnection"/>s
/// from an <see cref="Xdp.Net.Tcp.TcpStack"/> as Kestrel <see cref="ConnectionContext"/>s.
/// </summary>
internal sealed class XdpConnectionListener : IConnectionListener
{
    private readonly TcpStack _stack;
    private readonly Channel<XdpConnectionContext> _accepted;
    private readonly Action<TcpConnection> _onAccept;

    public XdpConnectionListener(TcpStack stack, EndPoint endpoint)
    {
        _stack = stack;
        EndPoint = endpoint;
        _accepted = Channel.CreateUnbounded<XdpConnectionContext>(
            new UnboundedChannelOptions { SingleReader = false, SingleWriter = true });

        _onAccept = conn =>
        {
            var ctx = new XdpConnectionContext(stack, conn);
            _accepted.Writer.TryWrite(ctx);
        };
        stack.OnAccept += _onAccept;

        if (endpoint is IPEndPoint ip)
            stack.Listen(ip);
        else
            throw new NotSupportedException(
                $"Endpoint type {endpoint.GetType().Name} is not supported. Use IPEndPoint.");
    }

    public EndPoint EndPoint { get; }

    public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _accepted.Reader.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public ValueTask UnbindAsync(CancellationToken cancellationToken = default)
    {
        if (EndPoint is IPEndPoint ip)
            _stack.Unlisten((ushort)ip.Port);
        _stack.OnAccept -= _onAccept;
        _accepted.Writer.TryComplete();
        return default;
    }

    public ValueTask DisposeAsync() => UnbindAsync();
}
