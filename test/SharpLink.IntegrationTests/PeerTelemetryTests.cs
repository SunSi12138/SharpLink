using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace SharpLink.IntegrationTests;

[NotInParallel]
public sealed class PeerTelemetryTests
{
    [Test]
    public async Task RpcSideTracksTheInvocationAndTransportRoleTracksThePhysicalEndpoint()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IConnectionBehaviorService>(new ConnectionBehaviorService())
            .OnPeerConnected(peer => { ready.TrySetResult(peer); });
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().AddService<IConnectionBehaviorService>(new ConnectionBehaviorService()).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var contractId = client.GetLocalContract<IConnectionBehaviorService>().ContractId;

        var spans = new ConcurrentQueue<Activity>();
        using var observer = new ActivityListener
        {
            ShouldListenTo = static source => source.Name is "SharpLink.Client" or "SharpLink.Server",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "sharplink.rpc" &&
                    activity.GetTagItem("rpc.sharplink.contract_id") is long id && id == contractId)
                    spans.Enqueue(activity);
            }
        };
        ActivitySource.AddActivityListener(observer);

        var measurements = new ConcurrentQueue<string?>();
        using var meter = new MeterListener();
        meter.InstrumentPublished = static (instrument, owner) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name == "sharplink.calls.started")
                owner.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? side = null;
            long? contract = null;
            foreach (var pair in tags)
            {
                if (pair.Key == "rpc.side")
                    side = pair.Value as string;
                if (pair.Key == "rpc.sharplink.contract_id" && pair.Value is long id)
                    contract = id;
            }
            if (contract == contractId)
                measurements.Enqueue(side);
        });
        meter.Start();

        await ExerciseAsync(client.GetProxy<IConnectionBehaviorService>());
        await ExerciseAsync(peer.GetProxy<IConnectionBehaviorService>());
        while (spans.Count < 8)
            await Task.Delay(1, ct);
        if (measurements.Count != 8 || measurements.Count(side => side == "client") != 4 ||
            measurements.Count(side => side == "server") != 4)
            throw new InvalidOperationException("Meter sides must reflect callers and handlers in both directions.");

        foreach (var kind in new[] { nameof(RpcMethodKind.Unary), nameof(RpcMethodKind.ServerStreaming) })
            foreach (var role in new[] { "dialer", "listener" })
                foreach (var side in new[] { "client", "server" })
                {
                    var span = spans.Single(activity =>
                        Equals(activity.GetTagItem("rpc.sharplink.method_kind"), kind) &&
                        Equals(activity.GetTagItem("rpc.sharplink.transport_role"), role) &&
                        Equals(activity.GetTagItem("rpc.side"), side));
                    if (span.Kind != (side == "client" ? ActivityKind.Client : ActivityKind.Server))
                        throw new InvalidOperationException("The trace kind must follow the RPC role.");
                    if (side == "server" && (span.GetTagItem("rpc.sharplink.request_id") is not long requestId ||
                        (requestId & 1) != (role == "listener" ? 1 : 0)))
                        throw new InvalidOperationException("Physical RPC direction does not match request ID parity.");
                }

        async Task ExerciseAsync(IConnectionBehaviorService endpoint)
        {
            if (await endpoint.PingAsync(41).AsTask().WaitAsync(ct) != 42)
                throw new InvalidOperationException("Wrong Unary response.");
            var count = 0;
            await foreach (var item in endpoint.SlowRangeAsync(2, 1, ct))
                if (item != count++)
                    throw new InvalidOperationException("Wrong stream order.");
            if (count != 2)
                throw new InvalidOperationException("Incomplete stream.");
        }
    }
}
