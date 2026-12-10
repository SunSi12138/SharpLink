using System.Runtime.CompilerServices;

namespace SharpLink.Abstractions;

internal abstract class UnaryStageOwner<TRequest, TResponse>
{
    internal abstract ValueTask<TResponse> InvokeNext(long version, int stage, TRequest request);
}

internal sealed partial class UnaryStageLease<TRequest, TResponse, TTerminal>(int count)
    : UnaryStageOwner<TRequest, TResponse>
    where TTerminal : struct, IRpcGeneratedUnaryTerminal<TRequest, TResponse>
{
    private enum StageState : byte { Closed, Ready, NextTaken }

    private const int RetainedLeases = 8;
    private static readonly bool CanPool = !typeof(UnaryStageLease<TRequest, TResponse, TTerminal>).IsCollectible;
    private static UnaryStageLease<TRequest, TResponse, TTerminal>?[]? _slots;
    private readonly Lock _gate = new();
    private StageState[] _states = new StageState[count];
    private StageReceipt?[]? _receipts;
    private int _rented = 1;
    private int _active;
    private long _version;
    private bool _abandoned;
    private bool _detachedResults;
    private TaskCompletionSource? _drained;
    private ISharpLinkUnaryInterceptor[]? _stages;
    private SharpLinkUnaryCallContext _context;
    private TTerminal _terminal;

    internal static ValueTask<TResponse> Run(ISharpLinkUnaryInterceptor[] stages,
        TRequest request, SharpLinkUnaryCallContext context, TTerminal terminal, bool detachedResults)
    {
        var lease = Rent(stages.Length + 1);
        lock (lease._gate)
        {
            lease._version++;
            lease._active = 1;
            lease._detachedResults = detachedResults;
            lease._stages = stages;
            lease._context = context;
            lease._terminal = terminal;
            lease._states[0] = StageState.Ready;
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
                if (slot._states.Length < count)
                {
                    Array.Resize(ref slot._states, count);
                    if (slot._receipts is not null)
                        Array.Resize(ref slot._receipts, count);
                }
                return slot;
            }
        }

        return new(count);
    }

    internal override ValueTask<TResponse> InvokeNext(long version, int stage, TRequest request)
    {
        lock (_gate)
        {
            if (version != _version || _states[stage] != StageState.Ready)
                throw new InvalidOperationException("A Unary stage can continue once, while it is active.");
            _states[stage] = StageState.NextTaken;
            _states[stage + 1] = StageState.Ready;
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
            _context.EnsureProgress();
            var stages = _stages!;
            pending = stage == stages.Length
                ? _terminal.InvokeAsync(request)
                : stages[stage].InvokeAsync<TRequest, TResponse>(request, _context, new(this, version, stage));
            completed = pending.IsCompleted;
            if (!completed && stage == stages.Length && _detachedResults && CanPool &&
                !_context.Call.Deadline.HasValue && !_context.CancellationToken.CanBeCanceled)
            {
                pending = AwaitPooledTerminalAsync(pending);
                completed = pending.IsCompleted;
            }
            if (completed)
                result = pending.GetAwaiter().GetResult();
        }
        catch (Exception failure)
        {
            return CompleteInline(stage, default!, failure);
        }

        if (completed)
            return CompleteInline(stage, result, null);

        if (_detachedResults)
            return StageReceipt.RentDetached().Attach(this, stage, pending, detached: true);

        StageReceipt receipt;
        lock (_gate)
        {
            var receipts = _receipts ??= new StageReceipt?[_states.Length];
            receipt = receipts[stage] is { CanReuse: true } ready
                ? ready : (receipts[stage] = new StageReceipt());
        }
        return receipt.Attach(this, stage, pending, detached: false);
    }

    // The transport still dispatches asynchronously. Register the compiler's work item
    // instead of an Action that the transport must wrap on every completion. Only this
    // chain consumes the bridge result, including when the caller discards its result.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<TResponse> AwaitPooledTerminalAsync(ValueTask<TResponse> pending)
        => await pending.ConfigureAwait(false);

    private ValueTask<TResponse> CompleteInline(int stage, TResponse result, Exception? failure)
    {
        CloseStage(stage);
        if (stage != 0)
            return Finish(result, failure);
        return FindPhysicalDrain() is { } drain
            ? FinishAfterDrainAsync(drain, result, failure)
            : FinishRoot(result, failure);
    }

    private async ValueTask<TResponse> FinishAfterDrainAsync(Task drain, TResponse result, Exception? failure)
    {
        await drain.ConfigureAwait(false);
        return await FinishRoot(result, failure).ConfigureAwait(false);
    }

    private ValueTask<TResponse> FinishRoot(TResponse result, Exception? failure)
    {
        if (ClearCall() && failure is null)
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
            if (_states[stage] == StageState.NextTaken && _states[stage + 1] != StageState.Closed)
                _abandoned = true;
            _states[stage] = StageState.Closed;
            if (--_active == 0)
                drained = _drained;
        }
        drained?.SetResult();
    }

    private Task? FindPhysicalDrain()
    {
        lock (_gate)
            return _active == 0 ? null :
                (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    private bool ClearCall()
    {
        lock (_gate)
        {
            var abandoned = _abandoned;
            _abandoned = false;
            _stages = null;
            _context = default;
            _terminal = default;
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
    }

    private void ReturnSlot()
    {
        if (_version != long.MaxValue)
            Volatile.Write(ref _rented, 0);
    }
}
