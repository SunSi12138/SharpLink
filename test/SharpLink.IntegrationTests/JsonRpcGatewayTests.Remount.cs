using System.Net;
using System.Text;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class JsonRpcGatewayTests
{
    [Test]
    public async Task V5ExplicitRemountKeepsASuspendedDuplexStreamOnTheDisconnectedSession()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var oldServer = CreateUpstream();
        await using var newServer = CreateUpstream();
        await using var oldFlow = await oldServer.CreateServiceAsync<IJsonFlow>(new JsonFlow(), Expose.On("api"), ct);
        await using var newFlow = await newServer.CreateServiceAsync<IJsonFlow>(new JsonFlow { Factor = 3 }, Expose.On("api"), ct);
        await oldServer.StartAsync(ct);
        await newServer.StartAsync(ct);
        await using var client = SharpLinkNode.CreateBuilder()
            .DialTcp("old", "127.0.0.1", ((IPEndPoint)oldServer.GetLocalEndPoint("api")!).Port).AllowAnonymous("old")
            .DialTcp("new", "127.0.0.1", ((IPEndPoint)newServer.GetLocalEndPoint("api")!).Port).AllowAnonymous("new")
            .UseGeneratedManifests([]).Build();
        await client.StartAsync(ct);
        await using var oldSession = await client.OpenSessionAsync("old", ct);
        await using var newSession = await client.OpenSessionAsync("new", ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        var contract = typeof(IJsonFlow).FullName!;
        await gateway.MountSchemasAsync(oldSession, [contract], ct);
        var open = FlowOpen.Replace("IJsonFlow", contract, StringComparison.Ordinal);
        var oldAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldItem = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newItem = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downstream = new JsonRpcBridgeDispatcher.Session(gateway, "remount", null, send: CaptureAsync);
        await NegotiateOutputAsync(downstream, ct);
        var original = downstream.DispatchAsync(Encoding.UTF8.GetBytes(open), ct).AsTask();
        try
        {
            await oldAccepted.Task.WaitAsync(ct);
            Check(await downstream.DispatchAsync(Encoding.UTF8.GetBytes(FlowItem), ct) is null);
            Check(await oldItem.Task.WaitAsync(ct) == 6);
            await oldSession.DisposeAsync();
            await gateway.MountSchemasAsync(newSession, [contract], ct);
            Check(!original.IsCompleted);
        }
        finally { resume.TrySetResult(); }
        var failed = Parse((await original.WaitAsync(ct))!);
        Check(failed.GetProperty("id").GetInt32() == 17 && Error(failed) == -32003);

        var next = downstream.DispatchAsync(Next(open), ct).AsTask();
        await newAccepted.Task.WaitAsync(ct);
        Check(await downstream.DispatchAsync(Encoding.UTF8.GetBytes(FlowEnd), ct) is null);
        Check(await downstream.DispatchAsync(Next(FlowItem), ct) is null);
        Check(await newItem.Task.WaitAsync(ct) == 9);
        Check(await downstream.DispatchAsync(Next(FlowEnd), ct) is null);
        CheckOutputResult(Parse((await next.WaitAsync(ct))!), 17, "d:8", 1);

        static SharpLinkNode CreateUpstream() => SharpLinkNode.CreateBuilder().ListenTcp("api", IPAddress.Loopback, 0)
            .AllowAnonymous("api").AllowDiscovery("api").Build();

        static byte[] Next(string frame) => Encoding.UTF8.GetBytes(frame.Replace("d:7", "d:8", StringComparison.Ordinal));

        async ValueTask CaptureAsync(ReadOnlyMemory<byte> message, CancellationToken token)
        {
            var frame = Parse(message);
            var method = frame.GetProperty("method");
            var parameters = frame.GetProperty("params");
            var call = parameters.GetProperty("call").GetString();
            Check(call is "d:7" or "d:8");
            if (method.ValueEquals("$/stream/accepted"))
                (call == "d:7" ? oldAccepted : newAccepted).SetResult();
            else if (method.ValueEquals("$/stream/item"))
            {
                var item = OutputParams(frame, "item", call!).GetProperty("data").GetInt32();
                (call == "d:7" ? oldItem : newItem).SetResult(item);
                if (call == "d:7") await resume.Task.WaitAsync(token);
            }
        }
    }

    [Test]
    public async Task V5DisconnectedMountReleasesRegistrationAndFailedDiscoveryCannotDisplaceALiveMount()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("api", IPAddress.Loopback, 0)
            .AllowAnonymous("api").AllowDiscovery("api").Build();
        await using var service = await server.CreateServiceAsync<IJsonGateway>(new JsonGateway(), Expose.On("api"), ct);
        await server.StartAsync(ct);
        var port = ((IPEndPoint)server.GetLocalEndPoint("api")!).Port;
        await using var client = SharpLinkNode.CreateBuilder().DialTcp("upstream", "127.0.0.1", port)
            .AllowAnonymous("upstream").UseGeneratedManifests([]).Build();
        await client.StartAsync(ct);
        await using var first = await client.OpenSessionAsync("upstream", ct);
        await using var second = await client.OpenSessionAsync("upstream", ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        var contract = typeof(IJsonGateway).FullName!;
        var request = Add.Replace("IJsonGateway", contract, StringComparison.Ordinal);
        await gateway.MountSchemasAsync(first, [contract], ct);
        await first.DisposeAsync();
        await UntilAsync(() =>
        {
            try { gateway.RegisterService<IJsonFlow>(new JsonFlow()); }
            catch (InvalidOperationException) { return false; }
            return true;
        }, ct);
        Check(Error(await CallAsync(gateway, request)) == -32601);
        await PeerFailureAsync(gateway.MountSchemasAsync(first, [contract], ct).AsTask(), SharpLinkErrorCode.Unavailable, ct);
        await gateway.MountSchemasAsync(second, [contract], ct);
        var rejected = false;
        try { await gateway.MountSchemasAsync(first, [contract], ct); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && second.IsActive);
        Check((await CallAsync(gateway, request)).GetProperty("result").GetInt32() == 42);
        await gateway.DisposeAsync();
        Check(second.IsActive);
    }
}
