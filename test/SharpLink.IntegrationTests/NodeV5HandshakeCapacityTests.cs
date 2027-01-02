using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class RejectedHandshake(bool failCleanup) : ITransportConnection, ITransportSecurityHandshake
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Reject = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly IOException Rejection = new("Handshake failed.");
        internal readonly IOException Cleanup = new("Transport cleanup failed.");
        internal int Disposals;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public PipeReader Input => throw new InvalidOperationException("Read before authentication.");
        public PipeWriter Output => throw new InvalidOperationException("Write before authentication.");
        public EndPoint? LocalEndPoint => null;
        public EndPoint? RemoteEndPoint => null;

        public async ValueTask AuthenticateAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Reject.Task.WaitAsync(cancellationToken);
            throw Rejection;
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            Closing.TrySetResult();
            await Release.Task;
            if (failCleanup) throw Cleanup;
        }
    }

    [Test]
    [Arguments("accept", 1)]
    [Arguments("accept", 2)]
    [Arguments("open", 1)]
    [Arguments("open", 2)]
    [Arguments("shared", 1)]
    [Arguments("shared", 2)]
    [Arguments("target", 1)]
    [Arguments("target", 2)]
    public async Task RejectedHandshakeReleasesOnlyItsHandshakePermitUntilTransportCleanup(string path, int sessions)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-discarding-" + Guid.NewGuid().ToString("N");
        var failed = new RejectedHandshake(failCleanup: sessions == 1);
        var builder = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxHandshakes = 1, MaxSessions = sessions })
            .DialPipe("healthy", pipe).Dial("probe", () => new RollbackDialer(() => default));
        if (path == "accept")
            builder.Listen("bad", _ => ValueTask.FromResult<IServerTransportListener>(new SingleConnectionListener(failed)));
        else builder.Dial("bad", () => new SingleConnectionClientFactory(failed));
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var node = builder.AllowAnonymous("bad", "healthy", "probe").Build();
        await Task.WhenAll(server.StartAsync(ct), node.StartAsync(ct));
        Task<PeerSession>? opening = path switch
        {
            "shared" => node.ConnectAsync("bad", ct),
            "open" => node.OpenSessionAsync("bad", ct),
            _ => null
        };
        var target = path == "target" ? await node.CreateTargetAsync("pool", new(["bad"]), ct) : null;
        Task? disposal = null;
        try
        {
            await failed.Entered.Task.WaitAsync(ct);
            await RefuseAsync();
            Check(node.AdmissionRejections is { Handshake: 1, Session: 0 } &&
                (target == null || target.Statistics.ActiveDials == 1), "An unfinished handshake lost its permit.");

            failed.Reject.SetResult();
            await failed.Closing.Task.WaitAsync(ct);
            Check(target == null || target.Statistics is { ActiveDials: 0, PeakConcurrentDials: 1 },
                "A rejected dial was still negotiating during disposal.");
            await using (var live = sessions == 2 ? await node.OpenSessionAsync("healthy", ct) : null)
            {
                Check(node.RegisteredSessionCount == sessions - 1 && (live == null || live.IsActive),
                    "A rejected transport was published or blocked an independent handshake.");
                await RefuseAsync();
                Check(node.AdmissionRejections is { Handshake: 1, Session: 1 },
                    "A connection in cleanup must consume only physical capacity.");
            }
            if (opening == null)
            {
                // Listener and supervised workers are owned by the node. A zero
                // grace period may end observation but cannot skip physical cleanup.
                await node.StopAsync(TimeSpan.Zero, ct);
                disposal = node.DisposeAsync().AsTask();
                Check(!disposal.IsCompleted, "Node disposal detached a rejected connection.");
            }
        }
        finally
        {
            failed.Reject.TrySetResult();
            failed.Release.TrySetResult();
            if (opening != null)
                await ExpectAsync<IOException>(() => opening.WaitAsync(ct),
                    e => ReferenceEquals(e, sessions == 1 ? failed.Cleanup : failed.Rejection));
            if (disposal != null) await disposal.WaitAsync(ct);
        }
        if (opening != null)
        {
            await using var recovered = await node.OpenSessionAsync("healthy", ct);
            Check(recovered.IsActive, "Transport disposal left a connection charged.");
        }
        Check(failed.Disposals == 1 && node.RegisteredSessionCount == 0, "A transport was leaked or disposed twice.");

        Task RefuseAsync() => ExpectAsync<SharpLinkException>(() => node.OpenSessionAsync("probe", ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PublishedSessionCountsOnceWhileHandshakeTimerDisposalIsBlocked(bool incoming)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var resume = new ManualResetEventSlim();
        var clock = new TargetReceiptClock(resume, ct);
        var wire = new RecoveryWire();
        var listener = SharpLinkNode.CreateBuilder().Listen("in", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .AllowAnonymous("in").OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; });
        var dialer = SharpLinkNode.CreateBuilder().Dial("out", () => new RecoveryDialer(wire)).AllowAnonymous("out");
        (incoming ? listener : dialer).ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("probe", () => new RollbackDialer(() => default)).AllowAnonymous("probe")
            .UseLimits(new() { MaxHandshakes = 1, MaxSessions = 2 });
        await using var server = listener.Build();
        await using var client = dialer.Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var node = incoming ? server : client;
        var first = client.OpenSessionAsync("out", ct);
        try
        {
            await clock.Entered.Task.WaitAsync(ct);
            Check(node.RegisteredSessionCount == 1, "The first session was not published before timer cleanup.");
            await using var second = await client.OpenSessionAsync("out", ct);
            await wire.Accepted.Reader.ReadAsync(ct);
            await wire.Accepted.Reader.ReadAsync(ct);
            Check(node.RegisteredSessionCount == 2 && second.IsActive, "Publication did not release the handshake slot.");
            await ExpectAsync<SharpLinkException>(() => node.OpenSessionAsync("probe", ct),
                e => e.Code == SharpLinkErrorCode.ResourceExhausted);
            Check(node.AdmissionRejections is { Handshake: 0, Session: 1 }, "A published session was charged twice.");
        }
        finally
        {
            resume.Set();
            await using var original = await first.WaitAsync(ct);
        }
    }
}
