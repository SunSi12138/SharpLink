using System.Collections.Generic;

namespace SharpLink.IntegrationTests;

[RpcContract]
public interface INodeV5MapProbe : IService
{
    ValueTask<int> CountAsync(Dictionary<string, int[]> values, CancellationToken cancellationToken);
    [Oneway] ValueTask SendAsync(Dictionary<string, int[]> values, CancellationToken cancellationToken);
}

public sealed partial class NodeV5Tests
{
    private sealed class MapProbe : INodeV5MapProbe
    {
        internal int Calls;
        internal readonly TaskCompletionSource<int> Written = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<int> CountAsync(Dictionary<string, int[]> values, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return new(values.Count);
        }

        public ValueTask SendAsync(Dictionary<string, int[]> values, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Written.TrySetResult(values.Count);
            return default;
        }
    }

    [Test]
    public async Task GeneratedMapRejectsEqualKeysFromDifferentObjectsBeforeDispatch()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        string pipe = "n5-map-" + Guid.NewGuid().ToString("N");
        var service = new MapProbe();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var registration = await server.CreateServiceAsync<INodeV5MapProbe>(service, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("hub", ct);
        var proxy = session.GetProxy<INodeV5MapProbe>();
        var values = new Dictionary<string, int[]>(ReferenceEqualityComparer.Instance)
        {
            [new string('k', 1)] = [1],
            [new string('k', 1)] = [2]
        };
        Check(values.Count == 2, "The source comparer already merged the test keys.");
        await ExpectAsync<SharpLinkException>(() => proxy.CountAsync(values, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.InvalidArgument);
        await ExpectAsync<SharpLinkException>(() => proxy.SendAsync(values, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.InvalidArgument);
        Check(Volatile.Read(ref service.Calls) == 0, "An invalid map reached the application.");
        values.Clear();
        values.Add("k", [3]);
        values.Add("K", [4]);
        Check(await proxy.CountAsync(values, ct) == 2, "Case-distinct keys were treated as duplicates.");
        await proxy.SendAsync(values, ct);
        Check(await service.Written.Task.WaitAsync(ct) == 2 && service.Calls == 2 && session.IsActive,
            "A local map validation failure affected a later valid call.");
    }
}
