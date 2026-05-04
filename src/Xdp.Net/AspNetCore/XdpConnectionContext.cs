using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Xdp.Net.Tcp;

namespace Xdp.Net.AspNetCore;

/// <summary>
/// Wraps an Xdp.Net <see cref="TcpConnection"/> in a Kestrel <see cref="ConnectionContext"/>.
/// Bridges TCP segment events to <see cref="IDuplexPipe"/> semantics so HTTP/1.1 and HTTP/2 just work.
/// </summary>
internal sealed class XdpConnectionContext : ConnectionContext,
    IConnectionIdFeature,
    IConnectionTransportFeature,
    IConnectionItemsFeature,
    IConnectionLifetimeFeature
{
    private readonly TcpStack _stack;
    private readonly TcpConnection _conn;
    private readonly Pipe _inboundPipe;     // bytes from peer -> Kestrel
    private readonly Pipe _outboundPipe;    // Kestrel writes -> peer
    private readonly CancellationTokenSource _connectionClosed = new();
    private readonly DuplexPipe _transport;
    private readonly Task _outboundLoop;
    private int _disposed;

    public XdpConnectionContext(TcpStack stack, TcpConnection conn)
    {
        _stack = stack;
        _conn  = conn;
        ConnectionId = Guid.NewGuid().ToString("N");

        _inboundPipe  = new Pipe(new PipeOptions(useSynchronizationContext: false));
        _outboundPipe = new Pipe(new PipeOptions(useSynchronizationContext: false));
        _transport    = new DuplexPipe(_inboundPipe.Reader, _outboundPipe.Writer);

        LocalEndPoint  = conn.Local;
        RemoteEndPoint = conn.Remote;

        Features = new FeatureCollection();
        Features.Set<IConnectionIdFeature>(this);
        Features.Set<IConnectionTransportFeature>(this);
        Features.Set<IConnectionItemsFeature>(this);
        Features.Set<IConnectionLifetimeFeature>(this);

        // Inbound: route TCP data into the inbound pipe.
        conn.OnData += async (_unused, data) =>
        {
            try
            {
                var mem = _inboundPipe.Writer.GetMemory(data.Length);
                data.CopyTo(mem);
                _inboundPipe.Writer.Advance(data.Length);
                _ = await _inboundPipe.Writer.FlushAsync();
            }
            catch
            {
                /* writer completed */
            }
        };

        // Closure: complete both pipes and signal lifetime token.
        conn.OnClosed += _ =>
        {
            try { _inboundPipe.Writer.Complete(); } catch { }
            try { _outboundPipe.Reader.Complete(); } catch { }
            try { _connectionClosed.Cancel(); } catch { }
        };

        // Outbound: drain Kestrel's writes and push through the TCP stack.
        _outboundLoop = Task.Run(OutboundPumpAsync);
    }

    public override IDuplexPipe Transport
    {
        get => _transport;
        set => throw new NotSupportedException();
    }
    public override string ConnectionId { get; set; }
    public override IFeatureCollection Features { get; }
    public override IDictionary<object, object?> Items { get; set; } = new ConnectionItems();
    public override CancellationToken ConnectionClosed
    {
        get => _connectionClosed.Token;
        set { /* Kestrel sets, but we own ours */ }
    }

    public override void Abort(ConnectionAbortedException? abortReason)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _outboundPipe.Reader.Complete();
        }
        catch
        {
        }

        try
        {
            _inboundPipe.Writer.Complete();
        }
        catch
        {
        }

        try
        {
            _stack.Abort(_conn);
        }
        catch
        {
        }

        try
        {
            _connectionClosed.Cancel();
        }
        catch
        {
        }
    }

    public override ValueTask DisposeAsync()
    {
        Abort(null);
        return default;
    }

    private async Task OutboundPumpAsync()
    {
        var reader = _outboundPipe.Reader;
        try
        {
            while (true)
            {
                var result = await reader.ReadAsync(_connectionClosed.Token);
                var buffer = result.Buffer;

                foreach (var segment in buffer)
                {
                    if (segment.Length == 0)
                    {
                        continue;
                    }
                    if (_conn.State != TcpState.Established)
                    {
                        goto done;
                    }
                    await _stack.SendAsync(_conn, segment, _connectionClosed.Token);
                }

                reader.AdvanceTo(buffer.End);

                if (result.IsCompleted)
                {
                    break;
                }
                if (result.IsCanceled)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            try { reader.Complete(ex); } catch { }
            return;
        }
done:
        try
        {
           reader.Complete();
        }
        catch
        {
        }

        // After Kestrel signals end-of-output, do a graceful FIN.
        try
        {
            _stack.Close(_conn);
        }
        catch
        {
        }
    }

    private sealed class DuplexPipe(PipeReader reader, PipeWriter writer) : IDuplexPipe
    {
        public PipeReader Input { get; } = reader;
        public PipeWriter Output { get; } = writer;
    }
}
