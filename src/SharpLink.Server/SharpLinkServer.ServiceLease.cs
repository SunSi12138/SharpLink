using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private struct ServiceInvocationHandoff
    {
        internal SharpLinkTelemetry.CallScope DeferredMetrics;
        internal PendingServiceScope DeferredServiceScope;
        internal bool HasStaticCallScope;
        internal bool HasRuntimeCallScope;
    }

    private static async ValueTask DisposeUnusedAcquisitionAsync(
        ValueTask<ServiceLease> acquisition, Exception failure)
    {
        try
        {
            var lease = await acquisition.ConfigureAwait(false);
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw new AggregateException(failure, exception);
        }
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private readonly record struct PendingServiceScope(ServiceLease Lease, ExecutionContext? Context);
    private readonly record struct ScopedLeaseLaunch(ValueTask Invocation, PendingServiceScope Scope = default);

    // Keep the existing async entry's ExecutionContext boundary, but do not
    // store the dispatch arguments, writer or context in the pending state.
#pragma warning disable CS1998 // The launcher always returns the observable tail synchronously.
    // Return the handler result and captured scope together. The dispatcher
    // transfers both to the same physical owner only after a genuine suspension.
    private async ValueTask<ScopedLeaseLaunch> StartScopedCallWithLeaseAsync(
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
        bool staticScope)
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
                return new ScopedLeaseLaunch(invocation, new PendingServiceScope(lease, scopeContext));
        }
        catch (Exception exception)
        {
            invocation = default;
            failure = exception;
        }

        if (!invocationCompleted)
            return new ScopedLeaseLaunch(FinishCallWithLeaseAsync(invocation, lease, failure));

        var preserveDisposal = staticScope && output is not null && method.TypedInterceptors is null &&
            method.Descriptor.Kind == RpcMethodKind.Unary && !method.Descriptor.SupportsCancellation;
        return new ScopedLeaseLaunch(preserveDisposal ? lease.DisposeForDispatchAsync() : lease.DisposeAsync());
    }
#pragma warning restore CS1998

    internal static ValueTask ConsumeDeferredServiceScope(
        ValueTask invocation, ServiceLease lease, bool canPoolDisposal = false)
    {
        try { invocation.GetAwaiter().GetResult(); }
        catch (Exception exception) { return FinishCallWithLeaseAsync(default, lease, exception); }
        return canPoolDisposal ? lease.DisposeForAwaitingCallAsync() : lease.DisposeAsync();
    }

    internal static ValueTask RestoreDeferredServiceScope(ValueTask invocation, ServiceLease lease, ExecutionContext context)
    {
        var startup = new ServiceScopeTailStartup(invocation, lease);
        ExecutionContext.Run(context, static state => ((ServiceScopeTailStartup)state!).Start(), startup);
        return startup.Tail;
    }

    private sealed class ServiceScopeTailStartup(ValueTask invocation, ServiceLease lease)
    {
        internal ValueTask Tail = invocation;
        internal void Start() => Tail = FinishCallWithLeaseAsync(Tail, lease, null);
    }

    // This lane already has a physical owner. Either it observes the result
    // inline or the response helper consumes the tail once, including on drain.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask FinishCallWithLeaseAsync(
        ValueTask invocation, ServiceLease lease, Exception? failure)
    {
        try { await invocation.ConfigureAwait(false); }
        catch (Exception exception) { failure = exception; }
        try { await lease.DisposeAsync().ConfigureAwait(false); }
        catch (Exception exception) { failure = CombineTerminalExceptions(failure, exception); }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private ValueTask InvokeAcquiredServiceAsync(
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
        StreamManager.InputStreamDrain inputDrain)
    {
        if (!lease.RequiresDisposal && !hasRequestStreams && inputDrain.IsEmpty)
        {
            return InvokeServiceTrackedAsync(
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
        }

        if (!inputDrain.IsEmpty)
        {
            ValueTask invocation;
            try
            {
                invocation = InvokeServiceTrackedAsync(execute, lease.Service, session, generatedBridge,
                    requestId, arguments, output, cancellationToken, context, method, out _);
            }
            catch (Exception exception)
            {
                invocation = ValueTask.FromException(exception);
            }
            return CompleteDynamicOneWayInputAsync(invocation, lease, inputDrain);
        }
        // Only the typed payload fallback. Ready owners and status-only callers
        // keep their existing paths; no stream ownership is moved here.
        if (output is not null && method.TypedInterceptors is not null &&
            method.Descriptor.Kind == RpcMethodKind.Unary && !hasRequestStreams &&
            !ExecutionContext.IsFlowSuppressed())
        {
            return StartTypedPayloadLeaseFallbackAsync(execute, lease, session, generatedBridge,
                requestId, arguments, output, cancellationToken, context, method).GetAwaiter().GetResult();
        }
        return InvokeServiceWithLeaseAsync(
            execute,
            lease,
            session,
            generatedBridge,
            requestId,
            arguments,
            output,
            cancellationToken,
            context,
            hasRequestStreams,
            method);
    }

    // Preserve the async entry's ExecutionContext boundary without carrying its
    // launch parameters through the handler and physical disposal waits.
#pragma warning disable CS1998 // This boundary returns the separately awaited tail synchronously.
    private async ValueTask<ValueTask> StartTypedPayloadLeaseFallbackAsync(
        RpcGeneratedMethodExecutor execute,
        ServiceLease lease,
        RpcSession session,
        IRpcGeneratedServerBridge generatedBridge,
        long requestId,
        ReadOnlySequence<byte> arguments,
        IRpcByteBufferWriter output,
        CancellationToken cancellationToken,
        SharpLinkCallContextSnapshot context,
        InvocationMethod method)
    {
        ValueTask invocation = default;
        Exception? failure = null;
        try
        {
            invocation = InvokeServiceTrackedAsync(execute, lease.Service, session, generatedBridge,
                requestId, arguments, output, cancellationToken, context, method, out _);
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        return FinishTypedPayloadLeaseFallbackAsync(invocation, lease, failure);
    }
#pragma warning restore CS1998

    // Keep the general Task-backed receipt at the dispatch boundary. Only the
    // private disposal receipt is pooled and is consumed in this method.
    private static async ValueTask FinishTypedPayloadLeaseFallbackAsync(
        ValueTask invocation, ServiceLease lease, Exception? failure)
    {
        try
        {
            await invocation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            invocation = default;
        }

        try
        {
            await lease.DisposeForAwaitingCallAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = CombineTerminalExceptions(failure, exception);
        }

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
