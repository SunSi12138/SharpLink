using System.Threading.Tasks.Sources;

namespace SharpLink.Abstractions;

internal sealed partial class UnaryStageLease<TRequest, TResponse, TTerminal>
{
    // An outward result can be discarded by user code. Only the private receipt observes the
    // original operation; consumer abandonment never delays or shortens its physical drain.
    private sealed class StageReceipt : IValueTaskSource<TResponse>
    {
        private const int ProducerExited = 1;
        private const int ConsumerExited = 2;
        private const int Ready = 4;
        private const int Retired = 8;
        private static readonly ContextCallback CompleteInContext = static state => ((StageReceipt)state!).Complete();

        private readonly Lock _gate = new();
        private readonly Action _resume;
        private ManualResetValueTaskSourceCore<TResponse> _result;
        private UnaryStageLease<TRequest, TResponse, TTerminal>? _owner;
        private ValueTask<TResponse> _invocation;
        private ExecutionContext? _context;
        private int _stage;
        private int _forwardingStage;
        private bool _canForward;
        private int _lifetime;
        private bool _registered;
        private bool _registering;
        private bool _claimed;
        private bool _detached;

        private static class DetachedReceipts
        {
            // Bound the idle receipts independently of the eight physical lease slots.
            internal static readonly StageReceipt?[] Slots = new StageReceipt?[RetainedLeases * 4];
        }

        internal StageReceipt() => _resume = Resume;

        internal static StageReceipt RentDetached()
        {
            if (CanPool)
            {
                var slots = DetachedReceipts.Slots;
                for (var i = 0; i < slots.Length; i++)
                    if (Volatile.Read(ref slots[i]) is not null &&
                        Interlocked.Exchange(ref slots[i], null) is { } receipt)
                        return receipt;
            }
            return new StageReceipt();
        }

        internal bool CanReuse => Volatile.Read(ref _lifetime) == Ready;
        internal bool ConsumerStillOutstanding
            => (Volatile.Read(ref _lifetime) & (ConsumerExited | Ready | Retired)) == 0;

        internal ValueTask<TResponse> Attach(UnaryStageLease<TRequest, TResponse, TTerminal> owner, int stage,
            ValueTask<TResponse> invocation, bool detached, bool forwardablePooledTerminal = false)
        {
            ValueTask<TResponse> result;
            lock (_gate)
            {
                _lifetime = 0;
                _registered = false;
                _claimed = false;
                _detached = detached;
                _owner = owner;
                _stage = stage;
                _invocation = invocation;
                _context = ExecutionContext.Capture();
                _forwardingStage = stage;
                // Only the framework pooled terminal can be merged. Its GetResult
                // has no user callback or result transform between context scopes.
                _canForward = forwardablePooledTerminal && _context is not null;
                result = new(this, _result.Version);
            }

            if (_canForward)
                Volatile.Write(ref owner._forwardingReceipt, this);
            invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_resume);
            return result;
        }

        internal bool TryForward(UnaryStageLease<TRequest, TResponse, TTerminal> owner, int parent,
            ValueTask<TResponse> result)
        {
            // ValueTask equality for a source includes both its identity and token.
            var context = ExecutionContext.Capture();
            lock (_gate)
            {
                if (!_canForward || !ReferenceEquals(_owner, owner) || _forwardingStage != parent + 1 ||
                    _registered || _claimed || !ReferenceEquals(_context, context) ||
                    !result.Equals(new ValueTask<TResponse>(this, _result.Version)))
                    return false;
                _forwardingStage = parent;
                return true;
            }
        }

        private void Resume()
        {
            if (_canForward)
            {
                lock (_gate)
                {
                    // Freeze the suffix and drop the borrow while the terminal
                    // still holds the lease active. Synchronous roots never
                    // publish or clear this pointer.
                    _canForward = false;
                    Volatile.Write(ref _owner!._forwardingReceipt, null);
                }
            }
            var context = _context;
            _context = null;
            if (context is null)
                Complete();
            else
                ExecutionContext.Run(context, CompleteInContext, this);
        }

