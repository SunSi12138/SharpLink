namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    // Keep the async entry's ExecutionContext isolation, but leave the launch inputs
    // (arguments, executor, bridge, writer and context) out of the pending cleanup frame.
#pragma warning disable CS1998 // Launch always returns synchronously with the observable tail.
    private async ValueTask<ValueTask> StartServiceWithLease(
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
        ValueTask invocation = default;
        Exception? failure = null;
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
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        var scope = lease.GetInvocationScopeCleanup();
        return hasRequestStreams
            ? FinishServiceLeaseAsync(invocation, new ServiceScopeWithInputDrain(scope, session, requestId), failure)
            : FinishServiceLeaseAsync(invocation, new ServiceScopeOnly(scope), failure);
    }
#pragma warning restore CS1998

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
