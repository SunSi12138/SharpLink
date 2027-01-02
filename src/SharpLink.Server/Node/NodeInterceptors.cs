using System.Runtime.CompilerServices;

namespace SharpLink;

internal sealed class NodePipeline : DeadlineCancellation.ICallbackLease
{
    private readonly DrainCounter _counter;
    private readonly DeadlineCancellation? _shared;
    private int _references = 1;
    internal readonly RpcGeneratedUnaryInterceptors? Chain;

    internal NodePipeline(IEnumerable<SharpLinkInterceptorRegistration> registrations, bool outbound)
    {
        Chain = new SharpLinkInterceptorRegistry(
            registrations.Select(item => (item ?? throw new ArgumentException("Null interceptor.")).Stage).ToArray(),
            detachedResults: outbound).Capture();
        _counter = new(outbound ? new Lock() : null);
        if (!outbound) return;
        // Even a call without a matching stage captures this generation. A
        // common retirement signal covers calls with no caller cancellation.
        _shared = new(Timeout.InfiniteTimeSpan, TimeProvider.System, default);
        _counter.TrackBudget(_shared);
    }

    internal DeadlineCancellation EnterPlain(CancellationToken caller, CancellationToken consumer = default,
        RetryDeadline? retry = null)
    {
        if (!caller.CanBeCanceled) return _shared!;
        // The caller and grace expiry race for one cause. Keep the token used
        // by framework waits separate from application cancellation callbacks.
        var source = new DeadlineCancellation(Timeout.InfiniteTimeSpan, TimeProvider.System, caller,
            separateWait: true, consumer: consumer, retry: retry);
        _counter.TrackBudget(source);
        return source;
    }

    internal void LeavePlain(DeadlineCancellation? source)
    {
        if (source == null || source == _shared) return;
        _counter.UntrackBudget(source);
        source.Dispose();
    }

