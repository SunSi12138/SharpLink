using System.Runtime.CompilerServices;

namespace SharpLink.Client;

internal static class SharpLinkModuleRpcChannel
{
    internal static ValueTask<TResponse> InvokeUnaryWithModule<TRequest, TResponse>(SharpLinkClient inner,
        SharpLinkDynamicModule module, RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken, SharpLinkClient.PreparedBindingSite prepared,
        in SharpLinkParentDeadline parent = default, RpcMetricIdentity? metricIdentity = null, int localMethodSlot = 0)
    {
        if (!module.TryAcquire(false, out var lease))
            return ValueTask.FromException<TResponse>(Draining());
        var combined = Combine(cancellationToken, module.ForcedCancellation);
        var selection = new SharpLinkClient.TypedInterceptorSelection(inner.CaptureTypedInterceptors(in method));
        if (selection.Snapshot is not null)
        {
            var lifetime = new UnaryModuleLifetime(lease, combined.Source);
            try
            {
                return AwaitTypedModuleUnaryAsync(inner.InvokeUnary(method, request, requestCodec, responseCodec,
                    metadata, combined.Token, prepared, in parent, metricIdentity, lifetime, selection, localMethodSlot), lifetime);
            }
            catch { lifetime.Release(); throw; }
        }
        try
        {
            var call = inner.InvokeUnary(method, request, requestCodec, responseCodec, metadata, combined.Token,
                prepared, in parent, metricIdentity, typedSelection: selection, localMethodSlot: localMethodSlot);
            if (call.IsCompletedSuccessfully)
            {
                lease.Dispose();
                combined.Dispose();
                return call;
            }
            // A collectible result would also make the pooling builder's
            // thread-static cache collectible (dotnet/runtime#134983).
            return typeof(TResponse).IsCollectible
                ? AwaitAsync(call, lease, combined)
                : AwaitPooledUnaryAsync(call, lease, combined);
        }
        catch { lease.Dispose(); combined.Dispose(); throw; }
    }

    private static async ValueTask AwaitTypedModuleAsync(ValueTask result, UnaryModuleLifetime lifetime)
    {
        try { await result.ConfigureAwait(false); }
        finally { lifetime.Release(); }
    }

    private static async ValueTask<T> AwaitTypedModuleUnaryAsync<T>(ValueTask<T> result, UnaryModuleLifetime lifetime)
    {
        try { return await result.ConfigureAwait(false); }
        finally { lifetime.Release(); }
    }

