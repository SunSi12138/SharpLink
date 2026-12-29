using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

// Share one compiler bridge per response type rather than closing its
// state machine over each projected request and terminal type.
internal static class UnaryTerminalObservation
{
    // The transport still dispatches asynchronously. Register the compiler's work item
    // instead of an Action that the transport must wrap on every completion. Only this
    // chain consumes the bridge result, including when the caller discards its result.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<TResponse> AwaitPooledTerminalAsync<TResponse>(ValueTask<TResponse> pending)
        => await pending.ConfigureAwait(false);
}

// Generated projections pass the stage context by value. Share only the outbound
// state needed after the opening chain returns, without making every call context
// larger or changing the immutable metadata visible to an earlier Around stage.
internal sealed class OutputInterceptorState(IDeadlineClaimSink? deadline, SharpLinkMetadata? metadata) : IDeadlineClaimSink
{
    // Null is a valid replacement. The state itself marks a closed opening and
    // cannot be confused with a metadata snapshot or reused by a later call.
    private object? _metadata = metadata;
    internal SharpLinkMetadata? Metadata => Volatile.Read(ref _metadata) as SharpLinkMetadata;

    internal void Replace(SharpLinkMetadata? value)
    {
        // InvokeNext serializes writers under the lease gate. Only Close can
        // race this write when the caller stops waiting for an async stage.
        var current = Volatile.Read(ref _metadata);
        if (!ReferenceEquals(current, this))
            Interlocked.CompareExchange(ref _metadata, value, current);
    }

    internal void Close() => Interlocked.Exchange(ref _metadata, this);
    void IDeadlineClaimSink.TryClaimDeadline() => deadline?.TryClaimDeadline();
}

internal abstract class UnaryStageOwner<TRequest, TResponse>
{
    internal abstract bool CanPoolLogicalObservations { get; }

    internal abstract SharpLinkInvocationObservation Observe(long version, int stage);
    internal abstract ValueTask<TResponse> InvokeNext(long version, int stage, TRequest request,
        bool replaceMetadata = false, SharpLinkMetadata? metadata = null);
}