    internal NodePipeline Enter(bool streaming)
    {
        Retain();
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

    internal void TrackInbound(Lock gate, object lease, DeadlineCancellation? source)
    {
        if (Chain != null) source?.HoldPipeline(this);
        _counter.Track(gate, lease, source);
    }

    internal void LeaveInbound(object lease, bool stream)
    {
        _counter.Untrack(lease);
        Leave(stream);
    }

    internal void TrackBudget(DeadlineCancellation source)
    {
        source.HoldPipeline(this);
        _counter.TrackBudget(source);
    }

    internal void UntrackBudget(DeadlineCancellation source) => _counter.UntrackBudget(source);

    internal Retirement Retire(TimeProvider? clock = null)
    {
        Release();
        return new([_counter], clock);
    }

    internal void Retain() => Interlocked.Increment(ref _references);

    void DeadlineCancellation.ICallbackLease.Release() => Release();

    internal void Release()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        _counter.Clear();
        _shared?.Dispose();
        _counter.Completion.TrySetResult();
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
    /// <summary>Current interceptor policy revision and owner, including the initial revision zero.</summary>
    public RpcChangeRevision InterceptorRevisionStamp => new(PublisherEpoch, _pipelineOwner, InterceptorRevision);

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
            return new(RecordChange(_pipelineOwner, ++_pipelineRevision, prior.Retire(Clock)));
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
        TrackRetirement(retirement.WhenReleased);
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
    // The logical call and each active writer share one streaming lease.
    // A result may precede an uncooperative producer's last MoveNext.
    internal sealed class TrackedInputs(NodePipeline pipeline) : IRpcClientStreamWriter
    {
        private int _owners = 1;
        private IRpcClientStreamWriter _inner = null!;
        private DeadlineCancellation? _messages;

        // A peer may close its inputs while response stages are still
        // entitled to a successful result. Only request hooks need this
        // separate signal. The original call still owns the sole deadline.
        internal SharpLinkUnaryCallContext MessageContext(SharpLinkUnaryCallContext context)
        {
            var stop = new DeadlineCancellation(Timeout.InfiniteTimeSpan, context.Call.Clock!, default);
            stop.HoldPipeline(pipeline);
            Interlocked.Exchange(ref _messages, stop);
            // Pair publication with the budget's cancellation observer.
            if (context.CancellationToken.IsCancellationRequested) StopMessages();
            return new(context.Method, context.Call, stop.Token) { DeadlineSink = context.DeadlineSink };
        }

        internal void StopMessages()
        {
            // A competing stop may already have claimed its cause without
            // publishing it yet. Join only publication, never user callbacks.
            if (Volatile.Read(ref _messages) is { } messages)
                lock (messages) messages.Stop();
        }

        internal void StopRemainingInputs()
        {
            if (Volatile.Read(ref _owners) > 1) StopMessages();
        }

        internal TrackedInputs Attach(IRpcClientStreamWriter inner)
        {
            _inner = inner;
            return this;
        }

        public async ValueTask WriteAsync(IRpcClientStreamSink sink, long requestId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _owners);
            try
            {
                // The remote result can stop the physical upload before
                // this writer acquires its share of the lease.
                if (cancellationToken.IsCancellationRequested) StopMessages();
                await _inner.WriteAsync(sink, requestId, cancellationToken).ConfigureAwait(false);
            }
            finally { Leave(); }
        }

        internal void Leave()
        {
            if (Interlocked.Decrement(ref _owners) != 0) return;
            _messages?.Dispose();
            pipeline.Leave(true);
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

    // Only the terminal knows which metadata the last Around stage forwarded.
    // Keep the transport's private observation off the item context.
    private static TStreams InterceptInputs<TStreams>(TStreams streams, NodePipeline pipeline, TrackedInputs? upload,
        SharpLinkUnaryCallContext context, SharpLinkMetadata? headers) where TStreams : struct, IRpcClientStreamWriter
        => upload != null && pipeline.Chain is { HasRequestMessages: true } chain
            ? streams.WithRequestInterceptors<TStreams>(chain, upload.MessageContext(context.WithMetadata(headers?.RequestOnly)))
            : streams;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<TResponse> ScalarAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method, RpcDeadline deadline,
        TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse>? response, TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken token) where TStreams : struct, IRpcClientStreamWriter
    {
        token.ThrowIfCancellationRequested();
        if (deadline.Source is ForeignParentDeadline parent) parent.Refresh(ref deadline, Node.Clock);
        using var module = Node.PinModule(_module);
        var pipeline = Node.CaptureOutbound(method.HasClientStreams);
        var upload = method.HasClientStreams ? new TrackedInputs(pipeline) : null;
        var trace = NodeTelemetry.Begin(false, method);
        Exception? failure = null;
        InterceptorBudget? budget = null;
        DeadlineCancellation? plain = null;
        try
        {
            var retry = token.CanBeCanceled && Attempts(method) > 1 ? new RetryDeadline(deadline, Node.Clock) : null;
            if (pipeline.Chain?.AppliesTo(method) != true)
            {
                plain = pipeline.EnterPlain(token, retry: retry);
                return await SendScalarAsync(method, deadline, request, codec, response, streams, metadata,
                    plain.WaitToken, upload, trace, plain: plain).ConfigureAwait(false);
            }

            trace?.Failure?.Stage(RpcFailureStage.Interceptor);
            budget = new(deadline, Node.Clock, token, Node.InterceptorShutdown, retry: retry) { Upload = upload };
            pipeline.TrackBudget(budget.Cancellation);
            return await InterceptScalarAsync(method, deadline, request, codec, response, streams, metadata,
                pipeline, budget, trace).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (plain != null && error.CancellationToken == plain.WaitToken)
        {
            throw failure = PlainFailure(plain, error);
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            trace?.Complete(failure, caller: token, interceptor: budget?.Cancellation ?? plain);
            pipeline.LeavePlain(plain);
            if (budget != null) budget.Release(pipeline, method.HasClientStreams, module);
            else if (upload != null) upload.Leave();
            else pipeline.Leave(false);
        }
    }

    internal static Exception PlainFailure(DeadlineCancellation source, OperationCanceledException error)
    {
        if (source.StoppedByOwner) return PeerSession.Unavailable();
        if (source.TimedOut) return PeerSession.Deadline();
        return source.CallerCancellation is { IsCancellationRequested: true } caller
            ? new OperationCanceledException(caller) : error;
    }

    // Keep all closures and interceptor contexts off the unobserved path.
    private ValueTask<TResponse> InterceptScalarAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        RpcDeadline deadline, TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse>? response,
        TStreams streams, SharpLinkMetadata? metadata, NodePipeline pipeline, InterceptorBudget budget,
        NodeTelemetry.Scope? trace) where TStreams : struct, IRpcClientStreamWriter
    {
        var context = new SharpLinkUnaryCallContext(method,
            new(null, null, metadata, deadline, Node.Clock), budget.Token);
        return budget.RunAsync(() => Intercept<TRequest, TResponse>(pipeline.Chain, request, codec, context, Send));

        ValueTask<TResponse> Send(TRequest value, SharpLinkMetadata? headers)
        {
            budget.Check();
            try
            {
                var inputs = InterceptInputs(streams, pipeline, budget.Upload, context, headers);
                var pending = SendScalarAsync(method, deadline, value, codec, response, inputs, headers, budget.Token,
                    budget.Upload, trace, budget);
                var progress = trace?.Failure;
                if (progress == null && (budget.Upload == null || !pipeline.Chain!.HasRequestMessages)) return pending;
                if (!pending.IsCompletedSuccessfully) return ObserveNextAsync(pending, progress, budget.Upload);
                budget.Upload?.StopRemainingInputs();
                return pending;
            }
            catch (Exception error)
            {
                trace?.Failure?.NextFailed(error);
                throw;
            }
        }
    }

    // A response hook may itself wait for the input hook to stop. Publish
    // the input signal before handing next's result back to user code,
    // independently of any blocked registrations on the wire upload token.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<T> ObserveNextAsync<T>(ValueTask<T> pending, RpcFailureTrace? progress, TrackedInputs? upload)
    {
        try { return await pending.ConfigureAwait(false); }
        catch (Exception error)
        {
            progress?.NextFailed(error);
            throw;
        }
        finally { upload?.StopRemainingInputs(); }
    }

    private ValueTask<TResponse> SendScalarAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        RpcDeadline deadline, TRequest value, IRpcCodec<TRequest> codec, IRpcCodec<TResponse>? response,
        TStreams streams, SharpLinkMetadata? headers, CancellationToken token, TrackedInputs? upload,
        NodeTelemetry.Scope? trace, InterceptorBudget? interceptor = null, DeadlineCancellation? plain = null)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var inputs = upload?.Attach(streams);
        trace?.Failure?.Stage(RpcFailureStage.Encode);
        var bytes = Serialize(codec, value, allowRetention: response != null, interceptor: interceptor) with { Plain = plain };
        if (response != null)
            return InvokeAsync(method, deadline, bytes, response, inputs, headers, token, trace);
        return FinishNotification(NotifyAsync(method, deadline, bytes,
            inputs is null ? streams : inputs, headers, token, trace));

