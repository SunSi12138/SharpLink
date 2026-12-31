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
    public async Task SuspendedReverseReaderReleasesBufferedBytesOnCancellation()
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
        });
        await session.RunAsync(DriveAsync, guard.Token);

        async ValueTask<byte[]?> DriveAsync(CancellationToken token)
        {
            var caps = FlowCapabilities.Replace("\"window\":1", "\"window\":2", StringComparison.Ordinal);
            Check(Parse((await session.DispatchAsync(Encoding.UTF8.GetBytes(caps), token))!)
                .GetProperty("result").GetProperty("window").GetInt32() == 2);
            var proxy = (await ConnectedAsync(gateway, token)).GetProxy<IJsonGateway>();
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
            await stop.CancelAsync();
            output.CheckCancel(await cancel.Task.WaitAsync(token));
            Check(session.BufferedStreamBytes == 0);
            return null;
        }
    }
}