internal sealed partial class UnaryStageLease<TRequest, TResponse, TTerminal>(int count)
    : UnaryStageOwner<TRequest, TResponse>
    where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
{
    private const int RetainedLeases = 8;
    private static readonly bool CanPool = !typeof(UnaryStageLease<TRequest, TResponse, TTerminal>).IsCollectible;
    private static UnaryStageLease<TRequest, TResponse, TTerminal>?[]? _slots;
    internal override bool CanPoolLogicalObservations => CanPool;
    private readonly Lock _gate = new();
    private bool[] _liveStages = new bool[count];
    private StageReceipt?[]? _receipts;
    private StageReceipt? _forwardingReceipt;
    private int _rented = 1;
    private int _active;
    private long _version;
    private bool _abandoned;
    private bool _detachedResults;
    private bool _observesTransportResponses;
    private bool _needsProgressCheck;
    private TaskCompletionSource? _drained;
    private UnaryInterceptorStage[]? _stages;
    private SharpLinkUnaryCallContext _context;
    private TTerminal _terminal;
    private int _nextStage;
    private SharpLinkInvocationObservation? _observation;

    internal static ValueTask<TResponse> Run(UnaryInterceptorStage[] stages,
        TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal, bool detachedResults,
        bool observesTransportResponses = false)
    {
        var lease = Rent(stages.Length + 1);
        lock (lease._gate)
        {
            lease._version++;
            lease._active = 1;
            lease._nextStage = 0;
            lease._detachedResults = detachedResults;
            lease._observesTransportResponses = observesTransportResponses;
            lease._stages = stages;
            lease._context = context;
            // Only skip checks whose constraints are absent from the immutable call snapshot.
            lease._needsProgressCheck = context.CancellationToken.CanBeCanceled ||
                (context.Call.Clock is not null && context.Call.Deadline.HasValue) ||
                context.Call.Authentication?.ExpiresAt.HasValue == true;
            lease._terminal = terminal;
            lease._liveStages[0] = true;
        }
        return lease.LaunchStage(lease._version, 0, request);
    }

    private static UnaryStageLease<TRequest, TResponse, TTerminal> Rent(int count)
    {
        if (!CanPool)
            return new(count);
        var slots = Volatile.Read(ref _slots);
        if (slots is null)
        {
            var fresh = new UnaryStageLease<TRequest, TResponse, TTerminal>?[RetainedLeases];
            slots = Interlocked.CompareExchange(ref _slots, fresh, null) ?? fresh;
        }

        for (var i = 0; i < slots.Length; i++)
        {
            var slot = Volatile.Read(ref slots[i]);
            if (slot is null)
            {
                var fresh = new UnaryStageLease<TRequest, TResponse, TTerminal>(count);
                slot = Interlocked.CompareExchange(ref slots[i], fresh, null);
                if (slot is null)
                    return fresh;
            }
            if (Interlocked.CompareExchange(ref slot._rented, 1, 0) == 0)
            {
                if (slot._liveStages.Length < count)
                {
                    Array.Resize(ref slot._liveStages, count);
                    if (slot._receipts is not null)
                        Array.Resize(ref slot._receipts, count);
                }
                return slot;
            }
        }

        return new(count);
    }

    internal override SharpLinkInvocationObservation Observe(long version, int stage)
    {
        lock (_gate)
        {
            if (version != _version || !_liveStages[stage] || _nextStage != stage)
                throw new InvalidOperationException("Request the observation before invoking next.");
            return _observation ??= new();
        }
    }

    internal override ValueTask<TResponse> InvokeNext(long version, int stage, TRequest request,
        bool replaceMetadata, SharpLinkMetadata? metadata)
    {
        lock (_gate)
        {
            // A continuation may not attach a child to a closed or recycled invocation.
            if (version != _version || !_liveStages[stage] || _nextStage != stage)
                throw new InvalidOperationException("This Unary continuation is no longer active.");
            if (replaceMetadata)
            {
                if (!_detachedResults || _context.Call.SessionId is not null)
                    throw new InvalidOperationException("Only an outbound interceptor can replace metadata.");
                _context = _context.WithMetadata(metadata);
                if (_context.DeadlineSink is OutputInterceptorState output)
                    output.Replace(_context.Call.Metadata);
            }
            _nextStage++;
            _liveStages[stage + 1] = true;
            _active++;
        }

        return LaunchStage(version, stage + 1, request);
    }

    private ValueTask<TResponse> LaunchStage(long version, int stage, TRequest request)
    {
        // Isolate synchronous AsyncLocal writes just as an async method entry would.
        var launch = new StageLaunch(this, version, stage, request);
        AsyncValueTaskMethodBuilder<TResponse>.Create().Start(ref launch);
        return launch.Result;
    }

    private struct StageLaunch(UnaryStageLease<TRequest, TResponse, TTerminal> lease,
        long version, int stage, TRequest request) : IAsyncStateMachine
    {
        internal ValueTask<TResponse> Result;
        public void MoveNext() => Result = lease.ObserveStage(version, stage, request);
        public void SetStateMachine(IAsyncStateMachine stateMachine) => throw new InvalidOperationException();
    }

    private ValueTask<TResponse> ObserveStage(long version, int stage, TRequest request)
    {
        ValueTask<TResponse> pending;
        TResponse result = default!;
        bool completed;
        try
        {
            if (_needsProgressCheck)
                _context.EnsureProgress();
            var stages = _stages!;
            pending = stage == stages.Length
                ? _terminal.InvokeAsync(request,
                    _observesTransportResponses && _observation is { } observed && _context.Method.Kind != RpcMethodKind.OneWay
                        ? new SharpLinkMetadata(_context.Call.Metadata, observed)
                        : _context.Call.Metadata)
                : stages[stage].InvokeAsync<TRequest, TResponse>(request, in _context, new(this, version, stage));
            completed = pending.IsCompleted;
            if (completed)
                result = TransformResponse(stage, pending.GetAwaiter().GetResult());
        }
        catch (Exception failure)
        {
            _observation?.Record(failure);
            if (stage > 0)
            {
                if (_stages![stage - 1].IsResponseOnly)
                {
                    CloseStage(stage);
                    throw;
                }
                CloseStage(stage);
                return ValueTask.FromException<TResponse>(failure);
            }

            if (CloseRootAndFindDrain(out _) is { } drain)
                return FinishAfterDrainAsync(drain, default!, failure);
            var detached = _detachedResults;
            ReturnSlot();
            if (!detached)
                throw;
            return ValueTask.FromException<TResponse>(failure);
        }

        if (completed)
            return CompleteInline(stage, result, null);

        if (_detachedResults)
            return ObserveDetachedStage(stage, pending);

        StageReceipt receipt;
        lock (_gate)
        {
            var receipts = _receipts ??= new StageReceipt?[_liveStages.Length];
            receipt = receipts[stage] is { CanReuse: true } ready
                ? ready : (receipts[stage] = new StageReceipt());
        }
        return receipt.Attach(this, stage, pending, detached: false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<TResponse> ObserveDetachedStage(int stage, ValueTask<TResponse> pending)
    {
        var stages = _stages!;
        if (stage == stages.Length)
        {
            if (CanPool && !_context.Call.Deadline.HasValue && !_context.CancellationToken.CanBeCanceled)
                return ObservePooledTerminal(stage, pending);
        }
        else if (Volatile.Read(ref _forwardingReceipt) is { } receiptToForward &&
            stages[stage].IsGlobalAround &&
            receiptToForward.TryForward(this, stage, pending))
        {
            return pending;
        }

        return StageReceipt.RentDetached().Attach(this, stage, pending, detached: true);
    }

    private ValueTask<TResponse> ObservePooledTerminal(int stage, ValueTask<TResponse> pending)
    {
        bool completed;
        TResponse result = default!;
        try
        {
            // Forwarding provenance comes only from wrapping the actual terminal,
            // never from inference about call constraints or an arbitrary source.
            pending = UnaryTerminalObservation.AwaitPooledTerminalAsync(pending);
            completed = pending.IsCompleted;
            if (completed)
                result = pending.GetAwaiter().GetResult();
        }
        catch (Exception failure)
        {
            return CompleteInline(stage, default!, failure);
        }

        if (completed)
            return CompleteInline(stage, result, null);

        return StageReceipt.RentDetached().Attach(this, stage, pending, detached: true,
            forwardablePooledTerminal: !_needsProgressCheck && _context.Method.Kind == RpcMethodKind.Unary);
    }

    private TResponse TransformResponse(int stage, TResponse result)
    {
        result = ApplyResponse(stage, result);
        if (stage == 0 && default(TResponse) is null && result is null && _context.Method.HasResponsePayload &&
            (!_context.Method.ResponseNullable || _context.Method.Kind is RpcMethodKind.ServerStreaming or RpcMethodKind.DuplexStreaming))
            throw new SharpLinkException(SharpLinkErrorCode.Internal, "A non-nullable intercepted RPC response was null.");
        return result;
    }

    private TResponse ApplyResponse(int stage, TResponse result)
    {
        var stages = _stages!;
        if (stage == stages.Length || !stages[stage].IsResponseOnly)
            return result;

        var context = _context;
        // A late physical success still drains, but must not call a success hook after the call stopped waiting.
        if (context.CancellationToken.IsCancellationRequested ||
            (context.Call.Deadline.HasValue && context.Call.Clock is { } clock && context.Call.Deadline.IsExpired(clock)))
            return result;
        return stages[stage].Transform(result, context);
    }

    private ValueTask<TResponse> CompleteInline(int stage, TResponse result, Exception? failure)
    {
        _observation?.Record(failure);
        if (stage != 0)
        {
            CloseStage(stage);
            return Finish(result, failure);
        }

        return CloseRootAndFindDrain(out var abandoned) is { } drain
            ? FinishAfterDrainAsync(drain, result, failure)
            : FinishClearedRoot(result, failure, abandoned);
    }

    private async ValueTask<TResponse> FinishAfterDrainAsync(Task drain, TResponse result, Exception? failure)
    {
        await drain.ConfigureAwait(false);
        return await FinishClearedRoot(result, failure, ClearCall()).ConfigureAwait(false);
    }

    private ValueTask<TResponse> FinishClearedRoot(TResponse result, Exception? failure, bool abandoned)
    {
        if (abandoned && failure is null)
            failure = AbandonedNext();
        ReturnSlot();
        return Finish(result, failure);
    }

    private static ValueTask<TResponse> Finish(TResponse result, Exception? failure)
        => failure is null ? ValueTask.FromResult(result) : ValueTask.FromException<TResponse>(failure);

    private static InvalidOperationException AbandonedNext()
        => new("A Unary interceptor completed without waiting for its continuation.");

    private void CloseStage(int stage)
    {
        TaskCompletionSource? drained = null;
        lock (_gate)
        {
            var child = stage + 1;
            if (child < _liveStages.Length && _liveStages[child])
                _abandoned = true;
            _liveStages[stage] = false;
            if (--_active == 0)
                drained = _drained;
        }
        drained?.SetResult();
    }

    private Task? CloseRootAndFindDrain(out bool abandoned)
    {
        lock (_gate)
        {
            if (_liveStages.Length > 1 && _liveStages[1])
                _abandoned = true;
            _liveStages[0] = false;
            if (--_active == 0)
            {
                abandoned = ClearCallLocked();
                return null;
            }

            abandoned = false;
            return (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private Task? CloseForwardedStages(int firstStage, int lastStage, out bool abandoned)
    {
        TaskCompletionSource? drained = null;
        lock (_gate)
        {
            // A merged suffix ends at the terminal. Only the outermost stage
            // selects a public result; close all absorbed descendants first.
            for (var i = lastStage; i >= firstStage; i--)
                _liveStages[i] = false;
            _active -= lastStage - firstStage + 1;
            if (firstStage == 0)
            {
                if (_active == 0)
                {
                    abandoned = ClearCallLocked();
                    return null;
                }

                abandoned = false;
                return (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            abandoned = false;
            if (_active == 0)
                drained = _drained;
        }

        drained?.SetResult();
        return null;
    }

    private bool ClearCall()
    {
        lock (_gate)
            return ClearCallLocked();
    }

    private bool ClearCallLocked()
    {
        var abandoned = _abandoned;
        _abandoned = false;
        _stages = null;
        _context = default;
        _terminal = default;
        _observation = null;
        _drained = null;
        if (_receipts is { } receipts)
        {
            // A late reader owns its own receipt, not the next call's lease.
            for (var i = 1; i < receipts.Length; i++)
                if (receipts[i] is { ConsumerStillOutstanding: true })
                    receipts[i] = null;
        }
        return abandoned;
    }

    private void ReturnSlot()
    {
        if (_version != long.MaxValue)
            Volatile.Write(ref _rented, 0);
    }
}