    internal static ValueTask InvokeOneWayWithModule<TRequest, TStreams>(SharpLinkClient inner,
        SharpLinkDynamicModule module, RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, in TStreams streams, SharpLinkMetadata? metadata,
        CancellationToken cancellationToken, SharpLinkClient.PreparedBindingSite prepared, RpcMetricIdentity? metricIdentity = null,
        in SharpLinkParentDeadline parent = default, int localMethodSlot = 0)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (!module.TryAcquire(method.HasClientStreams, out var lease))
            return ValueTask.FromException(Draining());
        var combined = Combine(cancellationToken, module.ForcedCancellation);
        var selection = new SharpLinkClient.TypedInterceptorSelection(inner.CaptureTypedInterceptors(in method));
        if (selection.Snapshot is { } typed && typed.HasCallInterceptors(in method))
        {
            var lifetime = new UnaryModuleLifetime(lease, combined.Source, stream: true);
            try
            {
                return AwaitTypedModuleAsync(inner.InvokeOneWay(method, request, requestCodec, streams, metadata,
                    combined.Token, prepared, metricIdentity, lifetime.InputOwner, selection, in parent, localMethodSlot: localMethodSlot), lifetime);
            }
            catch { lifetime.Release(); throw; }
        }
        try
        {
            var call = inner.InvokeOneWay(method, request, requestCodec, streams, metadata, combined.Token, prepared,
                metricIdentity, typedSelection: selection, parent: in parent, localMethodSlot: localMethodSlot);
            if (call.IsCompletedSuccessfully)
            {
                lease.Dispose();
                combined.Dispose();
                return call;
            }
            return AwaitAsync(call, lease, combined);
        }
        catch { lease.Dispose(); combined.Dispose(); throw; }
    }

    internal static ValueTask<TResponse> InvokeClientStreamingWithModule<TRequest, TResponse, TStreams>(
        SharpLinkClient inner, SharpLinkDynamicModule module, RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkClient.PreparedBindingSite prepared, RpcMetricIdentity? metricIdentity = null,
        in SharpLinkParentDeadline parent = default, int localMethodSlot = 0)
        where TStreams : struct, IRpcClientStreamWriter
    {
        if (!module.TryAcquire(true, out var lease))
            return ValueTask.FromException<TResponse>(Draining());
        if (!module.TryAcquire(true, out var producerLease))
        {
            lease.Dispose();
            return ValueTask.FromException<TResponse>(Draining());
        }
        var combined = Combine(cancellationToken, module.ForcedCancellation);
        var selection = new SharpLinkClient.TypedInterceptorSelection(inner.CaptureTypedInterceptors(in method));
        if (selection.Snapshot is { } typed && typed.HasCallInterceptors(in method))
        {
            var lifetime = new UnaryModuleLifetime(lease, combined.Source, stream: true, producer: producerLease);
            try
            {
                return AwaitTypedModuleUnaryAsync(inner.InvokeClientStreaming(method, request, requestCodec, responseCodec,
                    streams, metadata, combined.Token, prepared, lifetime.InputOwner, metricIdentity, selection, in parent,
                    localMethodSlot), lifetime);
            }
            catch { lifetime.Release(); throw; }
        }
        var producerLifetime = new SharpLinkClientStreamModuleLeaseOwner(producerLease);
        try
        {
            var call = inner.InvokeClientStreaming(method, request, requestCodec, responseCodec, streams,
                metadata, combined.Token, prepared, producerLifetime, metricIdentity, selection, in parent, localMethodSlot);
            if (call.IsCompletedSuccessfully)
            {
                lease.Dispose();
                producerLifetime.Dispose();
                combined.Dispose();
                return call;
            }
            return AwaitAsync(call, lease, combined, producerLifetime);
        }
        catch { lease.Dispose(); producerLifetime.Dispose(); combined.Dispose(); throw; }
    }

    internal static IAsyncEnumerable<TResponse> InvokeServerStreamingDeferred<TRequest, TResponse>(
        SharpLinkClient inner, SharpLinkDynamicModule? module, RpcMethodDescriptor method,
        in TRequest request, IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkClient.PreparedBindingSite prepared, RpcMetricIdentity? metricIdentity = null,
        in SharpLinkParentDeadline parent = default, int localMethodSlot = 0)
    {
        var control = inner.ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: false, in parent, metricIdentity) with
        { PreparedSite = prepared, LocalMethodSlot = localMethodSlot };
        if (module is not null)
            return new ModuleOutput<TResponse>(EnumerateModuleServerStream(inner, module, method, request,
                requestCodec, responseCodec, control, cancellationToken, metricIdentity));

        return control.Deadline.HasValue
            ? new StaticServerStreamingInvocation<TRequest, TResponse, TimedOutputControl>(
                inner, method, request, requestCodec, responseCodec,
                new TimedOutputControl(control), cancellationToken, metricIdentity)
            : new StaticServerStreamingInvocation<TRequest, TResponse, UntimedOutputControl>(
                inner, method, request, requestCodec, responseCodec,
                new UntimedOutputControl(control), cancellationToken, metricIdentity);
    }

    internal static IAsyncEnumerable<TResponse> InvokeDuplexStreamingDeferred<TRequest, TResponse, TStreams>(
        SharpLinkClient inner, SharpLinkDynamicModule? module, RpcMethodDescriptor method, in TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec, in TStreams streams,
        SharpLinkMetadata? metadata, CancellationToken cancellationToken, SharpLinkClient.PreparedBindingSite prepared, RpcMetricIdentity? metricIdentity = null,
        in SharpLinkParentDeadline parent = default, int localMethodSlot = 0)
        where TStreams : struct, IRpcClientStreamWriter
    {
        var control = inner.ResolveCallControlForInvocation(
            method, metadata, includeClientDefault: false, in parent, metricIdentity) with
        { PreparedSite = prepared, LocalMethodSlot = localMethodSlot };
        var invocation = new DuplexInvocation<TRequest, TResponse, TStreams>(inner, module,
            method, request, requestCodec, responseCodec, streams, control, cancellationToken, metricIdentity);
        return module is null ? invocation : new ModuleOutput<TResponse>(invocation.EnumerateAsync());
    }

    private static async ValueTask<T> AwaitAsync<T>(ValueTask<T> call, SharpLinkDynamicModuleLease lease,
        CombinedCancellation combined)
    {
        try { return await call.ConfigureAwait(false); }
        finally { lease.Dispose(); combined.Dispose(); }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<T> AwaitPooledUnaryAsync<T>(ValueTask<T> call, SharpLinkDynamicModuleLease lease,
        CombinedCancellation combined)
    {
        try { return await call.ConfigureAwait(false); }
        finally { lease.Dispose(); combined.Dispose(); }
    }

    private static async ValueTask<T> AwaitAsync<T>(
        ValueTask<T> call,
        SharpLinkDynamicModuleLease lease,
        CombinedCancellation combined,
        SharpLinkClientStreamModuleLeaseOwner producerLifetime)
    {
        try { return await call.ConfigureAwait(false); }
        finally { lease.Dispose(); producerLifetime.Dispose(); combined.Dispose(); }
    }

    private static async ValueTask AwaitAsync(ValueTask call, SharpLinkDynamicModuleLease lease,
        CombinedCancellation combined)
    {
        try { await call.ConfigureAwait(false); }
        finally { lease.Dispose(); combined.Dispose(); }
    }

    // A failed start or a detached enumerator must never make a static RPC startable again.
    private struct StaticOutputState<T>
    {
        private const int Claimed = 1, Entering = 2, Active = 3, Closed = 4;
        private int _state;
        private IAsyncEnumerator<T>? _enumerator;

        // Selecting a reader must exclude disposal until the inner call has actually
        // returned. Otherwise the dispatcher can already be on another lease by the
        // time MoveNextAsync samples its generation, or Current reads the next item.
        internal bool TryEnterRead() => Interlocked.CompareExchange(ref _state, Entering, Active) == Active;

        internal T Current
        {
            get
            {
                if (!TryEnterRead())
                    return default!;
                try { return _enumerator!.Current; }
                finally { Volatile.Write(ref _state, Active); }
            }
        }

        internal ValueTask<bool> MoveNextAsync()
        {
            // A suspended dispatcher move owns its own wait lease. Allow disposal to
            // wake that wait as soon as the synchronous call has returned its ValueTask.
            try { return _enumerator!.MoveNextAsync(); }
            finally { Volatile.Write(ref _state, Active); }
        }

        internal void Claim()
        {
            if (Interlocked.CompareExchange(ref _state, Claimed, 0) != 0)
                throw new InvalidOperationException("A logical RPC stream can only be enumerated once.");
        }

        internal bool TryStart() => Interlocked.CompareExchange(ref _state, Entering, Claimed) == Claimed;

        // Startup hands its exclusive access directly to the first move.
        internal void Attach(IAsyncEnumerator<T> enumerator) => _enumerator = enumerator;

        internal void FailStart() => Volatile.Write(ref _state, Closed);

        internal bool TryClose(out IAsyncEnumerator<T>? enumerator, out bool unstarted)
        {
            unstarted = false;
            enumerator = null;
            int state;
            do
            {
                state = Volatile.Read(ref _state);
                // An interceptor may already have started transport before returning its stream.
                // Disposing an unstarted iterator would skip its body and lose the pending result.
                if (state == Entering)
                    return false;
                if (state == Closed)
                    return true;
            } while (Interlocked.CompareExchange(ref _state, Closed, state) != state);

            unstarted = state is 0 or Claimed;
            enumerator = _enumerator;
            _enumerator = null;
            return true;
        }
    }

    private static ValueTask RejectReentrantClose() => ValueTask.FromException(
        new InvalidOperationException("Cannot dispose an RPC stream during startup or synchronous read entry. Retry after the call returns."));

#pragma warning disable CS1998 // Cold cancellation path preserves original OperationCanceledException instance and token.
    private static async ValueTask<bool> CanceledMoveNext(OperationCanceledException canceled)
    {
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(canceled).Throw();
        return false;
    }
#pragma warning restore CS1998

    private interface IOutputControl
    {
        SharpLinkClient.ResolvedCallControl Restore();
    }

    private readonly struct TimedOutputControl(SharpLinkClient.ResolvedCallControl control) : IOutputControl
    {
        public SharpLinkClient.ResolvedCallControl Restore() => control;
    }

    // An untimed static output has no deadline arbitration, retry or module owners.
    // Keep the call-time selections inline and never consult live policy on first move.
    private readonly struct UntimedOutputControl(SharpLinkClient.ResolvedCallControl control) : IOutputControl
    {
        private readonly SharpLinkMetadata? _metadata = control.Metadata;
        private readonly SharpLinkTelemetryDetailMode _detail = control.TelemetryDetailMode;
        private readonly int _localMethodSlot = control.LocalMethodSlot;
        private readonly TimeProvider? _clock = control.TimeProvider;
        private readonly SharpLinkClient.PreparedBindingSite? _site = control.PreparedSite;
        private readonly RpcGeneratedUnaryInterceptors? _typed = control.TypedInterceptors;

        public SharpLinkClient.ResolvedCallControl Restore()
            => new(default, _metadata, null, TelemetryDetailMode: _detail, TimeProvider: _clock, PreparedSite: _site)
            { TypedInterceptors = _typed, LocalMethodSlot = _localMethodSlot };
    }

    private sealed class StaticServerStreamingInvocation<TRequest, TResponse, TControl>(
        SharpLinkClient inner, RpcMethodDescriptor method, TRequest request,
        IRpcCodec<TRequest> requestCodec, IRpcCodec<TResponse> responseCodec,
        TControl captured,
        CancellationToken callCancellation, RpcMetricIdentity? metricIdentity)
        : IAsyncEnumerable<TResponse>, IAsyncEnumerator<TResponse>
        where TControl : struct, IOutputControl
    {
        private StaticOutputState<TResponse> _output;
        private CancellationToken _enumerationCancellation;

        public IAsyncEnumerator<TResponse> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _output.Claim();
            _enumerationCancellation = cancellationToken;
            return this;
        }

        public TResponse Current => _output.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            if (_output.TryEnterRead())
                return MoveNextWithReader();

            if (!_output.TryStart())
                return ValueTask.FromResult(false);

            // Always isolate initial stream start/enumeration in a copy-on-write ExecutionContext
            // (0 heap allocation when synchronous) so dynamic ActivityListener attachment between
            // progress checks and StartClientCall can never leak Activity.Current into the caller.
            return StartInitialMoveNextIsolated().Result;
        }

