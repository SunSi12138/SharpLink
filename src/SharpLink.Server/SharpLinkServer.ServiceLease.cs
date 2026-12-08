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
        var disposeDirectly = false;
        try
        {
            var launched = InvokeServiceTrackedAsync(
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

            if (!hasRequestStreams && launched.IsCompletedSuccessfully)
            {
                launched.GetAwaiter().GetResult();
                disposeDirectly = true;
            }
            else
            {
                invocation = launched;
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        // The successful handler has already been observed exactly once. The
        // privately joined lease still owns cleanup; if it faults, do not re-enter it.
        if (disposeDirectly)
            return lease.DisposeAsync();

        return hasRequestStreams
            ? FinishServiceLeaseAsync(invocation, new ServiceScopeWithInputDrain(lease, session, requestId), failure)
            : FinishServiceLeaseAsync(invocation, new ServiceScopeOnly(lease), failure);
    }
#pragma warning restore CS1998

    // Only the dynamic input-drain tail needs a session and request id. The two
    // server-owned shapes keep those fields out of an ordinary Call DI frame.
    private interface IServiceInvocationCleanup
    {
        ValueTask CompleteRequestStreamsAsync();
        ValueTask DisposeScopeAsync();
    }

    private readonly struct ServiceScopeOnly(ServiceLease lease) : IServiceInvocationCleanup
    {
        public ValueTask CompleteRequestStreamsAsync() => ValueTask.CompletedTask;
        public ValueTask DisposeScopeAsync() => lease.DisposeAsync();
    }

    private readonly struct ServiceScopeWithInputDrain(
        ServiceLease lease, RpcSession session, long requestId) : IServiceInvocationCleanup
    {
        public ValueTask CompleteRequestStreamsAsync()
            => CompleteDynamicRequestStreamsAsync(session, requestId, hasRequestStreams: true);

        public ValueTask DisposeScopeAsync() => lease.DisposeAsync();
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
        finally
        {
            // The consumed handler may hold user state. Keep only the cleanup owners.
            invocation = default;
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
