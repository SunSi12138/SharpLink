namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    // The request loop deliberately does not wait for a dispatch. A pooled async
    // frame, however, has an explicit result-consumption obligation even on failure.
    // Keep the successful inline case free of observer rents and callbacks.
    internal void ObserveDetachedDispatch(ValueTask dispatch)
    {
        if (dispatch == ValueTask.CompletedTask)
            return;
        if (dispatch.IsCompleted)
        {
            ConsumeDetachedDispatch(dispatch);
            return;
        }

        DetachedDispatchObserver.Observe(this, dispatch);
    }

    private void ConsumeDetachedDispatch(ValueTask dispatch)
    {
        try
        {
            dispatch.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            // DispatchRequestAsync handles ordinary invocation exceptions under its
            // original Request scope. Only a fault escaping that boundary (e.g.
            // a throwing scope/lease cleanup) reaches this last-resort observer.
            // The old discarded Task did not propagate such a fault to the loop.
            try { LogRpcDispatchUnhandledException(_logger, exception); }
            catch (Exception) { }
        }
    }

    private sealed class DetachedDispatchObserver
    {
        // Bounded retention, not an in-flight limit. A miss falls back to a new
        // observer. Return to the renting stripe even when completion migrates.
        // A cache entry holds neither a server nor a dispatch after consumption.
        private const int StripeCount = 32;
        private const int StripeSize = 16;
        private static readonly DetachedDispatchObserver?[] SCache = new DetachedDispatchObserver?[StripeCount * StripeSize];

        private readonly Action _continuation;
        private SharpLinkServer? _server;
        private ValueTask _dispatch;
        private int _home;

        private DetachedDispatchObserver() => _continuation = Complete;

        internal static void Observe(SharpLinkServer server, ValueTask dispatch)
        {
            var home = (Thread.GetCurrentProcessorId() & (StripeCount - 1)) * StripeSize;
            DetachedDispatchObserver? observer = null;
            for (var i = home; i < home + StripeSize; i++)
            {
                if (Volatile.Read(ref SCache[i]) is not null &&
                    Interlocked.Exchange(ref SCache[i], null) is { } available)
                {
                    observer = available;
                    break;
                }
            }

            observer ??= new DetachedDispatchObserver();
            observer._home = home;
            observer._server = server;
            observer._dispatch = dispatch;

            // No context or scheduler is required to consume a completed result.
            // The actual async dispatch still owns its original ExecutionContext.
            // Registration may race completion: do not access the observer again
            // after handing its cached continuation to the source.
            dispatch.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(observer._continuation);
        }

        private void Complete()
        {
            var server = _server!;
            var dispatch = _dispatch;
            var home = _home;
            _server = null;
            _dispatch = default;
            try
            {
                server.ConsumeDetachedDispatch(dispatch);
            }
            finally
            {
                // GetResult (including a fault) is the pooling builder's release
                // boundary. Publish this observer only after that consumption.
                for (var i = home; i < home + StripeSize; i++)
                {
                    if (Volatile.Read(ref SCache[i]) is null &&
                        Interlocked.CompareExchange(ref SCache[i], this, null) is null)
                        break;
                }
                // Do not read or write any instance field after publication.
            }
        }
    }
}