        private void Complete()
        {
            var owner = _owner!;
            var stage = _stage;
            var firstStage = _forwardingStage;
            var invocation = _invocation;
            if (firstStage != 0)
                _owner = null;
            _invocation = default;

            TResponse result = default!;
            Exception? failure = null;
            try { result = owner.TransformResponse(stage, invocation.GetAwaiter().GetResult()); }
            catch (Exception exception) { failure = exception; }

            owner._observation?.Record(failure);
            if (firstStage == 0)
            {
                var drain = firstStage == stage
                    ? owner.CloseRootAndFindDrain(out var abandoned)
                    : owner.CloseForwardedStages(firstStage, stage, out abandoned);
                if (drain is not null)
                    _ = PublishAfterDrainAsync(drain, result, failure);
                else
                    PublishClearedRoot(owner, result, failure, abandoned);
                return;
            }

            if (firstStage == stage)
                owner.CloseStage(stage);
            else
                owner.CloseForwardedStages(firstStage, stage, out _);
            Publish(result, failure);
        }

        private async Task PublishAfterDrainAsync(Task drain, TResponse result, Exception? failure)
        {
            await drain.ConfigureAwait(false);
            var owner = _owner!;
            PublishClearedRoot(owner, result, failure, owner.ClearCall());
        }

        private void PublishClearedRoot(UnaryStageLease<TRequest, TResponse, TTerminal> owner,
            TResponse result, Exception? failure, bool abandoned)
        {
            if (abandoned && failure is null)
                failure = AbandonedNext();

            if (_detached)
            {
                // All stages have physically exited. The result receipt now owns only
                // its result, so an inline consumer can start another call using the lease.
                _owner = null;
                owner.ReturnSlot();
            }
            Publish(result, failure);
        }

        private void Publish(TResponse result, Exception? failure)
        {
            var token = _result.Version;
            try
            {
                if (failure is null) _result.SetResult(result);
                else _result.SetException(failure);
            }
            finally { Exit(ProducerExited, token); }
        }

        TResponse IValueTaskSource<TResponse>.GetResult(short token)
        {
            lock (_gate)
            {
                CheckToken(token);
                if (_claimed || _result.GetStatus(token) == ValueTaskSourceStatus.Pending)
                    throw new InvalidOperationException("The Unary result cannot be consumed.");
                _claimed = true;
            }
            try { return _result.GetResult(token); }
            finally { Exit(ConsumerExited, token); }
        }

        ValueTaskSourceStatus IValueTaskSource<TResponse>.GetStatus(short token)
        {
            lock (_gate)
            {
                CheckToken(token);
                return _result.GetStatus(token);
            }
        }

        void IValueTaskSource<TResponse>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            ArgumentNullException.ThrowIfNull(continuation);
            lock (_gate)
            {
                CheckToken(token);
                if (_registered || _claimed)
                    throw new InvalidOperationException("The Unary result already has an observer.");
                _registered = true;
                _registering = true;
            }
            try { _result.OnCompleted(continuation, state, token, flags); }
            finally
            {
                lock (_gate)
                {
                    _registering = false;
                    ResetIfQuiescent();
                }
            }
        }

        private void CheckToken(short token)
        {
            if (_lifetime >= Ready || token != _result.Version)
                throw new InvalidOperationException("This Unary result belongs to an expired observation.");
        }

        private void Exit(int reached, short token)
        {
            var previous = Interlocked.Or(ref _lifetime, reached);
            if ((previous | reached) != (ProducerExited | ConsumerExited))
                return;

            lock (_gate)
            {
                // Registration can finish and recycle this receipt between the OR and this lock.
                if (token == _result.Version)
                    ResetIfQuiescent();
            }
        }

        private void ResetIfQuiescent()
        {
            if (_registering || Volatile.Read(ref _lifetime) != (ProducerExited | ConsumerExited))
                return;
            // Never issue the same short token twice from the same public receipt.
            var retire = _result.Version == -1;
            _result.Reset();
            var root = _forwardingStage == 0 ? _owner : null;
            _owner = null;
            Volatile.Write(ref _lifetime, retire ? Retired : Ready);
            root?.ReturnSlot();
            if (_detached && !retire && CanPool)
                ReturnDetached();
        }

        private void ReturnDetached()
        {
            var slots = DetachedReceipts.Slots;
            for (var i = 0; i < slots.Length; i++)
                if (Volatile.Read(ref slots[i]) is null &&
                    Interlocked.CompareExchange(ref slots[i], this, null) is null)
                    return;
        }
    }
}
