using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task ListenerDeclinesPendingApprovalWhileForwardOneWayDelaysGoAway(bool clientLed)
    {
        var notifications = new IntegrationBehaviorTests.HeldPeerNotifications();
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualTimeProvider();
        return WithNStudyCoordinationPeersAsync("tcp", VersionCoordinationPolicy.Manual, twoPeers: false, Run,
            configureClient: builder => builder.UseTimeProvider(clock)
                .UseHeartbeat(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60))
                .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()),
            configureServer: builder => builder.AddService<IWirePeerProbe>(notifications)
                .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService { ContinueSlowRange = tail.Task })
                .OnPeerConnected(peer => { ready.TrySetResult(peer); }));

        async Task Run(NStudyCoordinationFixture fixture, NStudyTrace trace, CancellationToken ct)
        {
            var (server, _, original, replacement, _, _, first, _, _) = fixture;
            var (client, session, physical, binding, _, _, _) = first;
            var peer = await ready.Task.WaitAsync(ct);
            var vote = new NStudyManualDecision();
            var initiator = clientLed ? WireVersionInitiator.Client : WireVersionInitiator.Server;
            var approvals = 0;
            await using var stream = client.GetProxy<IConnectionBehaviorService>()
                .SlowRangeAsync(2, 0, ct).GetAsyncEnumerator(ct);
            try
            {
                Ensure(await stream.MoveNextAsync() && stream.Current == 0, "admit an independent long stream");
                await client.GetProxy<IWirePeerProbe>().NotifyAsync(0).AsTask().WaitAsync(ct);
                await notifications.Entered[0].Task.WaitAsync(ct);
                var join = client.NegotiateVersionReplacementAsync(initiator, (_, _) =>
                {
                    Interlocked.Increment(ref approvals);
                    return ValueTask.FromResult(true);
                }, ct);
                var stage = server.StageVersionReplacementAsync(physical, original, replacement, binding.Contract,
                    initiator, vote.DecideAsync, TimeSpan.FromSeconds(15), ct);
                await vote.Seen.WaitAsync(ct);
                var drain = peer.InitiateGoAwayAsync(cancellationToken: ct).AsTask();
                await WaitForNStudyAsync(() => physical.Session.IsDraining, ct);
                vote.Approve();
                Ensure(await join.WaitAsync(ct) is null && !(await stage.WaitAsync(ct)).Replacement.Succeeded,
                    "a retiring listener settles the enrolled vote before either endpoint times out");
                clock.Advance(VersionApprovalScheduler.ControlTimeout + TimeSpan.FromMilliseconds(1));
                Ensure(!drain.IsCompleted && session.CanAcceptCalls && !session.PeerTransport!.GoAwayReceived.IsCompleted &&
                    Volatile.Read(ref approvals) == 0 && server.ReadVersionTarget(original, binding.Contract) == binding.Target,
                    "the original physical session and generation outlive the control deadline without a new approval");
                notifications.Release[0].TrySetResult();
                await drain.WaitAsync(ct);
                await session.PeerTransport!.GoAwayReceived.WaitAsync(ct);
                tail.TrySetResult();
                Ensure(await stream.MoveNextAsync() && stream.Current == 1 && !await stream.MoveNextAsync() &&
                    Volatile.Read(ref notifications.Finished) == 1, "the original stream and OneWay both finish");
            }
            finally
            {
                vote.Approve();
                notifications.Release[0].TrySetResult();
                tail.TrySetResult();
            }
        }
    }
}
