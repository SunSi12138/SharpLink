using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [NotInParallel]
    [Arguments("reply")]
    [Arguments("retry")]
    [Arguments("too-short")]
    [Arguments("backoff")]
    [Arguments("bind")]
    public async Task ForeignParentBoundsTheWaitAndEveryAttempt(string scenario)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var local = new LateBackoffClock(10);
        var source = new ManualTimeProvider();
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(builder => builder.UseTimeProvider(local))
            .UseLimits(new() { MaxIdempotentAttempts = 2 })
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IPeerRetryProbe>();
        var contract = node.ResolveContract(typeof(IPeerRetryProbe)).Contract;
        var initial = TimeSpan.FromSeconds(5);
        var parent = new SharpLinkParentDeadline(RpcDeadline.Create(initial, source), source);
        using var samples = new FailureSamples();
        Task<int> Invoke() => proxy.Service.ReadAsync(42, ct, parent).AsTask();
        Task Deadline(Task pending) => ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.DeadlineExceeded);

        if (scenario == "bind")
        {
            var child = Invoke();
            var follower = peer.CreateProxy<IPeerRetryProbe>().PrepareAsync(initial, ct).AsTask();
            source.AdvanceWithoutRunningTimers(initial);
            await wire.GrantAsync(0, 1, contract, 0x1000001);
            await Deadline(child);
            await follower.WaitAsync(ct);
            Check(samples.Attempts.Length == 0 && peer.IsActive, "Binding outlived the parent and started an attempt.");
            return;
        }

        var preparing = proxy.PrepareAsync(initial, ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);
        await wire.WriteAsync(14, 1, 1, [41]);
        var pong = await outgoing.Reader.ReadAtLeastAsync(17, ct);
        var call = Invoke();
        source.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(2));
        outgoing.Reader.AdvanceTo(pong.Buffer.End);
        var request = await wire.ReadAsync(4, 0, 1);
        var route = request.Long();
        Check(request.Long() == TimeSpan.FromSeconds(3).Ticks, "Wrong initial projection.");

        if (scenario == "reply")
        {
            local.Advance(2999);
            Check(!call.IsCompleted, "The shortened timer fired early.");
            local.Advance(1);
            await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
            await Deadline(call);
            (await wire.ReadAsync(6, 0, 1)).End([]);
            Check(peer.IsActive, "A late reply closed the session.");
            return;
        }

        // Freeze the source while the local clock spends the submitted budget.
        local.Advance(scenario == "too-short" ? 2995 : 1000);
        await wire.WriteAsync(5, 0, 1, [9, 0, 0, 0, 5, 0, 0, 0, 1]);
        if (scenario == "too-short")
        {
            await Task.WhenAny(call, local.BackoffArmed.Task).WaitAsync(ct);
            Check(!local.BackoffArmed.Task.IsCompleted, "Five remaining milliseconds admitted a ten millisecond retry.");
            await Deadline(call);
            return;
        }
        await local.BackoffArmed.Task.WaitAsync(ct);
        if (scenario == "backoff") source.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(3));
        local.Advance(10);
        if (scenario == "backoff")
        {
            await Deadline(call);
            Check(samples.Attempts.Length == 1, "An expired parent started a second attempt.");
            CheckFailureEvent(samples.Calls.Single(), SharpLinkErrorCode.DeadlineExceeded, "Backoff", "deadline", false);
            return;
        }
        var retry = await wire.ReadAsync(4, 0, 2);
        Check(retry.Long() == route && retry.Long() == TimeSpan.FromMilliseconds(1990).Ticks,
            "The retry renewed the submitted budget.");
        await wire.WriteAsync(5, 0, 2, [.. new byte[8], .. I32(42)]);
        Check(await call.WaitAsync(ct) == 42 && samples.Attempts.Length == 2, "A valid retry failed.");
    }

    [Test]
    public async Task SavedInterceptorParentChecksItsForeignAncestorBeforeShortCircuit()
    {
        var local = new ManualTimeProvider();
        var source = new ManualTimeProvider();
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(local)).Build();
        SharpLinkParentDeadline saved = default;
        var entered = 0;
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>((value, context, _) =>
        {
            saved = context.Call.ParentDeadline;
            ++entered;
            return new(value);
        })], outbound: true);
        await node.StartAsync();
        var channel = new PeerChannel(node, static () => [], new(1, default, []), null);
        var method = new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, true, false, false, null);
        var codec = channel.RuntimeContext.Codecs.GetCodec<int>();
        Task<int> Invoke(SharpLinkParentDeadline parent)
            => channel.InvokeUnaryAsync(method, 42, codec, codec, null, parentDeadline: parent).AsTask();
        var budget = TimeSpan.FromMilliseconds(100);
        Check(await Invoke(new(RpcDeadline.Create(budget, source), source)) == 42, "Initial child failed.");
        source.AdvanceWithoutRunningTimers(budget);
        await ExpectAsync<SharpLinkException>(() => Invoke(saved), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        Check(entered == 1, "A short circuit concealed the expired ancestor.");
    }
}
