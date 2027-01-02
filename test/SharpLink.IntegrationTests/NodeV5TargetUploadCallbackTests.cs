using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("reply", false)]
    [Arguments("caller", false)]
    [Arguments("caller", true)]
    [Arguments("deadline", false)]
    [Arguments("deadline", true)]
    [Arguments("grace", false)]
    [Arguments("grace", true)]
    public async Task TargetRetainsRunningAndQueuedUploadCallbacksAfterProducerAndPeerExit(string trigger, bool oneWay)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        using var resumeFirst = new ManualResetEventSlim();
        using var resumeLast = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeProducer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int producers = 0, callbacks = 0;

        async IAsyncEnumerable<int> Upload([EnumeratorCancellation] CancellationToken token = default)
        {
            // Leave both registrations with the source. Disposing either here
            // could wait for a running callback or suppress a queued one.
            token.Register(() =>
            {
                last.TrySetResult();
                resumeLast.Wait(ct);
                Interlocked.Increment(ref callbacks);
            });
            token.Register(() =>
            {
                first.TrySetResult();
                resumeFirst.Wait(ct);
                Interlocked.Increment(ref callbacks);
                throw new InvalidOperationException("The first callback failed.");
            });
            entered.SetResult();
            try
            {
                await resumeProducer.Task.WaitAsync(ct);
                token.ThrowIfCancellationRequested();
                yield return 1;
            }
            finally { Interlocked.Increment(ref producers); }
        }

        var clock = new ManualTimeProvider();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        await using var cleanup = new ChangeCleanup(node);
        await node.StartAsync(ct);
        var target = await node.CreateTargetAsync("owner", new(["wire"]), ct);
        await using var targetCleanup = new ChangeCleanup(target);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenDrainPeerAsync(ReadyAsync(), wire, 3, ct);
        try
        {
            var contract = node.ResolveContract(oneWay ? typeof(IEmitV5) : typeof(IObservedRead)).Contract;
            var reply = oneWay ? null : target.GetProxy<IObservedRead>().Skip(Upload(), caller.Token).AsTask();
            Task pending = reply ?? (Task)target.GetProxy<IEmitV5>().PostAsync(Upload(), caller.Token).AsTask();
            await wire.GrantAsync(0, 1, contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            await wire.WriteAsync(9, 0, 1, [1, 0]);
            await entered.Task.WaitAsync(ct);

            // Fire the call deadline before retirement arms its own timeout.
            if (trigger == "deadline")
            {
                clock.Advance(node.Limits.CallTimeout);
                await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                    error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
                (await wire.ReadAsync(6, 0, 1)).End([]);
            }
            var drain = (await target.RemoveAsync(cancellationToken: ct)).Retirement;
            (await wire.ReadAsync(10, 1, 0)).End(I64(0));
            await wire.WriteAsync(10, 0, 0, I64(1));
            if (trigger == "reply")
            {
                await wire.WriteAsync(5, 0, 1, [.. new byte[8], .. I32(42)]);
                Check(await reply!.WaitAsync(ct) == 42, "An early reply waited for upload cleanup.");
            }
            else if (trigger != "deadline")
            {
                if (trigger == "caller") await caller.CancelAsync();
                else Check(!await drain.DrainAsync(TimeSpan.Zero, ct), "Grace expiry reported a completed upload.");
                await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                    error => !ct.IsCancellationRequested && (trigger != "caller" || error.CancellationToken == caller.Token));
                (await wire.ReadAsync(6, 0, 1)).End([]);
            }

            await first.Task.WaitAsync(ct);
            Check(!last.Task.IsCompleted && callbacks == 0 && producers == 0, "Missed the callback barrier.");
            resumeProducer.SetResult();
            // Drained proves the producer and all its writes have returned.
            // Neither the protocol nor peer disposal waits on application code.
            (await wire.ReadAsync(11, 1, 0)).End([]);
            await wire.WriteAsync(11, 0, 0, []);
            await peer.Completion.WaitAsync(ct);
            await peer.DisposeAsync().AsTask().WaitAsync(ct);
            while (target.Statistics.DrainedSessions == 0) await Task.Delay(1, ct);
            Check(producers == 1 && callbacks == 0 && !last.Task.IsCompleted &&
                drain is { RemainingCalls: 1, RemainingStreams: 1, ReferencesReleased: false } &&
                !drain.WhenReleased.IsCompleted, "The target released a running cancellation callback.");
            resumeFirst.Set();
            await last.Task.WaitAsync(ct);
            Check(callbacks == 1 && !await drain.DrainAsync(TimeSpan.Zero, ct) &&
                drain is { RemainingCalls: 1, RemainingStreams: 1, ReferencesReleased: false } &&
                !drain.WhenReleased.IsCompleted, "The queued callback lost its lease after the first callback failed.");
            resumeLast.Set();
            await drain.WaitAsync(ct);
            Check(callbacks == 2 && producers == 1 && caller.IsCancellationRequested == (trigger == "caller") &&
                drain is { RemainingCalls: 0, RemainingStreams: 0, ReferencesReleased: true },
                "The callback tail changed the caller's token or did not release exactly once.");
        }
        finally
        {
            resumeProducer.TrySetResult();
            resumeFirst.Set();
            resumeLast.Set();
        }

        async Task<PeerSession> ReadyAsync()
        {
            await target.WaitForReadyAsync(Timeout.InfiniteTimeSpan, ct);
            return node.Peers.Sessions.Single();
        }
    }
}
