using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisconnectBeforeDispatchPreservesTheFirstInboundOutcome(bool cancelFirst)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(new ManualTimeProvider()))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        var activations = 0;
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(_ =>
        {
            Interlocked.Increment(ref activations);
            return new Counter(1);
        }, RpcLifetime.Call, Expose.On("wire"), ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        await BindInboundAsync(wire, node.ResolveContract(typeof(INodeV5Counter)).Contract, nameof(INodeV5Counter.Add));

        var source = NodeTelemetry.ActivitySource;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var stops = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                if (activity.Kind != ActivityKind.Server) return;
                started.TrySetResult();
                resume.Wait(ct);
            },
            ActivityStopped = stops.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        using var metrics = new InboundMeasurements();
        var leases = new ConcurrentQueue<long>();
        using var meter = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == "SharpLink" && instrument.Name == "rpc.active.leases")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((_, delta, _, _) => leases.Enqueue(delta));
        meter.Start();
        try
        {
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(41)]);
            await started.Task.WaitAsync(ct);
            if (cancelFirst) await wire.WriteAsync(6, 1, 1, []);
            await remote.Output.CompleteAsync();
            // The session fails the incoming calls and disposes the transport
            // before joining the dispatch. The blocked observer cannot delay EOF.
            var eof = await remote.Input.ReadAsync(ct);
            var closed = eof.IsCompleted && eof.Buffer.IsEmpty;
            remote.Input.AdvanceTo(eof.Buffer.End);
            Check(closed && node.AdmissionSnapshot.Active == 1 &&
                !peer.Completion.IsCompleted, "The disconnect released the admitted invocation or wrote a reply.");
        }
        finally { resume.Set(); }
        await peer.Completion.WaitAsync(ct);
        var expected = cancelFirst ? "cancelled" : "unavailable";
        metrics.Verify($"Unary/{expected}");
        Check(stops.Count == 1 && stops.Single() is { Kind: ActivityKind.Server, Status: ActivityStatusCode.Error } span &&
            Equals(span.GetTagItem("rpc.outcome"), expected), "The activity lost the first terminal cause.");
        Check(activations == 0 && leases.SequenceEqual([1L, -1L]) && metrics.Active == 0 && node.AdmissionSnapshot.Active == 0,
            "Disconnect started application code or lost a physical lease.");
    }
}