        static async ValueTask<TResponse> FinishNotification(ValueTask pending)
        {
            await pending.ConfigureAwait(false);
            return default!;
        }
    }

    private async IAsyncEnumerable<TResponse> OutputAsync<TRequest, TResponse, TStreams>(RpcMethodDescriptor method,
        RpcDeadline deadline, TRequest request, IRpcCodec<TRequest> codec, IRpcCodec<TResponse> response, TStreams streams,
        SharpLinkMetadata? metadata, IOutputLifetime owner, CancellationToken token,
        [EnumeratorCancellation] CancellationToken consumer = default) where TStreams : struct, IRpcClientStreamWriter
    {
        // Keep the invocation and enumeration tokens separate. A compiler-
        // linked token can lag either caller behind a blocking registration.
        token.ThrowIfCancellationRequested();
        consumer.ThrowIfCancellationRequested();
        if (!token.CanBeCanceled) token = consumer;
        // The probe may have returned between creating the enumerable and
        // its first pull. A deferred stream must not start a new probe then.
        if (_probe != null) deadline = _probe.Limit(deadline);
        if (deadline.Source is ForeignParentDeadline parent) parent.Refresh(ref deadline, Node.Clock);
        using var module = Node.PinModule(_module);
        var pipeline = Node.CaptureOutbound(true);
        var upload = method.HasClientStreams ? new TrackedInputs(pipeline) : null;
        var trace = NodeTelemetry.Begin(false, method);
        Exception? failure = null;
        var completed = false;
        InterceptorBudget? budget = null;
        DeadlineCancellation? plain = null;
        IAsyncEnumerator<TResponse>? reader = null;
        try
        {
            try
            {
                IAsyncEnumerable<TResponse> output;
                if (pipeline.Chain?.AppliesTo(method) == true)
                {
                    trace?.Failure?.Stage(RpcFailureStage.Interceptor);
                    budget = new(deadline, Node.Clock, token, Node.InterceptorShutdown, consumer) { Upload = upload };
                    pipeline.TrackBudget(budget.Cancellation);
                    output = InterceptOutputAsync(method, deadline, request, codec, response, streams,
                        metadata, pipeline, trace, owner, budget);
                }
                else
                {
                    // The first pull already owns the pipeline and module.
                    // Without any matching interceptor there is no replacement
                    // stream or late next to guard on every subsequent item.
                    trace?.Failure?.Stage(RpcFailureStage.Encode);
                    plain = pipeline.EnterPlain(token, consumer);
                    var bytes = Serialize(codec, request) with { Plain = plain };
                    output = await OpenOutputAsync(method, deadline, bytes, response, upload?.Attach(streams),
                        metadata, trace, owner, plain.WaitToken).ConfigureAwait(false);
                }
                reader = output.GetAsyncEnumerator(plain?.WaitToken ?? token);
            }
            catch (OperationCanceledException error) when (plain != null && error.CancellationToken == plain.WaitToken)
            {
                throw failure = PlainFailure(plain, error);
            }
            catch (Exception error) { failure = error; throw; }

            while (true)
            {
                try { if (!await reader.MoveNextAsync().ConfigureAwait(false)) break; }
                catch (OperationCanceledException error) when (plain != null && error.CancellationToken == plain.WaitToken)
                {
                    throw failure = PlainFailure(plain, error);
                }
                catch (Exception error) { failure = error; throw; }
                yield return reader.Current;
            }
            completed = true;
        }
        finally
        {
            try { if (reader != null) await reader.DisposeAsync().ConfigureAwait(false); }
            catch (OperationCanceledException error) when (plain != null && error.CancellationToken == plain.WaitToken)
            {
                throw failure = PlainFailure(plain, error);
            }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                failure ??= owner.Failure;
                var cancellation = budget?.Cancellation ?? plain;
                trace?.Complete(failure, !completed && failure == null,
                    caller: cancellation?.CallerCancellation ?? token, interceptor: cancellation);
                pipeline.LeavePlain(plain);
                if (budget != null) budget.Release(pipeline, true, module);
                else if (upload != null) upload.Leave();
                else pipeline.Leave(true);
            }
        }
    }

    private async IAsyncEnumerable<TResponse> InterceptOutputAsync<TRequest, TResponse, TStreams>(
        RpcMethodDescriptor method, RpcDeadline deadline, TRequest request, IRpcCodec<TRequest> codec,
        IRpcCodec<TResponse> response, TStreams streams, SharpLinkMetadata? metadata, NodePipeline pipeline,
        NodeTelemetry.Scope? trace, IOutputLifetime owner, InterceptorBudget budget)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var watch = owner.ObserveBudget(budget);
        var next = new PeerOutput<TResponse>.Continuation(budget.Token);
        IAsyncEnumerator<TResponse>? reader = null;
        var readFailed = false;
        try
        {
            var context = new SharpLinkUnaryCallContext(method, new(null, null, metadata, deadline, Node.Clock), budget.Token);
            TResponse current = default!;
            ReadOnlyMemory<UnaryInterceptorStage> stages = default;
            Func<ValueTask<bool>> move = MoveAsync;
            while (true)
            {
                try { if (!await budget.RunAsync(move).ConfigureAwait(false)) break; }
                catch { readFailed = true; throw; }
                yield return current;
            }

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<bool> MoveAsync()
            {
                if (reader == null)
                {
                    // A downstream stage can return a replacement before Send.
                    // Track explicit clears as well as forwarded headers through opening.
                    var chain = pipeline.Chain!;
                    var forwarded = chain.HasResponseMessages && chain.HasCallInterceptors(method)
                        ? new OutputInterceptorState(context.DeadlineSink, metadata) : null;
                    IAsyncEnumerable<TResponse> output;
                    try
                    {
                        var opening = forwarded == null ? context : context with { DeadlineSink = forwarded };
                        output = await Intercept<TRequest, IAsyncEnumerable<TResponse>>(chain, request, codec, opening, Send)
                            .ConfigureAwait(false);
                        if (forwarded != null) context = context.WithMetadata(forwarded.Metadata);
                    }
                    finally { forwarded?.Close(); }
                    // A late opening must not start the replacement's enumerator factory.
                    budget.Check();
                    // An await-foreach wrapper disposes its source inside MoveNext.
                    // Keep replacement disposal here so it cannot mask a read error.
                    if (ReferenceEquals(output, next)) output = chain.InterceptResponseMessages(output, context);
                    else stages = chain.ResponseMessageStages<TResponse>();
                    reader = output.GetAsyncEnumerator(context.CancellationToken);
                    // The factory can block too. Keep the acquired reader for CloseAsync
                    // even if the budget ran out before the first pull.
                    budget.Check();
                }
                if (!await reader.MoveNextAsync().ConfigureAwait(false)) return false;
                // A delayed move can complete after the logical caller has already left.
                budget.Check();
                // A replacement's Current is user code too. Keep it inside the
                // same pending operation so disposal cannot race a blocked getter.
                current = reader.Current;
                if (!stages.IsEmpty || current is null && !method.ResponseNullable)
                    current = RpcGeneratedUnaryInterceptors.TransformMessage(current, context, stages.Span,
                        response: true, method.ResponseNullable, context.CancellationToken);
                budget.Check();
                return true;
            }

            ValueTask<IAsyncEnumerable<TResponse>> Send(TRequest value, SharpLinkMetadata? headers)
            {
                budget.Check();
                // A stage can invoke next once but enumerate its result twice.
                // Claim the inner stream before it can select a route or start an upload.
                var progress = trace?.Failure;
                progress?.Stage(RpcFailureStage.Encode);
                PeerRequest encoded;
                try { encoded = Serialize(codec, value, interceptor: budget); }
                catch (Exception error)
                {
                    progress?.NextFailed(error);
                    throw;
                }
                var inputs = InterceptInputs(streams, pipeline, budget.Upload, context, headers);
                var source = StreamAsync(method, deadline, encoded, response,
                    budget.Upload?.Attach(inputs), headers, trace, owner, default);
                // The stream is lazy. Control returns to the interceptor until
                // the first pull starts preparation.
                progress?.Stage(RpcFailureStage.Interceptor);
                return new(next.Attach(source));
            }
        }
        finally
        {
            watch.Dispose();
            await budget.CloseAsync(() => reader?.DisposeAsync() ?? default, next.Close(budget), readFailed).ConfigureAwait(false);
        }
    }
}

