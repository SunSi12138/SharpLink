namespace SharpLink.Server;

internal sealed partial class SharpLinkServer
{
    private sealed class ServerInterceptorGeneration
    {
        private static readonly SharpLinkServerInvocationDelegate Terminal = InvokeTerminalAsync;

        private ServerInterceptorGeneration(int count, SharpLinkServerInvocationDelegate entry)
        {
            Count = count;
            Entry = entry;
        }

        public int Count { get; }
        public SharpLinkServerInvocationDelegate Entry { get; }

        public static ServerInterceptorGeneration Create(ISharpLinkServerInterceptor[] snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            SharpLinkServerInvocationDelegate next = Terminal;
            for (var index = snapshot.Length - 1; index >= 0; index--)
            {
                var node = new ServerInterceptorNode(snapshot[index], BindContinuation(next));
                next = node.InvokeAsync;
            }
            return new ServerInterceptorGeneration(snapshot.Length, next);
        }

        // An interceptor may hand (context, next) to an already-running worker. That worker
        // has its own ExecutionContext; the explicit argument owns this continuation.
        private static SharpLinkServerInvocationDelegate BindContinuation(SharpLinkServerInvocationDelegate next)
            => context => ReferenceEquals(SharpLinkCallContext.Current, context)
                ? next(context) : ResumeInCallAsync(context, next);

        private static async ValueTask ResumeInCallAsync(
            SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
        {
            using var scope = SharpLinkCallContext.Push(context);
            await next(context).ConfigureAwait(false);
        }

        private static async ValueTask InvokeTerminalAsync(SharpLinkServerInvocationContext context)
        {
            context.InterceptorTerminalReached = true;
            var execute = context.InterceptorExecutor
                ?? throw new InvalidOperationException("The Server interceptor terminal entry is unavailable.");
            var service = context.InterceptorService
                ?? throw new InvalidOperationException("The Server interceptor terminal service is unavailable.");
            var generatedBridge = context.InterceptorGeneratedBridge as IRpcGeneratedServerBridge
                ?? throw new InvalidOperationException("The Server interceptor generated bridge is unavailable.");
            var output = context.InterceptorOutput as IRpcByteBufferWriter;
            var timeProvider = context.InterceptorTimeProvider
                ?? throw new InvalidOperationException("The Server interceptor time provider is unavailable.");

            try
            {
                var method = context.Method;
                var entry = default(RpcGeneratedEntryDeadline).WithTypedInterceptors(context.InterceptorTypedInterceptors);
                await execute(service, generatedBridge, in method, context.RequestId, context.InterceptorArguments,
                    output, context.CancellationToken, in entry).ConfigureAwait(false);
                if (context.Status == SharpLinkInvocationStatus.Pending)
                    context.Status = SharpLinkInvocationStatus.Succeeded;
            }
            catch (Exception exception)
            {
                RecordInvocationFailure(context, exception);
                throw;
            }
            finally
            {
                context.Elapsed = timeProvider.GetElapsedTime(context.InterceptorStarted);
            }
        }

        private sealed class ServerInterceptorNode(
            ISharpLinkServerInterceptor interceptor,
            SharpLinkServerInvocationDelegate next)
        {
            public ValueTask InvokeAsync(SharpLinkServerInvocationContext context)
            {
                try
                {
                    var generatedBridge = context.InterceptorGeneratedBridge as IRpcGeneratedServerBridge
                        ?? throw new InvalidOperationException("The Server interceptor generated bridge is unavailable.");
                    generatedBridge.EnsureUserCodeEntry(context.RequestId);
                    return interceptor.InvokeAsync(context, next);
                }
                catch (Exception exception)
                {
                    return ValueTask.FromException(exception);
                }
            }
        }
    }
}
