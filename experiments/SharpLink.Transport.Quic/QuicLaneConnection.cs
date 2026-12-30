using System.IO.Pipelines;

namespace SharpLink.Transport.Quic;

/// <summary>An experimental session occupying four streams on one dedicated QUIC connection.</summary>
public sealed class QuicLaneConnection : ITransportConnection, IMultiLaneTransport
{
    internal static readonly SslApplicationProtocol Protocol = new("sharplink-lanes-exp1");
    private readonly QuicConnection _parent;
    private readonly QuicStream[] _lanes;
    private readonly QuicLaneStream _wire;
    private readonly QuicSessionConnection.SessionWriter _output;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _closing;

    private QuicLaneConnection(QuicConnection parent, QuicStream[] lanes)
    {
        _parent = parent;
        _lanes = lanes;
        LocalEndPoint = parent.LocalEndPoint;
        RemoteEndPoint = parent.RemoteEndPoint;
        _wire = new QuicLaneStream(lanes);
        _output = new QuicSessionConnection.SessionWriter(_wire);
        Input = new QuicSessionConnection.SessionReader(PipeReader.Create(_wire,
            new StreamPipeReaderOptions(bufferSize: 16 * 1024, leaveOpen: true)));
    }

    // Own the parent from entry, including partial setup and cancellation.
    internal static async ValueTask<QuicLaneConnection> BindAsync(QuicConnection parent, bool client,
        CancellationToken token)
    {
        var lanes = new QuicStream[QuicLaneStream.LaneCount];
        try
        {
            if (parent.SslProtocol != SslProtocols.Tls13 || parent.NegotiatedApplicationProtocol != Protocol)
                throw new AuthenticationException("Unexpected TLS version or QUIC lane ALPN.");
            for (byte i = 0; i < lanes.Length; i++)
            {
                var stream = client
                    ? await parent.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, token).ConfigureAwait(false)
                    : await parent.AcceptInboundStreamAsync(token).ConfigureAwait(false);
                // A server can observe the first bytes out of stream ID order.
                var index = stream.Id switch { 0 => 0, 4 => 1, 8 => 2, 12 => 3, _ => -1 };
                if (index < 0 || lanes[index] is not null || (client && index != i))
                {
                    stream.Abort(QuicAbortDirection.Both, QuicTransport.StreamError);
                    await stream.DisposeAsync().ConfigureAwait(false);
                    throw new InvalidDataException("Invalid QUIC lane stream ID.");
                }
                lanes[index] = stream;
                // A newly opened stream is only visible to the peer after its first write.
                var marker = new byte[] { i };
                if (client)
                    await stream.WriteAsync(marker, token).ConfigureAwait(false);
                else
                {
                    await stream.ReadExactlyAsync(marker, token).ConfigureAwait(false);
                    if (marker[0] != index)
                        throw new InvalidDataException("QUIC lane marker disagrees with stream ID.");
                }
            }
            token.ThrowIfCancellationRequested();
            return new QuicLaneConnection(parent, lanes);
        }
        catch
        {
            await ReleaseAsync(parent, lanes).ConfigureAwait(false);
            throw;
        }
    }

    public string Id { get; } = $"{Guid.NewGuid():N}/0";
    public EndPoint LocalEndPoint { get; }
    public EndPoint RemoteEndPoint { get; }
    public PipeReader Input { get; }
    public PipeWriter Output => _output;
    public TlsCipherSuite NegotiatedCipherSuite => _parent.NegotiatedCipherSuite;
    public long GetStreamId(RpcFramePriority priority) => _lanes[(int)priority].Id;
    internal Task Closed => _closed.Task;
    internal long[] Sent => _wire.Sent;
    internal long[] Received => _wire.Received;

    public ValueTask<FlushResult> WriteLaneAsync(RpcFramePriority priority, ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken = default)
        => Submit(priority, frame, default, cancellationToken);

    public ValueTask<FlushResult> WriteLaneVectoredAsync(RpcFramePriority priority,
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken = default)
        => Submit(priority, default, segments, cancellationToken);

    private ValueTask<FlushResult> Submit(RpcFramePriority priority, ReadOnlyMemory<byte> frame,
        ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closing) != 0, this);
        if (_output.UnflushedBytes != 0)
            throw new InvalidOperationException("Flush buffered pipe bytes before switching lanes.");
        return _wire.SubmitAsync(priority, frame, segments, token, _output.Stopping);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closing, 1) == 0)
            _ = StopAsync();
        return new ValueTask(Closed);
    }

    private async Task StopAsync()
    {
        try
        {
            try
            {
                _output.Complete();
                _wire.Abort();
                await Input.CompleteAsync().ConfigureAwait(false);
                await _wire.DrainAsync().ConfigureAwait(false);
            }
            finally
            {
                await ReleaseAsync(_parent, _lanes).ConfigureAwait(false);
            }
            _closed.TrySetResult();
        }
        catch (Exception error)
        {
            _closed.TrySetException(error);
        }
    }

    private static async Task ReleaseAsync(QuicConnection parent, QuicStream[] lanes)
    {
        try
        {
            await Task.WhenAll(lanes.OfType<QuicStream>().Select(async lane =>
            {
                try
                {
                    lane.Abort(QuicAbortDirection.Both, QuicTransport.StreamError);
                }
                catch (QuicException)
                {
                    // The connection may have already failed during setup.
                }
                finally
                {
                    await lane.DisposeAsync().ConfigureAwait(false);
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            await parent.DisposeAsync().ConfigureAwait(false);
        }
    }
}