#pragma warning disable CS1998 // Deliberately synchronous async-method entry boundary for ExecutionContext isolation.
        private async ValueTask<ValueTask<bool>> StartInitialMoveNextIsolated()
            => StartInitialMoveNextCore();
#pragma warning restore CS1998

        private ValueTask<bool> StartInitialMoveNextCore()
        {
            try
            {
                var control = captured.Restore();
                SharpLinkClient.EnsureLogicalCallProgress(control);
                var stream = inner.InvokeServerStreamingResolved(method, request, requestCodec, responseCodec,
                    control, callCancellation, metricIdentity);
                _output.Attach(stream.GetAsyncEnumerator(_enumerationCancellation));
            }
            catch (OperationCanceledException canceled)
            {
                _output.FailStart();
                return CanceledMoveNext(canceled);
            }
            catch (Exception exception)
            {
                _output.FailStart();
                return ValueTask.FromException<bool>(exception);
            }
            return MoveNextWithReader();
        }

        private ValueTask<bool> MoveNextWithReader()
        {
            try { return _output.MoveNextAsync(); }
            catch (OperationCanceledException canceled) { return CanceledMoveNext(canceled); }
            catch (Exception exception) { return ValueTask.FromException<bool>(exception); }
        }

        public ValueTask DisposeAsync()
        {
            if (!_output.TryClose(out var enumerator, out _))
                return RejectReentrantClose();
            return enumerator is not null ? enumerator.DisposeAsync() : ValueTask.CompletedTask;
        }
    }

    // A compiler iterator can clone itself on every GetAsyncEnumerator, even when cast
    // back from its reader. Keep it private and transfer the only claim before any move.
    private sealed class ModuleOutput<T>(IAsyncEnumerable<T> source) : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        private IAsyncEnumerable<T>? _source = source;
        private IAsyncEnumerator<T>? _reader;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            var stream = Interlocked.Exchange(ref _source, null)
                ?? throw new InvalidOperationException("A logical RPC stream can only be enumerated once.");
            _reader = stream.GetAsyncEnumerator(cancellationToken);
            return this;
        }

        public T Current => _reader is { } reader ? reader.Current : default!;

        public ValueTask<bool> MoveNextAsync() => _reader is { } reader
            ? reader.MoveNextAsync()
            : ValueTask.FromResult(false);

        public ValueTask DisposeAsync()
        {
            // Detach even an unused iterator so the closed reader cannot root the duplex input.
            var reader = Interlocked.Exchange(ref _reader, null);
            if (reader is null)
                return ValueTask.CompletedTask;
            try { return reader.DisposeAsync(); }
            catch
            {
                // A compiler iterator rejects disposal during a pending move. Let the
                // consumer retry after joining that move, retaining the module owners.
                _reader = reader;
                throw;
            }
        }
    }

    private static async IAsyncEnumerable<TResponse> EnumerateModuleServerStream<TRequest, TResponse>(
        SharpLinkClient inner, SharpLinkDynamicModule module, RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        SharpLinkClient.ResolvedCallControl control,
        CancellationToken callCancellation,
        RpcMetricIdentity? metricIdentity,
        [EnumeratorCancellation] CancellationToken enumerationCancellation = default)
    {
        SharpLinkClient.EnsureLogicalCallProgress(control);
        callCancellation.ThrowIfCancellationRequested();
        enumerationCancellation.ThrowIfCancellationRequested();
        if (!module.TryAcquire(true, out var lease))
        {
            SharpLinkClient.EnsureLogicalCallProgress(control);
            throw Draining();
        }
        var combined = Combine(callCancellation, module.ForcedCancellation);
        var lifetime = new PreparedServerOutputLifetime(lease, combined.Source);
        try
        {
            SharpLinkClient.EnsureLogicalCallProgress(control);
            var stream = inner.InvokeServerStreamingResolved(
                method, request, requestCodec, responseCodec,
                control with { OutputLifetime = lifetime }, combined.Token, metricIdentity);
            await foreach (var item in stream.WithCancellation(enumerationCancellation).ConfigureAwait(false))
                yield return item;
        }
        finally { lifetime.CloseConsumer(); }
    }

    // Capture call-time arguments once instead of copying them into the
    // iterator's initial and per-enumeration fields.
    private sealed class DuplexInvocation<TRequest, TResponse, TStreams>(
        SharpLinkClient inner,
        SharpLinkDynamicModule? module,
        RpcMethodDescriptor method,
        TRequest request,
        IRpcCodec<TRequest> requestCodec,
        IRpcCodec<TResponse> responseCodec,
        TStreams streams,
        SharpLinkClient.ResolvedCallControl control,
        CancellationToken callCancellation, RpcMetricIdentity? metricIdentity)
        : IAsyncEnumerable<TResponse>, IAsyncEnumerator<TResponse>
        where TStreams : struct, IRpcClientStreamWriter
    {
        private StaticOutputState<TResponse> _output;
        private CancellationToken _enumerationCancellation;
        private SharpLinkClient? _logicalOwner;

        // A suspended move and disposal can both complete the same logical call.
        private void ReleaseLogicalCall()
            => Interlocked.Exchange(ref _logicalOwner, null)?.ReleaseDirectLogicalInvocation();

        public IAsyncEnumerator<TResponse> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _output.Claim();
            if (module is not null)
                return EnumerateAsync().GetAsyncEnumerator(cancellationToken);
            _enumerationCancellation = cancellationToken;
            return this;
        }

        public TResponse Current => _output.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            if (_output.TryEnterRead())
                return MoveNextWithReader();

            return _output.TryStart() ? StartInitialMoveNextIsolated().Result : ValueTask.FromResult(false);
        }