// User stages may block synchronously, never observe cancellation, or stall
// while disposing a replacement stream. Bound the observation independently
// while preserving the original interceptor and plugin leases until they exit.
internal sealed class InterceptorBudget : ICallCancellationObserver
{
    private readonly RpcDeadline _deadline;
    private readonly TimeProvider _clock;
    private readonly DeadlineCancellation _stop;
    private Task? _pending;
    internal PeerChannel.TrackedInputs? Upload;
    private IOutputInterruption? _output;
    private IQueuedAttempt? _attempt;
    internal CancellationToken Token { get; }

    internal DeadlineCancellation Cancellation => _stop;

    internal InterceptorBudget(RpcDeadline deadline, TimeProvider clock, CancellationToken caller, CancellationToken shutdown,
        CancellationToken consumer = default, RetryDeadline? retry = null)
    {
        _clock = clock;
        var customClock = !ReferenceEquals(clock, TimeProvider.System);
        var due = customClock ? Timeout.InfiniteTimeSpan : deadline.GetRemaining(clock);
        _stop = new(due, clock, caller, shutdown, separateWait: true, observer: this, consumer: consumer, retry: retry);
        if (customClock)
        {
            try { _stop.ArmOutbound(ref deadline, clock); }
            catch { _stop.Dispose(); throw; }
        }
        _deadline = deadline;
        Token = _stop.Token;
        if (deadline.Source is ForeignParentDeadline parent) parent.Observe(_stop);
    }

