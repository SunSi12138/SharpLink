using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IJsonTimedReplies : IService
{
    [Sdk.Timeout(1)] ValueTask<int> ValueAsync(CancellationToken cancellationToken);
    [Sdk.Timeout(1)] IAsyncEnumerable<int> ItemsAsync(CancellationToken cancellationToken);
}

public sealed partial class JsonRpcGatewayTests
{
    public enum PeerReplyOrder
    {
        CancelCallFirst, CancelReaderFirst, ReplyBeforeCancel,
        ExpireFirst, ExpireAfterAck, ReplyBeforeExpiry
    }

    [Test]
    [Arguments(false, PeerReplyOrder.CancelCallFirst)]
    [Arguments(false, PeerReplyOrder.ReplyBeforeCancel)]
    [Arguments(true, PeerReplyOrder.CancelCallFirst)]
    [Arguments(true, PeerReplyOrder.CancelReaderFirst)]
    [Arguments(false, PeerReplyOrder.ExpireFirst)]
    [Arguments(true, PeerReplyOrder.ExpireFirst)]
    [Arguments(true, PeerReplyOrder.ExpireAfterAck)]
    [Arguments(false, PeerReplyOrder.ReplyBeforeExpiry)]
    [Arguments(true, PeerReplyOrder.ReplyBeforeExpiry)]
    public async Task PeerReplyHonorsArrivalOrderWhileAWriteIsBlocked(bool stream, PeerReplyOrder order)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = PeerGateway();
        gateway.RegisterPeerContract<IJsonTimedReplies>(facts => facts.HasScope("read"));
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var published = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var separateWrite = order == PeerReplyOrder.ExpireAfterAck;
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "blocked", identity, send: (message, token) =>
        {
            if (published.TrySetResult(Parse(message)) && separateWrite) return default;
            return new ValueTask(release.Task.WaitAsync(token));
        });
        await session.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            if (stream) await NegotiateOutputAsync(session, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonTimedReplies>();
            using var call = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var consumer = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var reader = stream ? proxy.ItemsAsync(call.Token).GetAsyncEnumerator(consumer.Token) : null;
            var result = reader is null ? proxy.ValueAsync(call.Token).AsTask() : ReadFirstAsync(reader);
            Task blocked = Task.CompletedTask;
            Task<byte[]?> dispatch;
            try
            {
                var request = await published.Task.WaitAsync(token);
                var id = CallbackId(request);
                var output = stream ? ReadReverseOutput(request) : default;
                if (separateWrite)
                {
                    Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Accepted), token) is null);
                    blocked = session.SendAsync("{}"u8.ToArray(), token).AsTask();
                    Check(!blocked.IsCompleted);
                }
                if (order == PeerReplyOrder.CancelCallFirst) call.Cancel();
                if (order == PeerReplyOrder.CancelReaderFirst) consumer.Cancel();
                if (order is PeerReplyOrder.ExpireFirst or PeerReplyOrder.ExpireAfterAck)
                    await ElapseAsync(request, token);

                var reply = stream
                    ? "[" + (separateWrite ? "" : output.Accepted + ",") + output.Item(0, "42") + ","
                        + output.Complete(1) + "," + output.Result(1) + "]"
                    : $$"""{"jsonrpc":"2.0","id":"{{id}}","result":42}""";
                dispatch = session.DispatchAsync(Encoding.UTF8.GetBytes(reply), token).AsTask();
                if (order is PeerReplyOrder.ReplyBeforeCancel or PeerReplyOrder.ReplyBeforeExpiry)
                {
                    await dispatch.WaitAsync(token);
                    if (order == PeerReplyOrder.ReplyBeforeCancel) call.Cancel();
                    else await ElapseAsync(request, token);
                }
            }
            // A late accepted notification cannot override a cancellation already waiting for the writer.
            finally { release.TrySetResult(); }
            await blocked.WaitAsync(token);
            Check(await dispatch.WaitAsync(token) is null);

            if (order is PeerReplyOrder.CancelCallFirst or PeerReplyOrder.CancelReaderFirst)
                await ExpectOpeningCancellationAsync(result, token);
            else if (order is PeerReplyOrder.ExpireFirst or PeerReplyOrder.ExpireAfterAck)
                await PeerFailureAsync(result, SharpLinkErrorCode.DeadlineExceeded, token);
            else
            {
                Check(await result.WaitAsync(token) == 42);
                if (reader is not null) Check(!await reader.MoveNextAsync().AsTask().WaitAsync(token));
            }
            return null;
        }

        // Assert the outcome of the first move independently. A later terminal
        // error cannot retract a stale item already delivered to the consumer.
        static async Task<int> ReadFirstAsync(IAsyncEnumerator<int> reader)
        {
            Check(await reader.MoveNextAsync());
            return reader.Current;
        }

        static async Task ElapseAsync(JsonElement request, CancellationToken token)
        {
            var milliseconds = request.GetProperty("_meta").GetProperty("timeoutMs").GetInt32();
            Check(milliseconds is > 0 and <= 1000);
            var clock = TimeProvider.System;
            var deadline = RpcDeadline.Create(TimeSpan.FromMilliseconds(milliseconds), clock);
            while (!deadline.IsExpired(clock))
                await Task.Delay(deadline.GetRemaining(clock) + TimeSpan.FromMilliseconds(1), token);
        }
    }
}
