using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;

namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    // The shared deadline lease sees only neutral readiness. It consumes the
    // physical typed source once; a late result still belongs to its old owner.
    internal sealed class TimedTypedClientInvocation<TRequest, TResponse, TTerminal>(
        ClientTypedRoute<TRequest, TResponse> route)
        : TypedClientInvocation<TRequest, TResponse, TTerminal>(route), IValueTaskSource<SharpLinkClientInvocationResult>
        where TTerminal : struct, IClientTypedTerminal<TRequest, TResponse>
    {
        private const int ResultOpen = 0;
        private const int ResultPublished = 1;
        private const int ResultClosed = 2;
        private ValueTask<TResponse> _physical;
        private Action<object?>? _notify;
        private object? _notifyState;
        private Action? _sourceCallback;
        private TResponse _typedResult = default!;
        private int _resultState;
        private ClientLogicalCallState? _ownedLogicalCall;

        internal void InitializeTimed(SharpLinkClient client, TRequest request,
            TTerminal terminal, ResolvedCallControl control,
            CancellationToken cancellationToken, bool poolFrames)
        {
            if (poolFrames)
            {
                // The pending table and transport only own the frozen deadline;
                // the retry loop consumes its attempts before closing the terminal stage.
                // Finish returns this owner only after that stage and the original
                // source have drained. A timed-out or orphaned lease cannot be reset.
                var logicalCall = _ownedLogicalCall ??= new ClientLogicalCallState();
                logicalCall.ResetAfterPhysicalConsumption();
                control = control with { LogicalCall = logicalCall };
            }
            Initialize(client, request, terminal, control, cancellationToken, poolFrames);
        }

        internal async ValueTask<TResponse> RunWithDeadlineAsync()
        {
            var succeeded = false;
            BeginDeadline();
            try
            {
                var invocation = InvokeTimedEntry();
                TResponse result;
                if (invocation.IsCompletedSuccessfully)
                {
                    result = ClaimSynchronousResult(invocation);
                }
                else if (MethodKind == RpcMethodKind.Unary && ReferenceEquals(Clock, TimeProvider.System))
                {
                    using var race = AttachSystemRace(invocation);
                    await race.WaitForReadyAsync().ConfigureAwait(false);
                    result = ClaimTypedResult(race);
                }
                else
                {
                    // Leave streaming/OneWay on their existing timer policy. For those shapes
                    // and custom Unary clocks, the Task is the sole physical receipt.
                    var receipt = invocation.AsTask();
                    try
                    {
                        var wait = MethodKind == RpcMethodKind.Unary
                            ? SharpLinkTimer.WaitForUnaryInterceptorDeadlineAsync(receipt, Deadline, Clock)
                            : SharpLinkTimer.WaitAsync(receipt, Deadline, Clock, CancellationToken.None);
                        if (!await wait.ConfigureAwait(false))
                            throw ClaimDeadline();
                        result = await receipt.ConfigureAwait(false);
                    }
                    finally
                    {
                        if (receipt.IsCompletedSuccessfully)
                            CloseRoot();
                        else
                            _ = ObserveLateReceiptAsync(receipt);
                    }
                }

                result = RecordResult(result);
                succeeded = true;
                return result;
            }
            finally { CloseResult(succeeded); }
        }

        // Only the launch observer consumes this inner frame. The invocation
        // can be retained on success, never while a deadline loser is pending.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<TResponse> RunPooledSystemAsync()
        {
            var succeeded = false;
            BeginDeadline();
            try
            {
                var invocation = InvokeTimedEntry();
                TResponse result;
                if (invocation.IsCompletedSuccessfully)
                {
                    result = ClaimSynchronousResult(invocation);
                }
                else
                {
                    using var race = AttachSystemRace(invocation);
                    await race.WaitForReadyAsync().ConfigureAwait(false);
                    result = ClaimTypedResult(race);
                }
                result = RecordResult(result);
                succeeded = true;
                return result;
            }
            finally { CloseResult(succeeded); }
        }

        private void BeginDeadline()
        {
            _resultState = ResultOpen;
        }

        private ValueTask<TResponse> InvokeTimedEntry()
        {
            try { return InvokeEntry(); }
            catch { CloseRoot(); throw; }
        }

        private UnaryInterceptorDeadlineRace AttachSystemRace(ValueTask<TResponse> invocation)
        {
            _physical = invocation;
            return UnaryInterceptorDeadlineRace.Rent(new(this, 0), Deadline);
        }

        private TResponse ClaimTypedResult(UnaryInterceptorDeadlineRace race)
        {
            if (!race.TryClaim(out _))
                throw ClaimDeadline();
            return _typedResult;
        }

        private void CloseResult(bool succeeded)
        {
            if (Interlocked.Exchange(ref _resultState, ResultClosed) == ResultPublished)
                _typedResult = default!;
            Finish(succeeded, timed: true);
        }

        private TResponse ClaimSynchronousResult(ValueTask<TResponse> invocation)
        {
            TResponse result;
            try { result = invocation.Result; }
            finally { CloseRoot(); }
            if (LogicalCall is { } logicalCall)
            {
                if (!logicalCall.TryEnterProgress(Deadline, Clock))
                    throw CreateDeadlineExceededException();
            }
            else if (Deadline.IsExpired(Clock))
            {
                throw CreateDeadlineExceededException();
            }
            return result;
        }

        private SharpLinkException ClaimDeadline()
        {
            LogicalCall?.TryClaimDeadline();
            return CreateDeadlineExceededException();
        }

        private async Task ObserveLateReceiptAsync(Task<TResponse> receipt)
        {
            try { _ = await receipt.ConfigureAwait(false); }
            catch { }
            finally { CloseRoot(); }
        }

        ValueTaskSourceStatus IValueTaskSource<SharpLinkClientInvocationResult>.GetStatus(short token)
        {
            var physical = _physical;
            if (physical.IsCompletedSuccessfully)
                return ValueTaskSourceStatus.Succeeded;
            if (physical.IsCanceled)
                return ValueTaskSourceStatus.Canceled;
            return physical.IsFaulted ? ValueTaskSourceStatus.Faulted : ValueTaskSourceStatus.Pending;
        }

        SharpLinkClientInvocationResult IValueTaskSource<SharpLinkClientInvocationResult>.GetResult(short token)
        {
            var physical = _physical;
            _physical = default;
            try
            {
                _typedResult = physical.GetAwaiter().GetResult();
                // A late completion does not store a payload into a closed
                // result. A successful claimant reads through the race's gate.
                if (Interlocked.CompareExchange(ref _resultState, ResultPublished, ResultOpen) == ResultClosed)
                    _typedResult = default!;
                return default;
            }
            finally { CloseRoot(); }
        }

        void IValueTaskSource<SharpLinkClientInvocationResult>.OnCompleted(Action<object?> continuation,
            object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Debug.Assert(token == 0 && flags == ValueTaskSourceOnCompletedFlags.None);
            _notify = continuation;
            _notifyState = state;
            _physical.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(_sourceCallback ??= BroadcastReadiness);
        }

        private void BroadcastReadiness()
        {
            var continuation = _notify!;
            var state = _notifyState;
            _notify = null;
            _notifyState = null;
            continuation(state);
            // Claim may return this invocation immediately; do not touch it again.
        }
    }
}
