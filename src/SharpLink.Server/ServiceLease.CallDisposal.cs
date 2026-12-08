using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace SharpLink.Server;

internal readonly partial struct ServiceLease
{
    // InvokeServiceWithLeaseAsync always consumes this receipt once. Retain the
    // existing general disposal when there is a separate module lease to return.
    internal ValueTask DisposeForAwaitingCallAsync()
        => _scope is not IAsyncDisposable || _moduleLease.IsAcquired || ExecutionContext.IsFlowSuppressed()
            ? DisposeAsync()
            : StartCallScopeDisposal().GetAwaiter().GetResult();

#pragma warning disable CS1998 // Preserve the original asynchronous ExecutionContext boundary for startup.
    private async ValueTask<ValueTask> StartCallScopeDisposal()
    {
        var scope = _scope!;
        Exception? serviceFailure = null;
        try
        {
            if (_disposeService)
            {
                var pendingService = DisposeServiceAsync(Service);
                if (!pendingService.IsCompleted)
                    return FinishServiceThenScopeAsync(pendingService, scope, Service);
                pendingService.GetAwaiter().GetResult();
            }
        }
        catch (Exception exception)
        {
            serviceFailure = exception;
        }

        ValueTask pendingScope;
        try { pendingScope = DisposeScopeAsync(scope); }
        catch (Exception exception)
        {
            if (serviceFailure is not null)
                throw new AggregateException(serviceFailure, exception);
            throw;
        }
        return serviceFailure is null
            ? AwaitLastScopeAsync(pendingScope, scope, Service)
            : CompleteScopeAfterFailureAsync(pendingScope, scope, Service, serviceFailure);
    }
#pragma warning restore CS1998

    // A successful service leaves only the provider's receipt and its physical owners.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask AwaitLastScopeAsync(ValueTask pending, IServiceScope scope, object service)
    {
        try { await pending.ConfigureAwait(false); }
        finally
        {
            GC.KeepAlive(service);
            GC.KeepAlive(scope);
        }
    }

    private static async ValueTask FinishServiceThenScopeAsync(ValueTask pending, IServiceScope scope, object service)
    {
        Exception? serviceFailure = null;
        try { await pending.ConfigureAwait(false); }
        catch (Exception exception) { serviceFailure = exception; }
        try { await DisposeScopeAsync(scope).ConfigureAwait(false); }
        catch (Exception exception)
        {
            if (serviceFailure is not null)
                throw new AggregateException(serviceFailure, exception);
            throw;
        }
        finally { GC.KeepAlive(service); }
        if (serviceFailure is not null)
            ExceptionDispatchInfo.Capture(serviceFailure).Throw();
    }

    private static async ValueTask CompleteScopeAfterFailureAsync(
        ValueTask pending, IServiceScope scope, object service, Exception serviceFailure)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception exception) { throw new AggregateException(serviceFailure, exception); }
        finally
        {
            GC.KeepAlive(service);
            GC.KeepAlive(scope);
        }
        ExceptionDispatchInfo.Capture(serviceFailure).Throw();
    }
}
