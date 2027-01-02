using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class ParentProbe : IPeerDeadlineCallback
    {
        internal SharpLinkCallContextValue Last;
        internal int Calls;

        public ValueTask<long> UnaryAsync(SharpLinkParentDeadline parent = default, SharpLinkCallContextValue call = default)
        {
            Check(parent.Equals(default(SharpLinkParentDeadline)), "The parent control crossed the wire.");
            Last = call;
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult(call.Deadline.GetRemaining(call.Clock!).Ticks);
        }

        public async IAsyncEnumerable<long> StreamAsync(SharpLinkParentDeadline parent = default,
            SharpLinkCallContextValue call = default)
        {
            yield return await UnaryAsync(parent, call);
        }
    }

    [Test]
    [Arguments("same")]
    [Arguments("sibling")]
    [Arguments("tenant")]
    [Arguments("subject")]
    [Arguments("broader")]
    [Arguments("narrower")]
    [Arguments("expired")]
    [Arguments("anonymous-same")]
    [Arguments("anonymous-other")]
    [Arguments("pool")]
    public async Task ExplicitParentBudgetFollowsOnlyTheOriginalOrEquivalentPeer(string scenario)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var pipe = "n5-parent-" + Guid.NewGuid().ToString("N");
        var source = new SharpLinkAuthenticationContext("worker", "east", ["read", "write"],
            expiresAt: scenario == "expired" ? clock.GetUtcNow().AddSeconds(1) : null);
        var other = new SharpLinkAuthenticationContext(scenario == "subject" ? "Worker" : "worker",
            scenario == "tenant" ? "west" : "east", scenario switch
            {
                "broader" => ["read", "write", "admin"],
                "narrower" or "pool" => ["read"],
                _ => ["write", "read"]
            });
        var builder = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .ListenPipe("a", pipe + "a").ListenPipe("b", pipe + "b");
        if (scenario.StartsWith("anonymous", StringComparison.Ordinal)) builder.AllowAnonymous("a", "b");
        else
        {
            builder.Authenticate("a", SharpLinkAuthenticator.CreateServer((_, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(source))));
            builder.Authenticate("b", SharpLinkAuthenticator.CreateServer((_, _) =>
                ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(other))));
        }

        await using var hub = builder.Build();
        await using var caller = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .DialPipe("a", pipe + "a").DialPipe("b", pipe + "b").AllowAnonymous("a", "b").Build();
        var ingress = new ParentProbe();
        var callback = new ParentProbe();
        await using var parentService = await hub.CreateServiceAsync<IPeerDeadlineCallback>(ingress, Expose.On("a"), ct);
        await using var childService = await caller.CreateServiceAsync<IPeerDeadlineCallback>(callback, Expose.On("a", "b"), ct);
        await Task.WhenAll(hub.StartAsync(ct), caller.StartAsync(ct));
        var a = await caller.OpenSessionAsync("a", ct);
        var b = await caller.OpenSessionAsync("b", ct);
        while (hub.Peers.Sessions.Count < 2) await Task.Delay(1, ct);
        var first = hub.Peers.Sessions.Single(s => s.EndpointName == "a");
        var second = hub.Peers.Sessions.Single(s => s.EndpointName == "b");
        var same = scenario is "same" or "anonymous-same";
        var parentProxy = a.CreateProxy<IPeerDeadlineCallback>(new()
        {
            Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("tag", "parent-only"))
        });
        var initial = TimeSpan.FromSeconds(5);
        var seed = new SharpLinkParentDeadline(RpcDeadline.Create(initial, clock), clock);
        // Exercise the value-only and snapshot-backed generated entries.
        if (scenario is "sibling" or "broader")
        {
            await using var input = parentProxy.Service.StreamAsync(seed).GetAsyncEnumerator(ct);
            Check(await input.MoveNextAsync() && input.Current == initial.Ticks && !await input.MoveNextAsync(),
                "The parent stream did not retain its budget.");
        }
        else Check(await parentProxy.Service.UnaryAsync(seed).AsTask().WaitAsync(ct) == initial.Ticks, "Wrong parent budget.");
        var parent = ingress.Last.ParentDeadline;
        var fixedProxy = (same ? first : second).CreateProxy<IPeerDeadlineCallback>();
        // Prime one fixed grant before the identity changes. Other cases use
        // on-demand binding, including two grants in a mixed identity pool.
        if (scenario is "tenant" or "expired" or "pool") await fixedProxy.PrepareAsync(initial, ct);
        clock.AdvanceWithoutRunningTimers(TimeSpan.FromSeconds(1));
        var remaining = TimeSpan.FromSeconds(4).Ticks;
        if (scenario == "pool")
        {
            await first.CreateProxy<IPeerDeadlineCallback>().PrepareAsync(initial, ct);
            var pool = hub.Peers.GetEndpoint("worker", "east", "read").CreateProxy<IPeerDeadlineCallback>(
                new() { RequireExplicitPreparation = true, BalancePreparedEndpoints = true });
            await pool.PrepareAsync(initial, ct);
            for (int i = 0; i < 4; i++)
                Check(await pool.Service.UnaryAsync(parent).AsTask().WaitAsync(ct) == remaining &&
                    callback.Last.SessionId == a.SessionId, "A pooled child used a different authorization scope.");
        }
        else if (same || scenario == "sibling")
        {
            Check(await fixedProxy.Service.UnaryAsync(parent).AsTask().WaitAsync(ct) == remaining,
                "An allowed child received a renewed deadline.");
            await using var reader = fixedProxy.Service.StreamAsync(parent).GetAsyncEnumerator(ct);
            Check(await reader.MoveNextAsync() && reader.Current == remaining && !await reader.MoveNextAsync(),
                "An allowed child stream lost the parent budget.");
            Check(callback.Last.SessionId == (same ? a : b).SessionId && callback.Last.Metadata == null &&
                callback.Last.Authentication == null && callback.Calls == 2, "The child inherited parent request facts.");
        }
        else
        {
            var code = scenario == "expired" ? SharpLinkErrorCode.AuthenticationExpired : SharpLinkErrorCode.AuthorizationDenied;
            await ExpectAsync<SharpLinkException>(() => fixedProxy.Service.UnaryAsync(parent).AsTask().WaitAsync(ct),
                error => error.Code == code);
            await using var reader = fixedProxy.Service.StreamAsync(parent).GetAsyncEnumerator(ct);
            await ExpectAsync<SharpLinkException>(() => reader.MoveNextAsync().AsTask().WaitAsync(ct), error => error.Code == code);
            Check(callback.Calls == 0, "A rejected child reached business code.");
            Check(await fixedProxy.Service.UnaryAsync().AsTask().WaitAsync(ct) == TimeSpan.FromSeconds(30).Ticks &&
                callback.Calls == 1, "The independent authorized call lost its own budget.");
        }
    }
}
