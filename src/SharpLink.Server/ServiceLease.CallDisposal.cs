using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace SharpLink.Server;

internal readonly partial struct ServiceLease
{
    // An inline handler can start cleanup before a physical response owner exists.
    // Preserve consumes the private source once and keeps a Task-backed receipt for
    // pending dispatch, including tracking failure and ready/fallback races.
    internal ValueTask DisposeForDispatchAsync() => DisposeForAwaitingCallAsync().Preserve();

    // This private fallback receipt is always consumed exactly once. With a
    // separate module lease or suppressed flow, keep the general disposal.
    internal ValueTask DisposeForAwaitingCallAsync()
    {
        var scope = _scope;
        return scope is not IAsyncDisposable || _moduleLease.IsAcquired || ExecutionContext.IsFlowSuppressed()
            ? DisposeAsync()
            : DisposeCallScopePooledAsync(scope, Service, _disposeService);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask DisposeCallScopePooledAsync(IServiceScope scope, object service, bool disposeService)
    {
        Exception? serviceFailure = null;
        try
        {
            if (disposeService)
                await DisposeServiceAsync(service).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            serviceFailure = exception;
        }

        Exception? scopeFailure = null;
        try
        {
            await DisposeScopeAsync(scope).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            scopeFailure = exception;
        }
        finally
        {
            GC.KeepAlive(service);
            GC.KeepAlive(scope);
        }

        if (serviceFailure is not null && scopeFailure is not null)
            throw new AggregateException(serviceFailure, scopeFailure);
        if (serviceFailure is not null)
            ExceptionDispatchInfo.Capture(serviceFailure).Throw();
        if (scopeFailure is not null)
            ExceptionDispatchInfo.Capture(scopeFailure).Throw();
    }
}
