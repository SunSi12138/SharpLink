using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;

namespace SharpLink.IntegrationTests;

[RpcContract, SharpLinkDiscoverable]
public interface IJsonQuotaProbe : IService
{
    ValueTask<int> Hold(int id, CancellationToken cancellationToken);
}

public sealed partial class NodeV5Tests
{
    private sealed class QuotaProbe : IJsonQuotaProbe
    {
        internal readonly TaskCompletionSource[] Resume = Enumerable.Range(0, 15)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        internal readonly TaskCompletionSource[] Started = Enumerable.Range(0, 15)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        internal int Peak, Active;

        public async ValueTask<int> Hold(int id, CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref Active);
            lock (Resume) Peak = Math.Max(Peak, active);
            try
            {
                Started[id].SetResult();
                await Resume[id].Task.WaitAsync(cancellationToken);
                return id;
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }

    [Test]
    public async Task HandshakeAndConnectionLimitsHaveIndependentRejectionCounts()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var dial = new FrozenTargetDialer();
        var pipe = "n5-transport-limit-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().Dial("frozen", () => dial).DialPipe("api", pipe)
            .AllowAnonymous("api", "frozen").UseLimits(new() { MaxHandshakes = 1, MaxSessions = 1 }).Build();
        await Task.WhenAll(client.StartAsync(ct), server.StartAsync(ct));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = client.OpenSessionAsync("frozen", stop.Token);
        try
        {
            await dial.Started.Task.WaitAsync(ct);
            await RefuseAsync();
            Check(client.AdmissionRejections is { Handshake: 1, Session: 0 }, "Handshake refusal was misclassified.");
        }
        finally
        {
            dial.Return.TrySetResult();
            await stop.CancelAsync();
        }
        await ExpectAsync<OperationCanceledException>(() => pending, _ => !ct.IsCancellationRequested);
        await using var live = await client.OpenSessionAsync("api", ct);
        await RefuseAsync();
        Check(client.AdmissionRejections is { Handshake: 1, Session: 1 } && live.IsActive,
            "Full session pool was misclassified or disturbed the established session.");

        Task RefuseAsync() => ExpectAsync<SharpLinkException>(() => client.OpenSessionAsync("api", ct),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
    }

    [Test]
    public async Task NativeAndJsonShareEightPermitsAndRespectLiveTighteningToThree()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = "n5-shared-cap-" + Guid.NewGuid().ToString("N");
        var service = new QuotaProbe();
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).Gateway("json")
            .AllowAnonymous("api", "json").Build();
        await using var registration = await server.CreateServiceAsync<IJsonQuotaProbe>(service, Expose.On("api", "json"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("api", pipe).AllowAnonymous("api").Build();
        await Task.WhenAll(client.StartAsync(ct), server.StartAsync(ct));
        await using var gateway = new JsonRpcBridgeDispatcher();
        gateway.RegisterService(registration, "json");
        var proxy = (await client.OpenSessionAsync("api", ct)).GetProxy<IJsonQuotaProbe>();
        var policy = new NodeAdmissionPolicy(8, 16, 16, 16, 4);
        await server.UpdateAdmissionAsync(policy, cancellationToken: ct);
        try
        {
            var calls = Enumerable.Range(0, 12).Select(i => i % 2 == 0 ? proxy.Hold(i, ct).AsTask() : CallGatewayAsync(i)).ToArray();
            await WaitAsync(8, 4, 8);
            Check(service.Peak == 8 && service.Active == 8, "Joint admission did not saturate at eight.");
            await RejectAsync();
            Check(server.AdmissionRejections.Queue == 1 && !service.Started[14].Task.IsCompleted,
                "A full queue was not distinguished from method contention.");
            await server.UpdateAdmissionAsync(policy with { MaxCalls = 3 }, cancellationToken: ct);
            var owners = Enumerable.Range(0, 12).Where(i => service.Started[i].Task.IsCompleted).ToArray();
            Check(owners.Length == 8 && calls.All(t => !t.IsCompleted), "Tightening evicted an existing execution.");
            for (int i = 0; i < 5; ++i) service.Resume[owners[i]].SetResult();
            await WaitAsync(3, 4, 8);
            service.Resume[owners[5]].SetResult();
            await WaitAsync(3, 3, 9);
            foreach (var source in service.Resume.Take(12)) source.TrySetResult();
            var results = await Task.WhenAll(calls).WaitAsync(ct);
            Check(results.SequenceEqual(Enumerable.Range(0, 12)), "A gateway or native request was lost or duplicated.");
            await WaitAsync(0, 0, 12);
            Check(service.Peak == 8 && service.Active == 0 && server.AdmissionSnapshot.IdentityPartitions == 0,
                "Shared quota or identity ownership was lost.");

            var held = proxy.Hold(12, ct).AsTask();
            await service.Started[12].Task.WaitAsync(ct);
            var unlimited = new NodeAdmissionPolicy(16, 16, 16, 16);
            foreach (var restriction in new[]
            {
                unlimited with { MaxCalls = 1 },
                unlimited with { MaxCallsPerContract = 1 },
                unlimited with { MaxCallsPerMethod = 1 },
                unlimited with { MaxCallsPerIdentity = 1 }
            })
            {
                await server.UpdateAdmissionAsync(restriction, cancellationToken: ct);
                await RejectAsync();
            }
            Check(server.AdmissionRejections is { Node: 1, Contract: 1, Method: 1, Identity: 1, Queue: 1, Rate: 0, Partition: 0 },
                "Rejected calls must increment only the first limiting resource across policy revisions.");
            await server.UpdateAdmissionAsync(unlimited with { MaxActiveIdentities = 1 }, cancellationToken: ct);
            var method = server.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single();
            await ExpectAsync<SharpLinkException>(async () =>
            {
                await using var extra = await registration.AcquireGatewayAsync("json", method.MethodId,
                    new("other", new SharpLinkAuthenticationContext("second-tenant-user")), ct);
            }, e => e.Code == SharpLinkErrorCode.ResourceExhausted);
            Check(server.AdmissionRejections is { Identity: 1, Partition: 1 }, "New partition pressure was counted as a per-user limit.");
            service.Resume[12].SetResult();
            Check(await held == 12 && !service.Started[14].Task.IsCompleted, "A rejected call reached the service.");
            await WaitAsync(0, 0, 13);
        }
        finally { foreach (var source in service.Resume) source.TrySetResult(); }

        Task RejectAsync() => ExpectAsync<SharpLinkException>(() => proxy.Hold(14, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);

        async Task WaitAsync(int active, int queued, int total)
        {
            while (true)
            {
                var observed = server.AdmissionSnapshot;
                if (observed.Active == active && observed.Queued == queued &&
                    service.Started.Count(t => t.Task.IsCompleted) == total) return;
                await Task.Delay(5, ct);
            }
        }

        async Task<int> CallGatewayAsync(int id)
        {
            var frame = $$"""{"jsonrpc":"2.0","id":{{id}},"method":"IJsonQuotaProbe.Hold","params":[{{id}}]}""";
            var reply = await gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(frame), ct);
            using var document = JsonDocument.Parse(reply!);
            Check(document.RootElement.GetProperty("id").GetInt32() == id, "Gateway response did not match the caller.");
            return document.RootElement.GetProperty("result").GetInt32();
        }
    }
}
