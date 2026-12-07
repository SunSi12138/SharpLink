using System.Runtime.CompilerServices;

namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private readonly record struct PendingServiceScope(ServiceLease Lease, ExecutionContext? Context);
    private readonly record struct StaticScopeLaunch(ValueTask Invocation, PendingServiceScope Scope = default);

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
                callState.DeferServiceScope(lease, scopeContext);
                return invocation;
            }
        }
        catch (Exception exception)
        {
            invocation = default;
            failure = exception;
        }

        return invocationCompleted ? lease.DisposeAsync() : FinishCallWithLeaseAsync(invocation, lease, failure);
    }

    // Static calls have no execution lease and may not yet have a physical call
    // state. Leave tracker creation to the response owner after a real suspension.
    private async ValueTask<StaticScopeLaunch> StartStaticCallWithLeaseAsync(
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
                return new StaticScopeLaunch(invocation, new PendingServiceScope(lease, scopeContext));
        }
        catch (Exception exception)
        {
            invocation = default;
            failure = exception;
        }

        return new StaticScopeLaunch(invocationCompleted ? lease.DisposeAsync() : FinishCallWithLeaseAsync(invocation, lease, failure));
    }
#pragma warning restore CS1998

    internal static ValueTask ConsumeDeferredServiceScope(ValueTask invocation, ServiceLease lease)
    {
        try { invocation.GetAwaiter().GetResult(); }
        catch (Exception exception) { return FinishCallWithLeaseAsync(default, lease, exception); }
        return lease.DisposeAsync();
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
