using System.Threading.Tasks.Sources;

namespace SharpLink.Server;

internal sealed partial class ServerTypedInterceptorRoute<TRequest, TResult>
{
    // An outward result can be discarded by user code. Only the private receipt observes the
    // original operation; consumer abandonment never delays or shortens its physical drain.
    private sealed class StageReceipt : IValueTaskSource<TResult>
    {
        private const int ProducerExited = 1;
        private const int ConsumerExited = 2;
        private const int Ready = 4;
        private const int Retired = 8;
        private static readonly ContextCallback CompleteInContext = static state => ((StageReceipt)state!).Complete();

        private readonly Lock _gate = new();
        private readonly Action _resume;
        private ManualResetValueTaskSourceCore<TResult> _result;
        private LeaseBase? _owner;
        private ValueTask<TResult> _invocation;
        private ExecutionContext? _context;
        private int _stage;
        private int _lifetime;
        private bool _registered;
        private bool _registering;
        private bool _claimed;

        internal StageReceipt() => _resume = Resume;

        internal bool CanReuse => Volatile.Read(ref _lifetime) == Ready;
        internal bool ConsumerStillOutstanding
            => (Volatile.Read(ref _lifetime) & (ConsumerExited | Ready | Retired)) == 0;

        internal ValueTask<TResult> Attach(LeaseBase owner, int stage, ValueTask<TResult> invocation)
        {
            ValueTask<TResult> result;
            lock (_gate)
            {
                _lifetime = 0;
                _registered = false;
                _claimed = false;
                _owner = owner;
                _stage = stage;
                _invocation = invocation;
                _context = ExecutionContext.Capture();
                result = new(this, _result.Version);
            }

            invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_resume);
            return result;
        }

        private void Resume()
        {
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
            var invocation = _invocation;
            if (stage != 0)
                _owner = null;
            _invocation = default;

            TResult result = default!;
            Exception? failure = null;
            try { result = invocation.GetAwaiter().GetResult(); }
            catch (Exception exception) { failure = exception; }

            owner.CloseStage(stage);
            if (stage == 0)
            {
                if (owner.FindPhysicalDrain() is { } drain)
                    _ = PublishAfterDrainAsync(drain, result, failure);
                else
                    PublishRoot(result, failure);
                return;
            }

            Publish(result, failure);
        }

        private async Task PublishAfterDrainAsync(Task drain, TResult result, Exception? failure)
        {
            await drain.ConfigureAwait(false);
            PublishRoot(result, failure);
        }

        private void PublishRoot(TResult result, Exception? failure)
        {
            if (_owner!.ClearCall() && failure is null)
                failure = AbandonedNext();
            Publish(result, failure);
        }

        private void Publish(TResult result, Exception? failure)
        {
            try
            {
                if (failure is null) _result.SetResult(result);
                else _result.SetException(failure);
            }
            finally { Exit(ProducerExited); }
        }

        TResult IValueTaskSource<TResult>.GetResult(short token)
        {
            lock (_gate)
            {
                CheckToken(token);
                if (_claimed || _result.GetStatus(token) == ValueTaskSourceStatus.Pending)
                    throw new InvalidOperationException("The typed result cannot be consumed.");
                _claimed = true;
            }
            try { return _result.GetResult(token); }
            finally { Exit(ConsumerExited); }
        }

        ValueTaskSourceStatus IValueTaskSource<TResult>.GetStatus(short token)
        {
            lock (_gate)
            {
                CheckToken(token);
                return _result.GetStatus(token);
            }
        }

        void IValueTaskSource<TResult>.OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            ArgumentNullException.ThrowIfNull(continuation);
            lock (_gate)
            {
                CheckToken(token);
                if (_registered || _claimed)
                    throw new InvalidOperationException("The typed result already has an observer.");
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
                throw new InvalidOperationException("This typed result belongs to an expired observation.");
        }

        private void Exit(int reached)
        {
            lock (_gate)
            {
                Volatile.Write(ref _lifetime, _lifetime | reached);
                ResetIfQuiescent();
            }
        }

        private void ResetIfQuiescent()
        {
            if (_registering || _lifetime != (ProducerExited | ConsumerExited))
                return;
            // Never issue the same short token twice from the same public receipt.
            var retire = _result.Version == -1;
            _result.Reset();
            var root = _stage == 0 ? _owner : null;
            _owner = null;
            Volatile.Write(ref _lifetime, retire ? Retired : Ready);
            root?.ReturnSlot();
        }
    }
}