    internal CancellationToken WaitToken => _stop.WaitToken;
    // After CloseAsync returns, an interrupted read or disposal can still own the iterator.
    internal Task? Pending => Volatile.Read(ref _pending);

    // User callbacks on Token can block indefinitely. Arbitrate the queued
    // attempt before signalling the private waiter. Only this physical call
    // can be withdrawn, even if its cleanup overlaps a subsequent retry.
    void ICallCancellationObserver.OnCancellation(DeadlineCancellation reason)
    {
        Volatile.Read(ref _attempt)?.Withdraw();
        Upload?.StopMessages();
    }

    internal void ObserveAttempt(IQueuedAttempt attempt) => Interlocked.Exchange(ref _attempt, attempt);
    internal void ForgetAttempt(IQueuedAttempt attempt) => Interlocked.CompareExchange(ref _attempt, null, attempt);

    internal void ObserveOutput(IOutputInterruption? output) => Interlocked.Exchange(ref _output, output);

    internal volatile bool AbandoningOutput;

    internal Task AbandonOutput(CancellationTokenSource stop)
    {
        AbandoningOutput = true;
        // CancelAsync publishes immediately but a blocked callback can delay
        // propagation to the wire call. Withdraw its queue entry directly.
        var callbacks = stop.CancelAsync();
        Volatile.Read(ref _output)?.Interrupt(stop.Token);
        return callbacks;
    }

