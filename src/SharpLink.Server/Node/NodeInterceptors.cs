using System.Runtime.CompilerServices;

namespace SharpLink;

internal sealed class NodePipeline(IEnumerable<SharpLinkInterceptorRegistration> registrations, bool outbound)
{
    private readonly DrainCounter _counter = new();
    private int _references = 1;
    internal readonly RpcGeneratedUnaryInterceptors? Chain = new SharpLinkInterceptorRegistry(
        registrations.Select(item => (item ?? throw new ArgumentException("Null interceptor.")).Stage).ToArray(),
        detachedResults: outbound).Capture();

    internal NodePipeline Enter(bool streaming)
    {
        Interlocked.Increment(ref _references);
        Interlocked.Increment(ref _counter.Calls);
        if (streaming) Interlocked.Increment(ref _counter.Streams);
        return this;
    }

    internal void Leave(bool streaming)
    {
        if (streaming) Interlocked.Decrement(ref _counter.Streams);
        Interlocked.Decrement(ref _counter.Calls);
        Release();
    }

    internal Retirement Retire()
    {
        Release();
        return new([_counter]);
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0) _counter.Completion.TrySetResult();
    }
}

public sealed partial class SharpLinkNode
{
    private NodePipeline _inbound = new([], false);
    private NodePipeline _outbound = new([], true);
    private readonly Guid _pipelineOwner = Guid.NewGuid();
    private long _pipelineRevision;

    /// <summary>Current revision shared by the inbound and outbound interceptor catalogs.</summary>
    public long InterceptorRevision => Volatile.Read(ref _pipelineRevision);

    /// <summary>Publishes one ordered interceptor chain. Existing calls retain their original chain through stream disposal.</summary>
    public ValueTask<ChangeReceipt> ReplaceInterceptorsAsync(IEnumerable<SharpLinkInterceptorRegistration> registrations,
        bool outbound = false, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        cancellationToken.ThrowIfCancellationRequested();
        var revision = expectedRevision ?? InterceptorRevision;
        var candidate = new NodePipeline(registrations, outbound);
        lock (_gate)
        {
            CheckMutable(cancellationToken);
            if (_pipelineRevision != revision) throw Conflict();
            var prior = outbound ? _outbound : _inbound;
            if (outbound) _outbound = candidate;
            else _inbound = candidate;
            return new(RecordChange(_pipelineOwner, ++_pipelineRevision, prior.Retire()));
        }
    }

    /// <summary>Attempts a revision-checked interceptor replacement.</summary>
    public ValueTask<ChangeResult<ChangeReceipt>> TryReplaceInterceptorsAsync(IEnumerable<SharpLinkInterceptorRegistration> registrations,
        bool outbound = false, long? expectedRevision = null, CancellationToken cancellationToken = default)
        => ChangeResult<ChangeReceipt>.TryAsync(() =>
            ReplaceInterceptorsAsync(registrations, outbound, expectedRevision, cancellationToken));

    private ChangeReceipt RecordChange(Guid owner, long revision, Retirement retirement)
    {
        var receipt = new ChangeReceipt(Guid.NewGuid(), PublisherEpoch, owner, revision, retirement, []);
        if (_history.Count == 256) _history.Dequeue();
        _history.Enqueue(receipt);
        _retirements.RemoveWhere(t => t.IsCompletedSuccessfully);
        if (!retirement.ReferencesReleased) _retirements.Add(retirement.WhenReleased);
        return receipt;
    }

    internal NodePipeline CaptureOutbound(bool stream)
    {
        lock (_gate)
        {
            if (_state != NodeState.Running) throw PeerSession.Unavailable();
            return _outbound.Enter(stream);
        }
    }
}

internal sealed class InterceptingBridge(IRpcGeneratedServerBridge inner)
    : IRpcGeneratedServerBridge, IRpcGeneratedUnaryServerBridge
{
    public ValueTask<TResponse> InvokeUnary<TRequest, TResponse, TTerminal>(in RpcMethodDescriptor method,
        long requestId, TRequest request, CancellationToken cancellationToken, in RpcGeneratedEntryDeadline deadline,
        TTerminal terminal) where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
        => deadline.TypedInterceptors!.InvokeAsync<TRequest, TResponse, TTerminal>(
            request, deadline.CreateInterceptorContext(method, cancellationToken), terminal);

    public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null)
        => inner.EnsureUserCodeEntry(requestId, callContext);

    public IAsyncEnumerable<T> CreateInboundStream<T>(long requestId, ushort streamId, IRpcCodec<T> codec,
        bool payloadNullable, CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
        => inner.CreateInboundStream(requestId, streamId, codec, payloadNullable, cancellationToken, callContext);

    public ValueTask PumpOutboundStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
        IRpcCodec<T> codec, RpcMethodDescriptor method, CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot? callContext = null)
        => inner.PumpOutboundStreamAsync(requestId, streamId, stream, codec, method, cancellationToken, callContext);
}

