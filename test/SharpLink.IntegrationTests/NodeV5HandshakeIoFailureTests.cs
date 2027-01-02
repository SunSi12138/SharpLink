using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // Hold only the continuation of the operation cancelled by the failed
    // exchange. The failing operation and the remote peer use normal schedulers.
    private sealed class BindCancellationScheduler : PipeScheduler
    {
        internal volatile bool Hold;
        internal readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Schedule(Action<object?> action, object? state)
        {
            if (!Hold)
            {
                PipeScheduler.ThreadPool.Schedule(action, state);
                return;
            }
            Release.Task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => action(state));
            Paused.TrySetResult();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FailedBindReleasesHandshakeBeforeCancelledIoDrains(bool readFails)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var gate = new BindCancellationScheduler();
        var input = new Pipe(new PipeOptions(readerScheduler: readFails ? null : gate,
            pauseWriterThreshold: 1, resumeWriterThreshold: 1, useSynchronizationContext: false));
        var output = new Pipe(new PipeOptions(writerScheduler: readFails ? gate : null,
            pauseWriterThreshold: 1, resumeWriterThreshold: 1, useSynchronizationContext: false));
        var transport = new RejectionTransport(input, output, failCleanup: false);
        await using var remote = new DrainPipe(output, input);
        var wire = new WirePeer(remote, ct);
        var pipe = "n5-bind-failure-" + Guid.NewGuid().ToString("N");
        var limits = new NodeLimits { MaxHandshakes = 1, MaxSessions = 2 };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(limits)
            .Dial("wire", () => new SingleConnectionClientFactory(transport)).RequireContract<INodeV5Counter>("wire")
            .DialPipe("healthy", pipe).AllowAnonymous("wire", "healthy").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));

        var pool = new TargetPool(limits);
        var opening = node.OpenSessionAsync("wire", pool, ct);
        IOException failure = readFails ? new EndOfStreamException("Bind reply ended.") : new IOException("Bind flush failed.");
        try
        {
            byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
            (await wire.ReadAsync(0, 0, 0)).End(hello);
            await wire.WriteAsync(1, 0, 0, hello);

            // Leave the Bind unconsumed so its flush cannot finish. The one-byte
            // reply cannot flush until the concurrent read consumes that fragment.
            var held = await output.Reader.ReadAsync(ct);
            try { Check(held.Buffer.Slice(1, 1).FirstSpan[0] == (byte)PeerOp.Bind, "Expected a required Bind."); }
            finally { output.Reader.AdvanceTo(held.Buffer.Start); }
            await input.Writer.WriteAsync(new byte[] { 0x8B }, ct);
            await RefuseAsync();
            Check(pool.Statistics.ActiveDials == 1 && node.AdmissionRejections is { Handshake: 1, Session: 0 },
                "The unfinished Bind lost its handshake permit.");

            gate.Hold = true;
            if (readFails) await input.Writer.CompleteAsync(failure);
            else await output.Reader.CompleteAsync(failure);
            await gate.Paused.Task.WaitAsync(ct);
            Check(pool.Statistics is { ActiveDials: 0, PeakConcurrentDials: 1 },
                "The failed Bind still counts as dialing while cancelled I/O drains.");
            await using var live = await node.OpenSessionAsync("healthy", ct);
            await RefuseAsync();
            Check(live.IsActive && node.RegisteredSessionCount == 1 && !transport.Closing.Task.IsCompleted &&
                node.AdmissionRejections is { Handshake: 1, Session: 1 },
                "The failed exchange must retain exactly one physical connection until cleanup.");
        }
        finally
        {
            gate.Release.TrySetResult();
            transport.Release.TrySetResult();
            if (gate.Paused.Task.IsCompleted)
                await ExpectAsync<IOException>(() => opening.WaitAsync(ct), e => ReferenceEquals(e, failure));
        }

        await using var first = await node.OpenSessionAsync("healthy", ct);
        await using var second = await node.OpenSessionAsync("healthy", ct);
        await RefuseAsync();
        Check(first.IsActive && second.IsActive && transport.Disposals == 1 && pool.Statistics.ActiveDials == 0 &&
            node.AdmissionRejections is { Handshake: 1, Session: 2 },
            "Cleanup leaked physical capacity or returned a dial twice.");

        Task RefuseAsync() => ExpectAsync<SharpLinkException>(() => node.OpenSessionAsync("healthy", ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
    }
}
