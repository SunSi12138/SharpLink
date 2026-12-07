using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal readonly record struct DeferredCallServiceScope(
    ServiceLease.InvocationScopeCleanup Cleanup, ExecutionContext? Context);

internal sealed partial class SharpLinkServer
{
    internal readonly record struct LeasedInvocationStart(
        ValueTask Invocation, DeferredCallServiceScope DeferredScope = default);

    // Keep the async entry's ExecutionContext isolation, but leave the launch inputs
    // (arguments, executor, bridge, writer and context) out of the pending cleanup frame.
#pragma warning disable CS1998 // Launch always returns synchronously with the observable tail.
    private async ValueTask<LeasedInvocationStart> StartServiceWithLease(
        RpcGeneratedMethodExecutor execute,
        ServiceLease lease,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot context,
        bool hasRequestStreams,
        InvocationMethod method,
        bool deferScope = false)
    {
        ValueTask invocation = default;
        Exception? failure = null;
        var disposeDirectly = false;
        try
        {
            invocation = InvokeServiceTrackedAsync(
                execute,
                lease.Service,
                session,
                generatedBridge,
                requestId,
                arguments,
                output,
                cancellationToken,
                context,
                method, out _);
            if (!hasRequestStreams && invocation.IsCompletedSuccessfully)
            {
                invocation.GetAwaiter().GetResult();
                disposeDirectly = true;
            }
            else if (deferScope && !invocation.IsCompleted && ExecutionContext.Capture() is { } scopeContext)
                return new(invocation, new(lease.GetInvocationScopeCleanup(), scopeContext));
        }
        catch (Exception exception)
        {
            invocation = default;
            failure = exception;
        }

        // Cleanup is the only remaining operation. Its failure must not enter
        // the invocation catch or start a second disposal.
        if (disposeDirectly)
            return deferScope ? StartReadyServiceDisposal(lease.GetInvocationScopeCleanup()) : new(lease.DisposeAsync());

        var scope = lease.GetInvocationScopeCleanup();
        return new(hasRequestStreams
            ? FinishServiceLeaseAsync(invocation, new ServiceScopeWithInputDrain(scope, session, requestId), failure)
            : FinishServiceLeaseAsync(invocation, new ServiceScopeOnly(scope), failure));
    }
#pragma warning restore CS1998

    internal static LeasedInvocationStart StartReadyServiceDisposal(ServiceLease.InvocationScopeCleanup scope)
    {
        if (scope.ProviderScope is not { } providerScope)
            return default;

        if (scope.OwnedService is not { } service)
            return StartReadyProviderDisposal(scope);

        ValueTask disposal = default;
        Exception? failure = null;
        ExecutionContext? continuationContext = null;
        var pending = false;
        try
        {
            disposal = ServiceLease.DisposeServiceAsync(service);
            pending = !disposal.IsCompleted;
            if (pending)
                continuationContext = ExecutionContext.Capture();
            else
                disposal.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            pending = false;
            failure = exception;
        }

        if (continuationContext is not null)
            return new(disposal, new(scope.WithStartedOwnedDisposal(), continuationContext));

        return pending || failure is not null
            ? new(ServiceLease.FinishStartedCallDisposalAsync(providerScope, pending ? disposal : default, failure))
            : StartReadyProviderDisposal(scope);
    }

    internal static LeasedInvocationStart StartReadyProviderDisposal(ServiceLease.InvocationScopeCleanup scope)
    {
        var provider = scope.ProviderScope!;
        ValueTask disposal;
        ExecutionContext? context;
        try
        {
            disposal = ServiceLease.DisposeScopeAsync(provider);
            if (disposal.IsCompleted)
            {
                disposal.GetAwaiter().GetResult();
                return default;
            }
            context = ExecutionContext.Capture();
        }
        catch (Exception exception)
        {
            return new(ServiceLease.ObserveStartedProviderDisposalAsync(provider, default, exception));
        }

        return context is not null
            ? new(disposal, new(scope.WithStartedProviderDisposal(), context))
            : new(ServiceLease.ObserveStartedProviderDisposalAsync(provider, disposal));
    }

    internal static ValueTask FinishFailedReadyCallServiceScope(
        ServiceLease.InvocationScopeCleanup scope, Exception failure)
        => FinishServiceLeaseAsync(default, new ServiceScopeOnly(scope), failure);

    // If response ownership cannot be established, the scope still retires
    // independently under the original context, just as with the older tail.
    internal static ValueTask RestoreDeferredCallServiceTail(ValueTask invocation, in DeferredCallServiceScope deferred)
    {
        var startup = new ServiceScopeTailStartup(invocation, deferred.Cleanup);
        ExecutionContext.Run(deferred.Context!, static state => ((ServiceScopeTailStartup)state!).Start(), startup);
        return startup.Tail;
    }

    private sealed class ServiceScopeTailStartup(ValueTask invocation, ServiceLease.InvocationScopeCleanup cleanup)
    {
        internal ValueTask Tail = invocation;
        internal void Start()
        {
            if (cleanup.IsProviderDisposalStarted)
                Tail = ServiceLease.ObserveStartedProviderDisposalAsync(cleanup.ProviderScope!, Tail);
            else if (cleanup.IsOwnedDisposalStarted)
                Tail = ServiceLease.FinishStartedCallDisposalAsync(cleanup.ProviderScope!, Tail, null);
            else
                Tail = FinishServiceLeaseAsync(Tail, new ServiceScopeOnly(cleanup), null);
        }
    }

    // Only the dynamic input-drain tail needs a session and request id. The two
    // server-owned shapes keep those fields out of an ordinary Call DI frame.
    private interface IServiceInvocationCleanup
    {
        ValueTask CompleteRequestStreamsAsync();
        ValueTask DisposeScopeAsync();
    }

    private readonly struct ServiceScopeOnly(ServiceLease.InvocationScopeCleanup scope) : IServiceInvocationCleanup
    {
        public ValueTask CompleteRequestStreamsAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeScopeAsync() => scope.DisposeAsync();
    }

    private readonly struct ServiceScopeWithInputDrain(
        ServiceLease.InvocationScopeCleanup scope, RpcSession session, long requestId) : IServiceInvocationCleanup
    {
        public ValueTask CompleteRequestStreamsAsync()
            => CompleteDynamicRequestStreamsAsync(session, requestId, hasRequestStreams: true);

        public ValueTask DisposeScopeAsync() => scope.DisposeAsync();
    }

    // The caller's existing invocation owner consumes this result. TCleanup
    // is closed only over the server's two private cleanup carriers.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask FinishServiceLeaseAsync<TCleanup>(
        ValueTask invocation,
        TCleanup cleanup,
        Exception? terminalException)
        where TCleanup : struct, IServiceInvocationCleanup
    {
        try
        {
            await invocation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = exception;
        }

        try
        {
            await cleanup.CompleteRequestStreamsAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = CombineTerminalExceptions(terminalException, exception);
        }

        try
        {
            await cleanup.DisposeScopeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = CombineTerminalExceptions(terminalException, exception);
        }

        if (terminalException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(terminalException).Throw();
    }
}
