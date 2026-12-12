using System.Threading;
using SharpLink.Client;
using SharpLink.Sdk;

namespace SharpLink.UnitTests.Client;

public partial class SharpLinkClientInterceptorDeadlineTests
{
    private static async Task VerifyPooledUnaryTerminalAsync(bool directReturn)
    {
        var ambient = new AsyncLocal<string?> { Value = "caller" };
        var interceptor = new TerminalConsumptionInterceptor(directReturn, ambient);
        var transport = new TestClientTransportFactory(ProtocolV2Capabilities.CancellationReason);
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(TimeProvider.System);
            builder.UseRequestTimeout(TimeSpan.FromSeconds(30));
            builder.AddInterceptor(interceptor);
        });
        await client.ConnectAsync();
        var prepared = await ClientInvokerTestHelper.PrepareAsync(client, transport);
        var inspector = (ISharpLinkClientDrainInspector)client;

        // Every invocation reaches the actual transport and suspends before its
        // response. Exercise both permitted public next consumption patterns,
        // interleave errors/cancellation with success, then reuse the frame.
        for (var i = 0; i < 4; i++)
        {
            using var cancellation = new CancellationTokenSource();
            ambient.Value = "caller-" + i;
            var expectedAmbient = ambient.Value;
            var request = default(RpcEmptyRequest);
            var pending = client.InvokeUnary(SMethod, in request, RpcEmptyRequestCodec.Instance,
                client.RuntimeContext.Codecs.GetCodec<int>(), metadata: null, cancellation.Token, prepared);
            var sent = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Request)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!pending.IsCompleted && interceptor.Calls == i + 1 &&
                ambient.Value == expectedAmbient, "terminal really suspends and the launch restores caller context");

            var completion = pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (i == 1)
            {
                await SharpLinkClientRetrySharedSupport.InjectErrorAsync(transport, sent, SharpLinkErrorCode.Unavailable);
                var failure = await CaptureSharpLinkException(completion);
                Ensure(failure.Code == SharpLinkErrorCode.Unavailable, "the original remote error is preserved");
            }
            else if (i == 2)
            {
                cancellation.Cancel();
                await SharpLinkClientRetrySharedSupport.EnsureThrows<OperationCanceledException>(completion);
            }
            else
            {
                await transport.Connection.InjectInt32ResponseAsync(unchecked((long)sent.RequestId), 301 + i);
                Ensure(await completion == 301 + i, "the terminal returns the original response, including after reuse");
            }

            if (!directReturn)
            {
                Ensure(interceptor.Consumed == i + 1 && interceptor.RestoredAmbient,
                    "the interceptor awaits its terminal once and resumes in its own ExecutionContext");
                Ensure(interceptor.Status == (i == 1 ? SharpLinkInvocationStatus.Failed :
                    i == 2 ? SharpLinkInvocationStatus.Cancelled : SharpLinkInvocationStatus.Succeeded),
                    "terminal status is already visible to the consuming interceptor");
                Ensure(interceptor.ErrorCode == (i == 1 ? SharpLinkErrorCode.Unavailable :
                    i == 2 ? SharpLinkErrorCode.Cancelled : (SharpLinkErrorCode?)null),
                    "terminal error code is already visible before the outer chain unwinds");
            }
            Ensure(inspector.ActiveCallCount == 0 && ambient.Value == expectedAmbient,
                "terminal outcome drains logical ownership and restores the caller");
        }
    }

    private sealed class TerminalConsumptionInterceptor(bool directReturn, AsyncLocal<string?> ambient)
        : ISharpLinkClientInterceptor
    {
        internal int Calls;
        internal int Consumed;
        internal bool RestoredAmbient;
        internal SharpLinkInvocationStatus Status;
        internal SharpLinkErrorCode? ErrorCode;

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            Calls++;
            return directReturn ? next(context) : AwaitNextAsync(context, next);
        }

        private async ValueTask<SharpLinkClientInvocationResult> AwaitNextAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            var expected = ambient.Value + "-interceptor";
            ambient.Value = expected;
            try
            {
                return await next(context).ConfigureAwait(false);
            }
            finally
            {
                Consumed++;
                RestoredAmbient = ambient.Value == expected;
                Status = context.Status;
                ErrorCode = context.ErrorCode;
            }
        }
    }
}
