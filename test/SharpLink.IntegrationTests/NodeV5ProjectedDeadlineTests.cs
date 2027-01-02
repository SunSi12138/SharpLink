using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public void LateClockSampleCannotExtendTheBudgetOfTheNextAttempt()
    {
        var local = new ManualTimeProvider();
        var source = new ParentSamplingClock();
        var limit = TimeSpan.FromSeconds(5);
        var parent = new ForeignParentDeadline(new(RpcDeadline.Create(limit, source), source));
        var first = RpcDeadline.Create(limit, local) with { Source = parent };
        var retry = first;
        source.Now = 1_000_000_000;
        // The original writer has sampled four seconds but has not published
        // that value. A second writer already commits a shorter projection.
        source.AfterSample = () =>
        {
            local.AdvanceWithoutRunningTimers(TimeSpan.FromMilliseconds(10));
            source.Now = 2_000_000_000;
            Check(parent.Refresh(ref retry, local), "The retry failed to tighten its deadline.");
        };
        Check(parent.Refresh(ref first, local), "The initial projection did not shrink.");
        var expected = TimeSpan.FromSeconds(3);
        Check(retry.GetRemaining(local) == expected && first.GetRemaining(local) == expected &&
            parent.Current(retry).GetRemaining(local) == expected, "A stalled writer renewed the shared logical budget.");
        local.AdvanceWithoutRunningTimers(expected);
        Check(parent.Current(first).IsExpired(local), "A later retry could use the stale projection.");
    }

    [Test]
    public async Task InterceptorWaitHonorsTheShorterSubmittedForeignBudgetAfterTheReply()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var local = new ManualTimeProvider();
        var source = new ManualTimeProvider();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(builder => builder.UseTimeProvider(local))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var replied = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<int> Observe(int value, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<int, int> next)
        {
            source.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(2));
            var result = await next.InvokeAsync(value);
            replied.SetResult(context.CancellationToken);
            await release.Task.WaitAsync(ct);
            return result;
        }
        await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>(Observe)], outbound: true);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.CreateProxy<IPeerRetryProbe>();
        var contract = node.ResolveContract(typeof(IPeerRetryProbe)).Contract;
        var limit = TimeSpan.FromSeconds(5);
        var preparing = proxy.PrepareAsync(limit, ct).AsTask();
        await wire.GrantAsync(0, 1, contract, 0x1000001);
        await preparing.WaitAsync(ct);
        var parent = new SharpLinkParentDeadline(RpcDeadline.Create(limit, source), source);
        var call = proxy.Service.ReadAsync(42, ct, parent).AsTask();
        try
        {
            var request = await wire.ReadAsync(4, 0, 1);
            _ = request.Long();
            Check(request.Long() == TimeSpan.FromSeconds(3).Ticks, "The intercepted call renewed its budget.");
            await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
            var token = await replied.Task.WaitAsync(ct);
            local.Advance(TimeSpan.FromMilliseconds(2999));
            Check(!call.IsCompleted && !token.IsCancellationRequested, "The outer interceptor expired early.");
            local.Advance(TimeSpan.FromMilliseconds(1));
            Check(token.IsCancellationRequested, "A completed attempt left the outer wait on the original timer.");
            await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            Check(peer.IsActive, "Timing out the interceptor closed a healthy session.");
        }
        finally
        {
            release.TrySetResult();
            await ((Task)call).WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
