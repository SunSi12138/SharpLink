using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task OutputRequiresAnIndividualNegotiatedRequestBeforeFactoryActivation()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var created = 0;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("json").AllowAnonymous("json").Build();
        await using var service = await node.CreateServiceAsync<IJsonGateway>(_ =>
        {
            Interlocked.Increment(ref created);
            return new JsonGateway();
        }, RpcLifetime.Call, Expose.On("json"), ct);
        await node.StartAsync(ct);
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { StreamWindow = 1 });
        gateway.RegisterService(service, "json");
        const string plain = """{"jsonrpc":"2.0","id":7,"method":"IJsonGateway.RangeAsync","params":[1]}""";
        var open = OpenRange(7, 1, 1);
        Check(Error(await CallAsync(gateway, plain)) == -32601);
        Check(Error(await CallAsync(gateway, open)) == -32601);

        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "output", null, send: (message, _) =>
        {
            frames.Add(Parse(message));
            return default;
        });
        await session.RunAsync(DriveAsync, ct);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            async Task<JsonElement> DispatchAsync(string json)
                => Parse((await session.DispatchAsync(Encoding.UTF8.GetBytes(json), token))!);

            Check(Error(await DispatchAsync(plain)) == -32601);
            Check(Error(await DispatchAsync(open)) == -32601);
            var disabled = await DispatchAsync(FlowCapabilities.Replace("\"streams/1\"", "", StringComparison.Ordinal));
            Check(disabled.GetProperty("result").GetProperty("extensions").GetArrayLength() == 0);
            Check(Error(await DispatchAsync(plain)) == -32601);
            await NegotiateOutputAsync(session, token);
            Check(Error(await DispatchAsync(plain)) == -32601);
            Check(Error((await DispatchAsync("[" + open + "]"))[0]) == -32601);
            var notify = open.Replace("\"id\":7,", "", StringComparison.Ordinal);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(notify), token) is null);
            Check(created == 0 && frames.Count == 0);
            CheckOutputResult(await DispatchAsync(open), 7, "d:1", 1);
            Check(created == 1 && frames.Count == 3);
            CheckAcceptedOutput(frames[0], "d:1");
            Check(OutputParams(frames[1], "item", "d:1").GetProperty("seq").GetInt32() == 0);
            Check(OutputParams(frames[2], "complete", "d:1").GetProperty("count").GetInt32() == 1);
            return null;
        }
    }

    [Test]
    [Arguments(4, SharpLinkErrorCode.InvalidArgument)]
    [Arguments(3, SharpLinkErrorCode.ResourceExhausted)]
    public async Task ReverseOutputFaultStopsDuplexInputBeforeCancellationCanFlush(int bytes, SharpLinkErrorCode expected)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            StreamWindow = 1,
            MaxBufferedStreamBytes = bytes
        });
        gateway.RegisterPeerContract<IJsonFlow>(static _ => true);
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<JsonElement>();
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "reverse-fault", identity, send: (message, token) =>
        {
            frames.Add(Parse(message));
            return frames.Count == 2 ? new ValueTask(resume.Task.WaitAsync(token)) : ValueTask.CompletedTask;
        });
        await session.RunAsync(DriveAsync, guard.Token);
        Check(frames.Count == 3 && session.BufferedStreamBytes == 0);
        new ReverseOutput(CallbackId(frames[0]), "l:1").CheckCancel(frames[2]);

        async IAsyncEnumerable<int> Input([EnumeratorCancellation] CancellationToken token = default)
        {
            entered.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                yield break;
            }
            finally
            {
                Check(token.IsCancellationRequested);
                exited.SetResult();
            }
        }

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            await NegotiateOutputAsync(session, token);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonFlow>();
            await using var reader = proxy.Double(Input(), token).GetAsyncEnumerator(token);
            var next = reader.MoveNextAsync().AsTask();
            var output = new ReverseOutput(CallbackId(frames.Single()), "l:1");
            Check(await session.DispatchAsync("""
                {"jsonrpc":"2.0","method":"$/stream/accepted","params":{"call":"l:1","inputCredit":{"x":1}}}
                """u8.ToArray(), token) is null);
            await entered.Task.WaitAsync(token);
            var blocked = session.SendAsync("{}"u8.ToArray(), token).AsTask();
            try
            {
                Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Item(0, "6")), token) is null);
                if (bytes == sizeof(int))
                {
                    // The first item fits and has been consumed, but no new credit has been published.
                    Check(await next.WaitAsync(token) && reader.Current == 6 && session.BufferedStreamBytes == 0);
                    next = reader.MoveNextAsync().AsTask();
                    Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Item(1, "8")), token) is null);
                }
                await exited.Task.WaitAsync(token);
                Check(!blocked.IsCompleted && !next.IsCompleted && frames.Count == 2);
            }
            finally { resume.TrySetResult(); }
            await blocked.WaitAsync(token);
            await PeerFailureAsync(next, expected, token);
            Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Finish(2)), token) is null);
            return null;
        }
    }

    [Test]
    public Task SuspendedReverseReaderReleasesBufferedBytesOnCancellation()
        => VerifySuspendedReaderCancellationAsync(afterReply: false);

    [Test]
    public Task SuspendedReverseReaderReturnsUnreadBytesAfterFinalReply()
        => VerifySuspendedReaderCancellationAsync(afterReply: true);

    private static async Task VerifySuspendedReaderCancellationAsync(bool afterReply)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { StreamWindow = 2 });
        gateway.RegisterPeerContract<IJsonGateway>(facts => facts.HasScope("read"));
        var identity = new SharpLinkAuthenticationContext("device", "fleet", ["read"]);
        var request = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new JsonRpcBridgeDispatcher.Session(gateway, "suspended", identity, send: (message, _) =>
        {
            if (!request.TrySetResult(Parse(message))) cancel.SetResult(Parse(message));
            return default;
        }, closeOutput: afterReply ? _ => Task.CompletedTask : null);
        await session.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            var caps = FlowCapabilities.Replace("\"window\":1", "\"window\":2", StringComparison.Ordinal);
            Check(Parse((await session.DispatchAsync(Encoding.UTF8.GetBytes(caps), token))!)
                .GetProperty("result").GetProperty("window").GetInt32() == 2);
            var peer = await ConnectedAsync(gateway, token);
            var proxy = peer.GetProxy<IJsonGateway>();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var reader = proxy.RangeAsync(3, stop.Token).GetAsyncEnumerator(token);
            var first = reader.MoveNextAsync().AsTask();
            var frame = await request.Task.WaitAsync(token);
            var descriptor = frame.GetProperty("_meta").GetProperty("streams");
            Check(descriptor.GetProperty("outputCredit").GetInt32() == 2);
            var output = new ReverseOutput(CallbackId(frame), descriptor.GetProperty("call").GetString()!);
            foreach (var control in new[] { output.Accepted, output.Item(0, "42"), output.Item(1, "43") })
                Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(control), token) is null);
            Check(await first.WaitAsync(token) && reader.Current == 42 && session.BufferedStreamBytes > 0);
            if (afterReply)
            {
                Check(await session.DispatchAsync(Encoding.UTF8.GetBytes(output.Finish(2)), token) is null);
                // Join callback cleanup without cancelling the session or moving the reader.
                await peer.InitiateGoAwayAsync(cancellationToken: token);
                Check(session.BufferedStreamBytes == sizeof(int));
            }
            await stop.CancelAsync();
            if (afterReply) Check(!cancel.Task.IsCompleted);
            else output.CheckCancel(await cancel.Task.WaitAsync(token));
            Check(session.BufferedStreamBytes == 0 && reader.Current == 42);
            return null;
        }
    }
}