internal sealed partial class PeerChannel
{
    private sealed class TrackedInputs(IRpcClientStreamWriter inner, NodePipeline pipeline) : IRpcClientStreamWriter
    {
        public async ValueTask WriteAsync(IRpcClientStreamSink sink, long requestId, CancellationToken cancellationToken)
        {
            pipeline.Enter(true);
            try { await inner.WriteAsync(sink, requestId, cancellationToken).ConfigureAwait(false); }
            finally { pipeline.Leave(true); }
        }
    }

    private readonly struct Terminal<TRequest, TResponse>(Func<TRequest, SharpLinkMetadata?, ValueTask<TResponse>> send)
        : IRpcGeneratedUnaryTerminal<TRequest, TResponse>
    {
        public ValueTask<TResponse> InvokeAsync(TRequest request, SharpLinkMetadata? metadata) => send(request, metadata);
    }

    private static ValueTask<TResponse> Intercept<TRequest, TResponse>(RpcGeneratedUnaryInterceptors? chain,
        TRequest request, IRpcCodec<TRequest> codec, SharpLinkUnaryCallContext context,
        Func<TRequest, SharpLinkMetadata?, ValueTask<TResponse>> send)
    {
        if (chain == null || !chain.HasCallInterceptors(context.Method)) return send(request, context.Call.Metadata);
        var terminal = new Terminal<TRequest, TResponse>(send);
        return codec is IRpcGeneratedUnaryClientRequest<TRequest> view
            ? view.InterceptAsync<TResponse, Terminal<TRequest, TResponse>>(chain, request, context, terminal)
            : chain.InvokeAsync<TRequest, TResponse, Terminal<TRequest, TResponse>>(request, context, terminal);
    }

    private async ValueTask<TResponse> ScalarAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method, RpcDeadline deadline,
        TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse>? response, TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken token) where TStreams : struct, IRpcClientStreamWriter
    {
        token.ThrowIfCancellationRequested();
        using var module = Node.PinModule(_module);
        var pipeline = Node.CaptureOutbound(method.HasClientStreams);
        var trace = NodeTelemetry.Begin(false, method);
        Exception? failure = null;
        try
        {
            var context = new SharpLinkUnaryCallContext(method,
                new(null, null, metadata, deadline, Node.Clock), token);
            if (method.HasClientStreams && pipeline.Chain is { HasRequestMessages: true } chain)
                streams = streams.WithRequestInterceptors<TStreams>(chain, context);
            return await Intercept<TRequest, TResponse>(pipeline.Chain, request, codec, context, Send).ConfigureAwait(false);

            async ValueTask<TResponse> Send(TRequest value, SharpLinkMetadata? headers)
            {
                var bytes = Serialize(codec, value);
                if (response == null)
                {
                    await NotifyAsync(method, deadline, bytes, method.HasClientStreams ? new TrackedInputs(streams, pipeline) : streams, headers, token, trace).ConfigureAwait(false);
                    return default!;
                }
                return await InvokeAsync(method, deadline, bytes, response, method.HasClientStreams ? new TrackedInputs(streams, pipeline) : null,
                    headers, token, trace).ConfigureAwait(false);
            }
        }
        catch (Exception error) { failure = error; throw; }
        finally { trace?.Complete(failure); pipeline.Leave(method.HasClientStreams); }
    }

    private async IAsyncEnumerable<TResponse> OutputAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        RpcDeadline deadline, TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> response, TStreams streams,
        SharpLinkMetadata? metadata, IOutputLifetime owner, [EnumeratorCancellation] CancellationToken token)
        where TStreams : struct, IRpcClientStreamWriter
    {
        using var module = Node.PinModule(_module);
        var pipeline = Node.CaptureOutbound(true);
        var trace = NodeTelemetry.Begin(false, method);
        Exception? failure = null;
        var completed = false;
        try
        {
            var context = new SharpLinkUnaryCallContext(method, new(null, null, metadata, deadline, Node.Clock), token);
            if (method.HasClientStreams && pipeline.Chain is { HasRequestMessages: true } chain)
                streams = streams.WithRequestInterceptors<TStreams>(chain, context);
            var output = await Intercept<TRequest, IAsyncEnumerable<TResponse>>(pipeline.Chain, request, codec, context,
                (value, headers) => new(StreamAsync(method, deadline, Serialize(codec, value), response,
                    method.HasClientStreams ? new TrackedInputs(streams, pipeline) : null, headers, trace, owner, token))).ConfigureAwait(false);
            if (pipeline.Chain != null) output = pipeline.Chain.InterceptResponseMessages(output, context);
            await using var reader = output.GetAsyncEnumerator(token);
            while (true)
            {
                try { if (!await reader.MoveNextAsync().ConfigureAwait(false)) break; }
                catch (Exception error) { failure = error; throw; }
                yield return reader.Current;
            }
            completed = true;
        }
        finally
        {
            failure ??= owner.Failure;
            trace?.Complete(failure, !completed && failure == null);
            pipeline.Leave(true);
        }
    }
}