    internal Exception Failure()
    {
        // Never wait for an interrupted MoveNext or a user cancellation callback.
        if (Token.IsCancellationRequested && Volatile.Read(ref _output)?.Interrupt(Token) is { } failure)
            return failure;
        if (_stop.StoppedByOwner) return PeerSession.Unavailable();
        return _stop.CallerCancellation is { IsCancellationRequested: true } caller
            ? new OperationCanceledException(caller) : PeerSession.Deadline();
    }

    internal void Check()
    {
        // Even a same-clock timestamp read can run application code that
        // cancels the caller or stops this node before an interceptor enters.
        _stop.ObserveCallerCancellation();
        if (Token.IsCancellationRequested || _deadline.IsExpired(_clock)) throw Failure();
        _stop.ObserveCallerCancellation();
        if (_stop.IsSignalled) throw Failure();
        if (_deadline.Source is ForeignParentDeadline parent)
        {
            var local = _deadline;
            parent.Refresh(ref local, _clock, out var expired);
            // Cancellation can win during sampling even when time remains.
            _stop.ObserveCallerCancellation();
            if (expired || _stop.IsSignalled) throw Failure();
        }
    }

    internal async ValueTask<T> RunAsync<T>(Func<ValueTask<T>> action)
    {
        Check();
        var pending = Task.Run(async () =>
        {
            Check();
            return await action().ConfigureAwait(false);
        });
        _pending = pending;
        try { return await pending.WaitAsync(_stop.WaitToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { throw Failure(); }
    }

    internal async ValueTask CloseAsync(Func<ValueTask> dispose, Task? next, bool readFailed)
    {
        var prior = _pending;
        var closing = Task.Run(async () =>
        {
            if (prior != null) await prior.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // Read the enumerator only here. A delayed first MoveNext may still
            // be obtaining it while the caller is observing the deadline.
            await dispose().ConfigureAwait(false);
        });
        // A detached next must retain the pipeline, module and dynamic plan
        // without keeping the caller waiting on the abandoned read.
        _pending = next == null || next.IsCompletedSuccessfully ? closing : Task.WhenAll(closing, next);
        try { await closing.WaitAsync(_stop.WaitToken).ConfigureAwait(false); }
        catch (Exception error) when (readFailed || error is OperationCanceledException && Token.IsCancellationRequested)
        {
            // Keep the read failure. The disposal itself may still be pending
            // if only the wait was cancelled.
            _ = ObserveDisposalAsync(closing);
        }
    }

    private async Task ObserveDisposalAsync(Task closing)
    {
        try { await closing.ConfigureAwait(false); }
        catch (OperationCanceledException) when (Token.IsCancellationRequested) { }
        catch (Exception error)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static name =>
            {
                try { System.Diagnostics.Trace.TraceError("Interceptor stream disposal failed: {0}", name); }
                catch (Exception) { /* Diagnostics cannot change the call result. */ }
            }, error.GetType().Name, preferLocal: false);
        }
    }

    internal void Release(NodePipeline pipeline, bool streaming, ModuleAssets? module)
    {
        if (_pending is { IsCompleted: false } pending)
        {
            _ = ReleaseAfterAsync(pending, pipeline, streaming, module?.Retain());
            return;
        }
        _ = _pending?.Exception;
        Finish(pipeline, streaming);
    }

    private async Task ReleaseAfterAsync(Task pending, NodePipeline pipeline, bool streaming, ModuleAssets? retained)
    {
        try
        {
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            retained?.Release();
        }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Interceptor cleanup failed: {0}", error); }
        finally { Finish(pipeline, streaming); }
    }

    private void Finish(NodePipeline pipeline, bool streaming)
    {
        _pending = null;
        if (_deadline.Source is ForeignParentDeadline parent) parent.StopObserving();
        // The upload token may still be running other registrations. Signal
        // a live input hook directly before detaching the logical budget.
        Upload?.StopRemainingInputs();
        _stop.Dispose();
        pipeline.UntrackBudget(_stop);
        if (Upload != null) Upload.Leave();
        else pipeline.Leave(streaming);
        Upload = null;
    }
}
