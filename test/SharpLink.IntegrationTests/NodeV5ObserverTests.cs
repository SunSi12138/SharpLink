using System.Diagnostics.Metrics;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [NotInParallel]
    public async Task GatewayIdentityChurnKeepsLeaseAndAdmissionDimensionsBounded()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        await using var service = await node.CreateServiceAsync<IJsonGateway>(new JsonGateway(), Expose.On("api"), ct);
        await node.StartAsync(ct);
        await node.UpdateAdmissionAsync(new(1, 1, 1, 1, MaxActiveIdentities: 1), cancellationToken: ct);
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(service, "api");
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, owner) =>
        {
            if (instrument.Meter.Name == "SharpLink" && instrument.Name is "rpc.active.leases" or "rpc.queue.duration")
                owner.EnableMeasurementEvents(instrument);
        };
        long acquired = 0, returned = 0, admitted = 0, unexpected = 0;
        listener.SetMeasurementEventCallback<long>((_, delta, tags, _) =>
        {
            if (!tags.IsEmpty) Interlocked.Increment(ref unexpected);
            if (delta == 1) Interlocked.Increment(ref acquired);
            else if (delta == -1) Interlocked.Increment(ref returned);
            else Interlocked.Increment(ref unexpected);
        });
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            if (tags.Length != 1 || tags[0].Key != "rpc.stage" || tags[0].Value is not "admission" || value < 0)
                Interlocked.Increment(ref unexpected);
            Interlocked.Increment(ref admitted);
        });
        listener.Start();
        const int count = 20_000;
        var bytes = """{"jsonrpc":"2.0","id":3,"method":"IJsonGateway.AddAsync","params":[41,1]}"""u8.ToArray();
        for (int i = 0; i < count; i++)
        {
            var session = new JsonRpcBridgeDispatcher.Session(gateway, $"connection-{i}",
                new SharpLinkAuthenticationContext($"user-{i}", $"tenant-{i}"));
            using var document = JsonDocument.Parse((await session.DispatchAsync(bytes, ct))!);
            Check(document.RootElement.GetProperty("result").GetInt32() == 42, "Gateway operation failed.");
        }
        Check(acquired == count && returned == count && admitted == count && unexpected == 0,
            $"Invalid dimensions or totals, +{acquired}, -{returned}, waits {admitted}, unexpected {unexpected}.");
        Check(node.AdmissionSnapshot is { Active: 0, Queued: 0, IdentityPartitions: 0 } &&
            node.AdmissionRejections == default, "Identity churn retained or rejected a partition.");
    }
}
