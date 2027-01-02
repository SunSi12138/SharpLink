using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitialOutboundTimerExpiresAtTheSubmittedDeadline(bool stream)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var local = new InboundBudgetClock();
        var source = new ManualTimeProvider();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(local))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IPeerDeadlineCallback>();
        var limit = TimeSpan.FromSeconds(5);
        var preparing = proxy.PrepareAsync(limit, ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IPeerDeadlineCallback)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);

        // Only the local clock advances, before registration. The writer sees
        // an unchanged cutoff and has no reason to tighten the attempt timer.
        var parent = new SharpLinkParentDeadline(RpcDeadline.Create(limit, source), source);
        local.Creating = (_, _) => local.Time.Advance(TimeSpan.FromSeconds(1));
        await using var reader = stream ? proxy.Service.StreamAsync(parent).GetAsyncEnumerator(ct) : null;
        Task call = reader == null ? proxy.Service.UnaryAsync(parent).AsTask() : reader.MoveNextAsync().AsTask();
        var request = await wire.ReadAsync(4, 0, 1);
        _ = request.Long();
        var remaining = TimeSpan.FromTicks(request.Long());
        Check(remaining == TimeSpan.FromSeconds(4), "Timer setup did not consume the wire budget.");
        if (stream) (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
        local.Time.Advance(remaining - TimeSpan.FromTicks(1));
        Check(!call.IsCompleted, "The attempt expired early.");
        local.Time.Advance(TimeSpan.FromTicks(1));
        // A late rejection or successful reply cannot replace the deadline.
        if (stream) await wire.WriteAsync(5, 0, 1, [9, 0, 0, 0, 3, 0, 0, 0]);
        else await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I64(42)]);
        await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        (await wire.ReadAsync(6, 0, 1)).End([]);
        Check(peer.IsActive && peer.ReservedStreamBytes == 0, "Expiry damaged the session or leaked credit.");
    }

    [Test]
    public async Task InitialInterceptorTimerChargesSetupBeforeTheFirstStage()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var local = new InboundBudgetClock();
        var limit = TimeSpan.FromSeconds(5);
        var budget = RpcDeadline.Create(limit, local);
        local.Creating = (_, _) => local.Time.Advance(TimeSpan.FromSeconds(1));
        var pipeline = new NodePipeline([], true).Enter(false);
        var interceptor = new InterceptorBudget(budget, local, ct, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = interceptor.RunAsync<int>(() =>
        {
            entered.TrySetResult();
            return new(release.Task);
        }).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            local.Time.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
            Check(!interceptor.Token.IsCancellationRequested, "The interceptor expired early.");
            local.Time.Advance(TimeSpan.FromTicks(1));
            Check(interceptor.Token.IsCancellationRequested, "Timer setup extended the interceptor wait.");
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        }
        finally
        {
            release.TrySetResult(42);
            interceptor.Release(pipeline, false, null);
            await pipeline.Retire().WaitAsync(ct);
        }
        Check(local.Time.ActiveTimerCount == 0, "Interceptor cleanup retained a timer.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InitialInterceptorCorrectionFailurePreservesAnEarlierTimeout(bool timeout)
    {
        var local = new InboundBudgetClock();
        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(5), local);
        var failure = new InvalidOperationException("Correction failed.");
        local.Creating = (_, _) =>
        {
            local.Time.Advance(TimeSpan.FromSeconds(1));
            local.Creating = (tick, state) =>
            {
                if (timeout) tick(state);
                throw failure;
            };
        };
        await ExpectAsync<Exception>(() =>
        {
            var interceptor = new InterceptorBudget(deadline, local, default, default);
            using var stop = interceptor.Cancellation;
            interceptor.Check();
            return Task.CompletedTask;
        }, e => timeout ? e is SharpLinkException { Code: SharpLinkErrorCode.DeadlineExceeded } : ReferenceEquals(e, failure));
        Check(local.Time.ActiveTimerCount == 0, "A failed correction retained the original timer.");
    }
}
