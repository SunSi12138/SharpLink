using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    internal enum ServiceScopePhase : byte { Handler, OwnedDisposal, ProviderDisposal }

    internal readonly record struct PendingServiceScope(
        ServiceLease Lease, ExecutionContext? Context, ServiceScopePhase Phase = ServiceScopePhase.Handler);

    internal readonly record struct ServiceScopeStep(ValueTask Invocation, PendingServiceScope Scope = default);

    // Keep the existing async entry's ExecutionContext boundary, but do not
    // store the dispatch arguments, writer or context in the pending state.
#pragma warning disable CS1998 // The launcher always returns the observable tail synchronously.
    private async ValueTask<ValueTask> StartRuntimeCallWithLeaseAsync(
        RpcGeneratedMethodExecutor execute,
        ServiceLease lease,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot context,
        InvocationMethod method,
        ServerCallCancellationState callState)
    {
        ValueTask invocation = default;
        Exception? failure = null;
        var invocationCompleted = false;
        try
        {
            invocation = InvokeServiceTrackedAsync(execute, lease.Service, session, generatedBridge,
                requestId, arguments, output, cancellationToken, context, method, out _);
            if (invocation.IsCompleted)
            {
                invocation.GetAwaiter().GetResult();
                invocationCompleted = true;
            }
            else if (ExecutionContext.Capture() is { } scopeContext)
            {
                callState.DeferServiceScope(new PendingServiceScope(lease, scopeContext));
                return invocation;
            }
        }
        catch (Exception exception)
        {
            invocation = default;
            failure = exception;
        }

        if (!invocationCompleted)
            return FinishCallWithLeaseAsync(invocation, lease, failure);

        var cleanup = StartReadyServiceDisposal(lease);
        if (cleanup.Scope.Context is not null)
            callState.DeferServiceScope(cleanup.Scope);
        return cleanup.Invocation;
    }

    // Static calls have no execution lease and may not yet have a physical call
    // state. Leave tracker creation to the response owner after a real suspension.
    private async ValueTask<ServiceScopeStep> StartStaticCallWithLeaseAsync(
        RpcGeneratedMethodExecutor execute,
        ServiceLease lease,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter? output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot context,
        InvocationMethod method)
    {
        ValueTask invocation = default;
        Exception? failure = null;
        var invocationCompleted = false;
        try
        {
            invocation = InvokeServiceTrackedAsync(execute, lease.Service, session, generatedBridge,
                requestId, arguments, output, cancellationToken, context, method, out _);
            if (invocation.IsCompleted)
            {
                invocation.GetAwaiter().GetResult();
                invocationCompleted = true;
            }
            else if (ExecutionContext.Capture() is { } scopeContext)
                return new(invocation, new(lease, scopeContext));
        }
        catch (Exception exception)
        {
            invocation = default;
            failure = exception;
        }

        return invocationCompleted
            ? StartReadyServiceDisposal(lease)
            : new(FinishCallWithLeaseAsync(invocation, lease, failure));
    }
#pragma warning restore CS1998

    private static ServiceScopeStep StartReadyServiceDisposal(ServiceLease lease)
    {
        if (lease.ReadyProviderScope is not { } provider)
            return new(lease.DisposeAsync());

        try
        {
            var disposal = lease.BeginOwnedDisposal();
            if (!disposal.IsCompleted)
                return ExecutionContext.Capture() is { } context
                    ? new(disposal, new(lease, context, ServiceScopePhase.OwnedDisposal))
                    : new(FinishCallWithLeaseAsync(disposal, lease.AfterOwnedDisposal(), null));
            disposal.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            // The provider still has to be disposed, including after owned disposal fails.
            return new(FinishCallWithLeaseAsync(default, lease.AfterOwnedDisposal(), exception));
        }

        return StartReadyProviderDisposal(lease, provider);
    }

    private static ServiceScopeStep StartReadyProviderDisposal(ServiceLease lease, IServiceScope provider)
    {
        try
        {
            var disposal = ServiceLease.DisposeScopeAsync(provider);
            if (disposal == ValueTask.CompletedTask)
                return default;
            return !disposal.IsCompleted && ExecutionContext.Capture() is { } context
                ? new(disposal, new(lease, context, ServiceScopePhase.ProviderDisposal))
                : new(ObserveProviderDisposalAsync(disposal, provider));
        }
        catch (Exception exception)
        {
            return new(ValueTask.FromException(exception));
        }
    }

    internal static ServiceScopeStep ConsumeDeferredServiceScope(ValueTask invocation, PendingServiceScope scope)
    {
        if (scope.Phase == ServiceScopePhase.ProviderDisposal)
            return new(ObserveProviderDisposalAsync(invocation, scope.Lease.ReadyProviderScope!));

        try { invocation.GetAwaiter().GetResult(); }
        catch (Exception exception)
        {
            var lease = scope.Phase == ServiceScopePhase.OwnedDisposal ? scope.Lease.AfterOwnedDisposal() : scope.Lease;
            return new(FinishCallWithLeaseAsync(default, lease, exception));
        }

        return scope.Phase == ServiceScopePhase.OwnedDisposal
            ? StartReadyProviderDisposal(scope.Lease, scope.Lease.ReadyProviderScope!)
            : StartReadyServiceDisposal(scope.Lease);
    }

    // Take the same already-started awaitable if the ready owner is unavailable.
    internal static ValueTask RestoreDeferredServiceScope(ValueTask invocation, PendingServiceScope scope)
    {
        var startup = new ServiceScopeTailStartup(invocation, scope);
        ExecutionContext.Run(scope.Context!, static state => ((ServiceScopeTailStartup)state!).Start(), startup);
        return startup.Tail;
    }

    private sealed class ServiceScopeTailStartup(ValueTask invocation, PendingServiceScope scope)
    {
        internal ValueTask Tail = invocation;
        internal void Start()
        {
            Tail = scope.Phase switch
            {
                ServiceScopePhase.OwnedDisposal => FinishCallWithLeaseAsync(Tail, scope.Lease.AfterOwnedDisposal(), null),
                ServiceScopePhase.ProviderDisposal => ObserveProviderDisposalAsync(Tail, scope.Lease.ReadyProviderScope!),
                _ => FinishCallWithLeaseAsync(Tail, scope.Lease, null),
            };
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask ObserveProviderDisposalAsync(ValueTask disposal, IServiceScope provider)
    {
        try { await disposal.ConfigureAwait(false); }
        finally { GC.KeepAlive(provider); }
    }

    // This lane already has a physical owner. Either it observes the result
    // inline or the response helper consumes the tail once, including on drain.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask FinishCallWithLeaseAsync(
        ValueTask invocation, ServiceLease lease, Exception? failure)
    {
        try { await invocation.ConfigureAwait(false); }
        catch (Exception exception) { failure = exception; }
        finally
        {
            // The consumed handler or owned-disposal receipt is not part of the provider's remaining cleanup.
            invocation = default;
        }

        try { await lease.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async ValueTask InvokeServiceWithLeaseAsync(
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
        InvocationMethod method)
    {
        Exception? terminalException = null;
        try
        {
            await InvokeServiceTrackedAsync(
                execute,
                lease.Service,
                session,
                generatedBridge,
                requestId,
                arguments,
                output,
                cancellationToken,
                context,
                method, out _).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = exception;
        }

        try
        {
            await CompleteDynamicRequestStreamsAsync(session, requestId, hasRequestStreams)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = CombineTerminalExceptions(terminalException, exception);
        }

        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            terminalException = CombineTerminalExceptions(terminalException, exception);
        }

        if (terminalException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(terminalException).Throw();
    }
}
