namespace SharpLink.Server;

internal sealed partial class ServerCallCancellationState
{
    // The inner response remains the owner of terminal arbitration and physical
    // resources. The read loop's detached consumer owns only the result, original
    // binding borrow and request log scope. Either can exit first.
    private const int DetachedArmed = 1;
    private const int PhysicalCleanupFinished = 2;
    private const int DetachedConsumptionFinished = 4;
    private int _detachedResponseGate;
    private Action? _detachedResponseContinuation;
    private SharpLinkServer? _detachedServer;
    private ValueTask _detachedResponse;
    private ServerPreparedBindings.Use _detachedBinding;
    private IDisposable? _detachedRequestScope;

    internal void ArmDetachedResponse()
    {
        // Called by the sole dispatch owner before starting the inner response.
        System.Diagnostics.Debug.Assert(_detachedResponseGate == 0);
        Volatile.Write(ref _detachedResponseGate, DetachedArmed);
    }

    internal void ObserveDetachedResponse(
        SharpLinkServer server, ValueTask response,
        ref ServerPreparedBindings.Use binding, ref IDisposable? requestScope)
    {
        TransferDetachedOwnership(server, ref binding, ref requestScope);
        _detachedResponse = response;
        ObserveDetachedCompletion();
    }

    private void TransferDetachedOwnership(
        SharpLinkServer server, ref ServerPreparedBindings.Use binding, ref IDisposable? requestScope)
    {
        _detachedServer = server;
        _detachedBinding = binding;
        _detachedRequestScope = requestScope;
        binding = default;
        requestScope = null;
    }

    private void ObserveDetachedCompletion()
    {
        var response = _detachedResponse;
        if (response.IsCompleted)
        {
            ConsumeDetachedResponse();
            return;
        }

        // The inner response is a server-owned compiler-generated ValueTask.
        // Flow ExecutionContext exactly at the old outer await site (after the
        // call-context push has ended), not the transport scheduling context.
        // Registration can race completion; never touch this state after it.
        response.ConfigureAwait(false).GetAwaiter().OnCompleted(
            _detachedResponseContinuation ??= ConsumeDetachedResponse);
    }

    private void ConsumeDetachedResponse()
    {
        var server = _detachedServer!;
        var response = _detachedResponse;
        var binding = _detachedBinding;
        var scope = _detachedRequestScope;
        _detachedServer = null;
        _detachedResponse = default;
        _detachedBinding = default;
        _detachedRequestScope = null;
        try
        {
            server.CompleteDetachedResponse(response, binding, scope);
        }
        finally
        {
            // All fields have been cleared, and the original source consumed.
            // The other participant may now return the state; no field access
            // after publishing this bit, including after Retain.
            if ((Interlocked.Or(ref _detachedResponseGate, DetachedConsumptionFinished)
                 & PhysicalCleanupFinished) != 0)
                Retain(this);
        }
    }

    private void RetainAfterPhysicalCleanup()
    {
        if (Volatile.Read(ref _detachedResponseGate) == 0)
        {
            Retain(this);
            return;
        }

        // ClearOwnedResources and the execution lease have already completed.
        // If cleanup threw, ReturnCore does not reach here, so this state is
        // never reissued even if the observer later consumes its failure.
        if ((Interlocked.Or(ref _detachedResponseGate, PhysicalCleanupFinished)
             & DetachedConsumptionFinished) != 0)
            Retain(this);
    }
}

internal sealed partial class SharpLinkServer
{
    private struct DetachedResponseHandoff(bool enabled, bool hasRequestLogAmbient)
    {
        internal bool Enabled = enabled;
        internal bool MayDeferRuntimeScope;
        internal readonly bool HasRequestLogAmbient = hasRequestLogAmbient;
        internal ServerCallCancellationState? State;
        internal bool ReadyInvocation;
        internal bool QueuedAdmission;
    }

    internal void CompleteDetachedResponse(ValueTask response, ServerPreparedBindings.Use binding, IDisposable? requestScope)
    {
        try
        {
            try
            {
                try
                {
                    response.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                }
                catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.ConnectionClosed)
                {
                }
                catch (Exception exception)
                {
                    LogRpcDispatchUnhandledException(_logger, exception);
                }
                finally
                {
                    binding.Dispose();
                }
            }
            finally
            {
                requestScope?.Dispose();
            }
        }
        catch (Exception exception)
        {
            // Formerly an escaped cleanup/logging fault was stored in the
            // discarded outer Task. Never let it escape a detached callback.
            try { LogRpcDispatchUnhandledException(_logger, exception); }
            catch (Exception) { }
        }
    }
}
