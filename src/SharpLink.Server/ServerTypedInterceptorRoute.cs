using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal abstract class ServerTypedInterceptorRoute;

internal sealed partial class ServerTypedInterceptorRoute<TRequest, TResult>(
    SharpLinkTypedMethod<TRequest, TResult> method, ISharpLinkTypedInterceptor<TRequest, TResult>[] stages)
    : ServerTypedInterceptorRoute
{
    // The existing invocation keeps its own closed route after a configuration replacement.
    // An idle lease never keeps a service instance, generated terminal, or live request.
    private const int RetainedLeases = 8;
    private LeaseBase?[]? _slots;

    internal SharpLinkTypedMethod<TRequest, TResult> Method { get; } = method;

    internal ValueTask<TResult> RunAsync<TTerminal>(ServerGeneratedBridge bridge, long requestId,
        object service, TRequest request, in SharpLinkTypedCallFacts facts, SharpLinkCallContextSnapshot? ambient,
        TTerminal terminal)
        where TTerminal : struct, IRpcGeneratedTypedTerminal<TRequest, TResult>
    {
        var lease = Rent<TTerminal>();
        lease.Begin(this, bridge, requestId, service, request, in facts, ambient, terminal);
        return lease.RunAsync();
    }

    private Lease<TTerminal> Rent<TTerminal>()
        where TTerminal : struct, IRpcGeneratedTypedTerminal<TRequest, TResult>
    {
        if (!Lease<TTerminal>.CanPool)
            return new Lease<TTerminal>(stages.Length + 1);

        var slots = Volatile.Read(ref _slots);
        if (slots is null)
        {
            var fresh = new LeaseBase?[RetainedLeases];
            slots = Interlocked.CompareExchange(ref _slots, fresh, null) ?? fresh;
        }

        for (int i = 0; i < slots.Length; i++)
        {
            var slot = Volatile.Read(ref slots[i]);
            if (slot is null)
            {
                var fresh = new Lease<TTerminal>(stages.Length + 1);
                slot = Interlocked.CompareExchange(ref slots[i], fresh, null);
                if (slot is null)
                    return fresh;
            }

            if (slot is Lease<TTerminal> lease && lease.TryRent())
                return lease;
        }

        return new Lease<TTerminal>(stages.Length + 1);
    }

    private abstract class LeaseBase : SharpLinkTypedInterceptorLease<TRequest, TResult>
    {
        internal abstract void CloseStage(int stage);
        internal abstract Task? FindPhysicalDrain();
        internal abstract bool ClearCall();
        internal abstract void ReturnSlot();
    }

    private sealed class Lease<TTerminal>(int count) : LeaseBase
        where TTerminal : struct, IRpcGeneratedTypedTerminal<TRequest, TResult>
    {
        private enum StageState : byte { Closed, Ready, NextTaken }

        internal static readonly bool CanPool = !typeof(Lease<TTerminal>).IsCollectible;
        private readonly Lock _gate = new();
        private readonly StageState[] _states = new StageState[count];
        private readonly TRequest[] _requests = new TRequest[count];
        private StageReceipt?[]? _receipts;
        private int _rented = 1;
        private long _version;
        private int _active;
        private bool _abandoned;
        private TaskCompletionSource? _drained;

        private ServerTypedInterceptorRoute<TRequest, TResult>? _route;
        private ServerGeneratedBridge? _bridge;
        private object? _service;
        private long _requestId;
        private SharpLinkTypedCallFacts _facts;
        private SharpLinkCallContextSnapshot? _ambient;
        private TTerminal _terminal;

        internal bool TryRent() => Interlocked.CompareExchange(ref _rented, 1, 0) == 0;

        internal void Begin(ServerTypedInterceptorRoute<TRequest, TResult> route, ServerGeneratedBridge bridge,
            long requestId, object service, TRequest request, in SharpLinkTypedCallFacts facts,
            SharpLinkCallContextSnapshot? ambient, TTerminal terminal)
        {
            lock (_gate)
            {
                _version++;
                _active = 1;
                _route = route;
                _bridge = bridge;
                _service = service;
                _requestId = requestId;
                _facts = facts;
                _ambient = ambient;
                _terminal = terminal;
                _states[0] = StageState.Ready;
                _requests[0] = request;
            }
        }

        internal override SharpLinkTypedCallFacts ReadFacts(long generation, int stage)
        {
            lock (_gate)
            {
                EnsureLive(generation, stage);
                return _facts;
            }
        }

        internal override TRequest ReadRequest(long generation, int stage)
        {
            lock (_gate)
            {
                EnsureLive(generation, stage);
                return _requests[stage];
            }
        }

        internal override ValueTask<TResult> InvokeNext(long generation, int stage, bool replace, TRequest request)
        {
            lock (_gate)
            {
                EnsureLive(generation, stage);
                if (_states[stage] != StageState.Ready)
                    throw new InvalidOperationException("Invoke typed next at most once per stage.");
                _states[stage] = StageState.NextTaken;
                _states[stage + 1] = StageState.Ready;
                _requests[stage + 1] = replace ? request : _requests[stage];
                _active++;
            }

            return LaunchStage(generation, stage + 1);
        }

        internal ValueTask<TResult> RunAsync() => LaunchStage(_version, 0);

        private void EnsureLive(long generation, int stage)
        {
            if (generation != _version || _states[stage] == StageState.Closed)
                throw new InvalidOperationException("This typed interceptor stage has completed.");
        }

        private ValueTask<TResult> LaunchStage(long generation, int stage)
        {
            // Use the normal async entry boundary even on synchronous success so application
            // AsyncLocal writes don't escape into the caller that invoked next.
            var launch = new StageLaunch(this, generation, stage);
            AsyncValueTaskMethodBuilder<TResult>.Create().Start(ref launch);
            return launch.Result;
        }

        private struct StageLaunch(Lease<TTerminal> lease, long generation, int stage) : IAsyncStateMachine
        {
            internal ValueTask<TResult> Result;
            public void MoveNext() => Result = lease.ObserveStage(generation, stage);
            public void SetStateMachine(IAsyncStateMachine stateMachine)
                => throw new InvalidOperationException("The typed launcher never suspends.");
        }

        private ValueTask<TResult> ObserveStage(long generation, int stage)
        {
            if (ReferenceEquals(SharpLinkCallContext.Current, _ambient))
                return ObserveStageInContext(generation, stage);

            using var context = SharpLinkCallContext.Push(_ambient);
            return ObserveStageInContext(generation, stage);
        }

        private ValueTask<TResult> ObserveStageInContext(long generation, int stage)
        {
            ValueTask<TResult> pending;
            TResult result = default!;
            bool completed;
            try
            {
                pending = InvokeStage(generation, stage);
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

            StageReceipt receipt;
            lock (_gate)
            {
                var receipts = _receipts ??= new StageReceipt?[_states.Length];
                receipt = receipts[stage] is { CanReuse: true } ready
                    ? ready : (receipts[stage] = new StageReceipt());
            }

            return receipt.Attach(this, stage, pending);
        }

        private ValueTask<TResult> CompleteInline(int stage, TResult result, Exception? failure)
        {
            CloseStage(stage);
            if (stage != 0)
                return failure is null ? ValueTask.FromResult(result) : ValueTask.FromException<TResult>(failure);

            return FindPhysicalDrain() is { } drain
                ? FinishInlineAfterDrainAsync(drain, result, failure)
                : FinishInlineRoot(result, failure);
        }

        [AsyncMethodBuilder(typeof(CollectibleAwarePoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<TResult> FinishInlineAfterDrainAsync(Task drain, TResult result, Exception? failure)
        {
            await drain.ConfigureAwait(false);
            return await FinishInlineRoot(result, failure).ConfigureAwait(false);
        }

        private ValueTask<TResult> FinishInlineRoot(TResult result, Exception? failure)
        {
            if (ClearCall() && failure is null)
                failure = AbandonedNext();
            ReturnSlot();
            return failure is null ? ValueTask.FromResult(result) : ValueTask.FromException<TResult>(failure);
        }

        private ValueTask<TResult> InvokeStage(long generation, int stage)
        {
            _bridge!.EnsureUserCodeEntry(_requestId);
            if (_facts.Context.Clock is { } clock && _facts.Context.Deadline.IsExpired(clock))
                throw new SharpLinkException(SharpLinkErrorCode.DeadlineExceeded, "Request deadline exceeded.");
            if (_facts.Context.Authentication?.IsExpired() == true)
                throw new SharpLinkException(SharpLinkErrorCode.AuthenticationExpired, "Authentication token has expired.");

            var interceptors = _route!.Stages;
            return stage == interceptors.Length
                ? _terminal.Invoke(_service!, _requests[stage], _facts.Context, _facts.CancellationToken)
                : interceptors[stage].InvokeAsync(new(this, generation, stage), new(this, generation, stage));
        }

        internal override void CloseStage(int stage)
        {
            TaskCompletionSource? drained = null;
            lock (_gate)
            {
                if (_states[stage] == StageState.NextTaken && _states[stage + 1] != StageState.Closed)
                    _abandoned = true;
                _states[stage] = StageState.Closed;
                _requests[stage] = default!;
                if (--_active == 0)
                    drained = _drained;
            }

            drained?.SetResult();
        }

        internal override Task? FindPhysicalDrain()
        {
            lock (_gate)
                return _active == 0 ? null :
                    (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        internal override bool ClearCall()
        {
            lock (_gate)
            {
                var abandoned = _abandoned;
                _abandoned = false;
                _bridge = null;
                _route = null;
                _service = null;
                _ambient = null;
                _facts = default;
                _terminal = default;
                _requestId = 0;
                _drained = null;
                if (_receipts is { } receipts)
                {
                    // Only the generated stub consumes the root. It holds the slot until
                    // both that consumption and the receipt's publication have exited.
                    for (int i = 1; i < receipts.Length; i++)
                        if (receipts[i] is { ConsumerStillOutstanding: true })
                            receipts[i] = null;
                }
                return abandoned;
            }
        }

        internal override void ReturnSlot()
        {
            if (_version != long.MaxValue)
                Volatile.Write(ref _rented, 0);
        }
    }

    private static InvalidOperationException AbandonedNext()
        => new("An interceptor returned before its typed next completed.");

    private ISharpLinkTypedInterceptor<TRequest, TResult>[] Stages => stages;
}
