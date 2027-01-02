using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    public async Task EmitV5PeerDiscoveryAndBindingUseTheSameDirectionAndOwner()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var pipe = "emit-v5-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("published", pipe)
            .AllowAnonymous("published").AllowDiscovery("published").Build();
        await using var registration = await server.CreateServiceAsync<IEmitV5>(
            new EmitV5Service(), Expose.On("published"), ct);
        await server.StartAsync(ct);
        await using var caller = SharpLinkNode.CreateBuilder().DialPipe("caller", pipe)
            .AllowAnonymous("caller").Build();
        await caller.StartAsync(ct);
        var session = await caller.ConnectAsync("caller", ct);
        var view = await SharpLinkDynamicClient.CreateAsync(session, nameof(IEmitV5), ct);
        var document = await session.GetSchemaAsync(view.Schema.ContractId, ct);
        var hash = document.Entry.AssemblyHash;
        var stale = document with { Entry = document.Entry with { AssemblyHash = new RpcHash128(hash.High ^ 1, hash.Low) } };
        var result = await view.BindMethod("ProductAsync").InvokeNodeAsync(cancellationToken: ct);
        Ensure(result?["Labels"]?["tea"]?.GetValue<string>() == "茶", "interpreted peer response");
        using var emitted = new SharpLinkEmitClient(view);
        var product = (ITuple)(await emitted.InvokeAsync("ProductAsync", cancellationToken: ct))!;
        Ensure(product[0] is null && product[1] is Dictionary<string, string> labels && labels["tea"] == "茶",
            "compiled peer response");
        var error = await CaptureExceptionAsync(InvokeStale());
        Ensure(error is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition },
            "the existing grant does not permit a stale fingerprint");

        async Task InvokeStale()
        {
            var previous = SharpLinkDynamicClient.Create(session, stale);
            await previous.InvokeAsync("ProductAsync", cancellationToken: ct);
        }
    }
}