#pragma warning disable CS1998 // Deliberately synchronous async-method entry boundary for ExecutionContext isolation.
        private async ValueTask<ValueTask<bool>> StartInitialMoveNextIsolated()
            => StartInitialMoveNextCore();
#pragma warning restore CS1998

        private ValueTask<bool> StartInitialMoveNextCore()
        {
            try
            {
                SharpLinkClient.EnsureLogicalCallProgress(control);
                var stream = inner.BeginDuplexStreamingResolved(
                    method, request, requestCodec, responseCodec, streams,
                    control, callCancellation, metricIdentity);
                _logicalOwner = inner;
                _output.Attach(stream.GetAsyncEnumerator(_enumerationCancellation));
            }
            catch (OperationCanceledException canceled)
            {
                _output.FailStart();
                ReleaseLogicalCall();
                return CanceledMoveNext(canceled);
            }
            catch (Exception exception)
            {
                _output.FailStart();
                ReleaseLogicalCall();
                return ValueTask.FromException<bool>(exception);
            }
            finally { ReleaseStaticInputs(); }

            return MoveNextWithReader();
        }

        // A static reader cannot restart after Begin returns, fails, or is skipped by disposal.
        private void ReleaseStaticInputs()
        {
            streams = default;
            _enumerationCancellation = default;
        }

        private ValueTask<bool> MoveNextWithReader()
        {
            ValueTask<bool> move;
            try { move = _output.MoveNextAsync(); }
            catch (OperationCanceledException canceled)
            {
                ReleaseLogicalCall();
                return CanceledMoveNext(canceled);
            }
            catch (Exception exception)
            {
                ReleaseLogicalCall();
                return ValueTask.FromException<bool>(exception);
            }
            if (move.IsCompletedSuccessfully)
            {
                var hasNext = move.Result;
                if (!hasNext)
                    ReleaseLogicalCall();
                return ValueTask.FromResult(hasNext);
            }
            return typeof(TRequest).IsCollectible || typeof(TResponse).IsCollectible || typeof(TStreams).IsCollectible
                ? AwaitMoveNextAsync(move)
                : AwaitPooledMoveNextAsync(move);
        }

        public ValueTask DisposeAsync()
        {
            if (!_output.TryClose(out var enumerator, out var unstarted))
                return RejectReentrantClose();
            if (unstarted)
                ReleaseStaticInputs();
            if (enumerator is null)
                return ValueTask.CompletedTask;

            ValueTask disposal;
            try { disposal = enumerator.DisposeAsync(); }
            catch
            {
                ReleaseLogicalCall();
                throw;
            }
            if (disposal.IsCompletedSuccessfully)
            {
                ReleaseLogicalCall();
                return ValueTask.CompletedTask;
            }
            return AwaitDisposeAsync(disposal);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> AwaitPooledMoveNextAsync(ValueTask<bool> move)
        {
            bool hasNext;
            try { hasNext = await move.ConfigureAwait(false); }
            catch { ReleaseLogicalCall(); throw; }
            if (!hasNext)
                ReleaseLogicalCall();
            return hasNext;
        }

        private async ValueTask<bool> AwaitMoveNextAsync(ValueTask<bool> move)
        {
            bool hasNext;
            try { hasNext = await move.ConfigureAwait(false); }
            catch { ReleaseLogicalCall(); throw; }
            if (!hasNext)
                ReleaseLogicalCall();
            return hasNext;
        }

        private async ValueTask AwaitDisposeAsync(ValueTask disposal)
        {
            try { await disposal.ConfigureAwait(false); }
            finally { ReleaseLogicalCall(); }
        }

        internal async IAsyncEnumerable<TResponse> EnumerateAsync(
            [EnumeratorCancellation] CancellationToken enumerationCancellation = default)
        {
            SharpLinkClient.EnsureLogicalCallProgress(control);
            callCancellation.ThrowIfCancellationRequested();
            enumerationCancellation.ThrowIfCancellationRequested();
            SharpLinkDynamicModuleLease lease = default;
            if (module is not null && !module.TryAcquire(true, out lease))
            {
                SharpLinkClient.EnsureLogicalCallProgress(control);
                throw Draining();
            }

            SharpLinkDynamicModuleLease producerLease = default;
            if (module is not null)
            {
                try
                {
                    SharpLinkClient.EnsureLogicalCallProgress(control);
                    if (!module.TryAcquire(true, out producerLease))
                    {
                        SharpLinkClient.EnsureLogicalCallProgress(control);
                        throw Draining();
                    }
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }

            var producerLifetime = module is null ? null : new SharpLinkClientStreamModuleLeaseOwner(producerLease);
            var combined = module is null ? default : Combine(callCancellation, module.ForcedCancellation);
            var outputLifetime = module is not null
                ? new PreparedServerOutputLifetime(lease, combined.Source)
                : null;
            try
            {
                // Static calls have no module owner acquisition between the entry
                // check and BeginDuplexStreamingResolved's own progress check.
                if (module is not null)
                    SharpLinkClient.EnsureLogicalCallProgress(control);
                var stream = inner.BeginDuplexStreamingResolved(
                    method, request, requestCodec, responseCodec, streams,
                    module is null ? control : control with { InputLifetime = producerLifetime, OutputLifetime = outputLifetime },
                    module is null ? callCancellation : combined.Token, metricIdentity);
                var ownsLogicalCall = true;
                IAsyncEnumerator<TResponse>? enumerator = null;
                try
                {
                    enumerator = stream.GetAsyncEnumerator(enumerationCancellation);
                    while (true)
                    {
                        bool hasNext;
                        try { hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false); }
                        catch { ReleaseLogicalCall(ref ownsLogicalCall); throw; }
                        if (!hasNext)
                        {
                            // Logical completion precedes any physical wait in DisposeAsync.
                            ReleaseLogicalCall(ref ownsLogicalCall);
                            break;
                        }
                        yield return enumerator.Current;
                    }
                }
                finally
                {
                    try
                    {
                        if (enumerator is not null)
                            await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                    finally { ReleaseLogicalCall(ref ownsLogicalCall); }
                }
            }
            finally
            {
                if (outputLifetime is not null)
                {
                    try { outputLifetime.CloseConsumer(); }
                    finally { producerLifetime?.Dispose(); }
                }
            }
        }

        private void ReleaseLogicalCall(ref bool owned)
        {
            if (!owned)
                return;
            owned = false;
            inner.ReleaseDirectLogicalInvocation();
        }
    }

    private static SharpLinkException Draining() => new(SharpLinkErrorCode.Unavailable, "RPC module is draining");

    private static CombinedCancellation Combine(CancellationToken caller, CancellationToken moduleToken)
    {
        if (!caller.CanBeCanceled)
            return new CombinedCancellation(moduleToken, null);
        var source = CancellationTokenSource.CreateLinkedTokenSource(caller, moduleToken);
        return new CombinedCancellation(source.Token, source);
    }

    private readonly struct CombinedCancellation(CancellationToken token, CancellationTokenSource? source) : IDisposable
    {
        internal CancellationToken Token { get; } = token;
        internal CancellationTokenSource? Source => source;
        public void Dispose() => source?.Dispose();
    }
}

internal sealed class SharpLinkClientStreamModuleLeaseOwner(SharpLinkDynamicModuleLease lease,
    UnaryModuleLifetime? typedInvocation = null) : IDisposable
{
    private int _claimed;

    internal UnaryModuleLifetime? TypedInvocation { get; } = typedInvocation;

    internal SharpLinkDynamicModuleLease TakeLease()
    {
        if (Interlocked.CompareExchange(ref _claimed, 1, 0) != 0)
            throw new InvalidOperationException("The dynamic client-stream producer lease was already claimed.");
        return lease;
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _claimed, 2, 0) == 0)
            lease.Dispose();
    }
}
