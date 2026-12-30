namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DialerRequestsRequireOddIdsEvenWithoutPeerNegotiation(bool counted, bool listenerOffersPeer)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var service = new ParityProbe();
        var listener = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback)
            .AddService<IPeerParityProbe>(service);
        if (listenerOffersPeer)
            listener.EnablePeerRpc();
        var port = ((IPEndPoint)listener.Transport!.LocalEndPoint!).Port;
        await using var server = listener.Build();
        await server.StartAsync(ct);
        await using var client = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .UseRequestTimeout().RequireContract<IPeerParityProbe>().Build();
        await client.ConnectAsync(ct);
        var session = GetSingleCreditTestSession((SharpLinkClient)client);
        Ensure((session.NegotiatedCapabilities & ProtocolV2Capabilities.PeerBidirectionalRpc) == 0,
            "This connection must stay unidirectional.");

        var proxy = client.GetProxy<IPeerParityProbe>();
        if (counted)
            await proxy.UploadAsync(Input());
        else
            Ensure(await proxy.ReadAsync() == 1, "ordinary dialer request");
        await service.Started.Task.WaitAsync(ct);

        // The bad frame has the same registered method and body as a legal request.
        // A missing route or an invalid stream prefix would mask a parity failure.
        var load = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IPeerParityProbe).Assembly, out var manifest);
        Ensure(load.Succeeded, "parity probe manifest");
        var contract = manifest!.Contracts.Single(item => item.ContractType == typeof(IPeerParityProbe));
        var method = contract.Methods.Single(item => item.Name ==
            (counted ? nameof(IPeerParityProbe.UploadAsync) : nameof(IPeerParityProbe.ReadAsync)));
        var route = session.CapturePreparedRoute(contract.ContractId).GetRouteId(method.MethodId);
        var packet = session.RentFrameWriter();
        using (packet.BeginPacketScope(counted ? ContractBindingWire.OneWayInputRequest : ProtocolV2FrameType.Request,
                   counted ? ProtocolV2FrameFlags.OneWay : ProtocolV2FrameFlags.HasReturn, 42))
        {
            if (counted)
            {
                packet.GetSpan(1)[0] = 1;
                packet.Advance(1);
            }
            BinaryPrimitives.WriteUInt64LittleEndian(packet.GetSpan(sizeof(ulong)), route.RawValue);
            packet.Advance(sizeof(ulong));
        }
        await session.SendPacketAndFlushAsync(packet, ct);
        while (session.IsConnected)
            await Task.Delay(1, ct);
        Ensure(Volatile.Read(ref service.Entries) == 1, "An even request reached the service.");

        static async IAsyncEnumerable<int> Input()
        {
            await Task.Yield();
            yield return 42;
        }
    }

    private sealed class ParityProbe : IPeerParityProbe
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Entries;

        public ValueTask<int> ReadAsync()
        {
            Interlocked.Increment(ref Entries);
            Started.TrySetResult();
            return ValueTask.FromResult(1);
        }

        public async ValueTask UploadAsync(IAsyncEnumerable<int> values)
        {
            Interlocked.Increment(ref Entries);
            await foreach (var value in values)
                Ensure(value == 42, "counted dialer input");
            Started.TrySetResult();
        }
    }
}

[RpcContract]
public interface IPeerParityProbe : IService
{
    [NonCancellable]
    ValueTask<int> ReadAsync();
    [Oneway, NonCancellable]
    ValueTask UploadAsync(IAsyncEnumerable<int> values);
}
