using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeferredChildStreamResamplesTheParentClockAtFirstPull(bool expired)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var local = new ManualTimeProvider();
        var source = new ParentSamplingClock { Now = 9_000_000_000 };
        var pipe = "n5-foreign-parent-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(builder => builder.UseTimeProvider(local)).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(builder => builder.UseTimeProvider(local)).Build();
        var probe = new ParentProbe();
        await using var service = await server.CreateServiceAsync<IPeerDeadlineCallback>(probe, Expose.On("api"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.OpenSessionAsync("api", ct)).GetProxy<IPeerDeadlineCallback>();
        var parent = new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(5), source), source);
        await using var reader = proxy.StreamAsync(parent).GetAsyncEnumerator(ct);
        source.Now += expired ? 5_000_000_000 : 2_000_000_000;
        if (expired)
        {
            await ExpectAsync<SharpLinkException>(() => reader.MoveNextAsync().AsTask().WaitAsync(ct),
                error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
            Check(probe.Calls == 0, "A deferred child outlived its parent.");
        }
        else
        {
            Check(await reader.MoveNextAsync() && reader.Current == TimeSpan.FromSeconds(3).Ticks &&
                !await reader.MoveNextAsync() && probe.Calls == 1, "The stream renewed the parent's budget.");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task QueuedChildResamplesTheParentClockBeforeAssigningARequestId(bool expired)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var local = new ManualTimeProvider();
        var source = new ManualTimeProvider();
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        var identity = new SharpLinkAuthenticationContext("worker", "east", ["read"]);
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) =>
            ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(identity)));
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(builder => builder.UseTimeProvider(local))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).Authenticate("wire", verifier).Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IPeerDeadlineCallback>();
        var contract = node.ResolveContract(typeof(IPeerDeadlineCallback)).Contract;
        var preparing = proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);

        // Backpressure the Pong so the prepared child waits in the request lane.
        await wire.WriteAsync(14, 1, 1, [41]);
        var pong = await outgoing.Reader.ReadAtLeastAsync(17, ct);
        var parent = new SharpLinkParentDeadline(RpcDeadline.Create(TimeSpan.FromSeconds(5), source) with
            { Origin = new(identity, source) }, source);
        var child = proxy.Service.UnaryAsync(parent).AsTask();
        source.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(expired ? 5 : 2));
        // The next independent request must still receive ID 1 after expiry.
        var accepted = expired ? proxy.Service.UnaryAsync().AsTask() : child;
        outgoing.Reader.AdvanceTo(pong.Buffer.End);
        var request = await wire.ReadAsync(4, 0, 1);
        var route = 0x1000001 + contract.Methods.TakeWhile(m => m.Name != nameof(IPeerDeadlineCallback.UnaryAsync)).Count();
        Check(request.Long() == route && request.Long() == TimeSpan.FromSeconds(expired ? 30 : 3).Ticks,
            "The writer assigned an ID with a stale parent budget.");
        await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I64(42)]);
        if (expired)
            await ExpectAsync<SharpLinkException>(() => child.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        Check(await accepted.WaitAsync(ct) == 42 && peer.IsActive, "Checking the queued parent damaged the session.");
    }
}
