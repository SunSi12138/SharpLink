namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AFullIdentityCannotKeepAnIndependentCallerResampling(bool limited)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        var policy = new NodeAdmissionPolicy(4, 4, 4, 1, MaxCallsPerSecond: limited ? 8 : int.MaxValue,
            MaxActiveIdentities: 2);
        await node.UpdateAdmissionAsync(policy, cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var outer = new SharpLinkAuthenticationContext("alice");
        var inner = new SharpLinkAuthenticationContext("bob");

        // Failed samples cannot retain either of the two tracking slots.
        foreach (var subject in new[] { "failed", "faulted" })
        {
            var fault = new InvalidOperationException("clock");
            clock.OnTimestamp = () => throw fault;
            await ExpectAsync<InvalidOperationException>(() => UseAsync(new(subject), ct), e => e == fault);
        }

        // Only Bob's own quota is ever full. Bound the old retry loop by
        // cancelling Alice on her fourth sample, well before the rate limit.
        int samples = 0;
        clock.OnTimestamp = Compete;
        void Compete()
        {
            Check(UseAsync(inner, ct).IsCompletedSuccessfully, "The nested caller did not release its slot.");
            if (++samples == 4) cancel.Cancel();
            else clock.OnTimestamp = Compete;
        }
        try { await UseAsync(outer, cancel.Token); }
        finally { clock.OnTimestamp = null; }
        Check(samples == 1 && node.AdmissionSnapshot == default, "An independent identity forced another sample.");

        // Both calls count even when the original policy had no explicit rate limit.
        await node.UpdateAdmissionAsync(policy with { MaxCallsPerSecond = 3 }, cancellationToken: ct);
        await UseAsync(outer, ct);
        await ExpectAsync<SharpLinkException>(() => UseAsync(inner, ct),
            e => e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        Check(node.AdmissionRejections is { Rate: 1, Identity: 0 }, "The shared rate ledger lost a call.");

        // A single release also fits the fallback log. Three distinct releases
        // overflow that log if the two earlier failures leaked both samples.
        // At most four more calls are needed, including Alice, in this window.
        await node.UpdateAdmissionAsync(policy, cancellationToken: ct);
        bool retried = false;
        clock.OnTimestamp = () =>
        {
            foreach (var subject in new[] { "one", "two", "three" })
                Check(UseAsync(new(subject), ct).IsCompletedSuccessfully, "An independent caller retained a lease.");
            clock.OnTimestamp = () => retried = true;
        };
        try { await UseAsync(outer, ct); }
        finally { clock.OnTimestamp = null; }
        Check(!retried && node.AdmissionSnapshot == default, "Failed clock samples exhausted the tracking slots.");

        async Task UseAsync(SharpLinkAuthenticationContext identity, CancellationToken token)
        {
            await using var lease = await service.AcquireGatewayAsync("api", method, new("session", identity), token);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IdentityReleaseStillStartsANewWindowAtTheActualAdmission(bool otherIdentityLast)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        var policy = new NodeAdmissionPolicy(4, 4, 4, 1);
        await node.UpdateAdmissionAsync(policy, cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var alice = new SharpLinkAuthenticationContext("user", "north");
        var bob = new SharpLinkAuthenticationContext("user", "south");
        await using var first = await service.AcquireGatewayAsync("api", method, new("owner", alice), ct);
        await using var second = await service.AcquireGatewayAsync("api", method, new("other", bob), ct);

        clock.Timestamp += clock.TimestampFrequency;
        clock.OnTimestamp = () =>
        {
            clock.Timestamp += clock.TimestampFrequency;
            Check((otherIdentityLast ? first : second).DisposeAsync().AsTask().IsCompletedSuccessfully &&
                  (otherIdentityLast ? second : first).DisposeAsync().AsTask().IsCompletedSuccessfully,
                "The two identities did not release their slots.");
        };
        await UseAsync();
        await node.UpdateAdmissionAsync(policy with { MaxCallsPerSecond = 1 }, cancellationToken: ct);
        await ExpectAsync<SharpLinkException>(UseAsync, e => e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        clock.Timestamp += clock.TimestampFrequency;
        await UseAsync();
        Check(node.AdmissionSnapshot == default, "A full identity retained a slot.");

        async Task UseAsync()
        {
            await using var lease = await service.AcquireGatewayAsync("api", method, new("next", alice), ct);
        }
    }

    [Test]
    public async Task CapacitySamplingBeyondThePartitionBoundStillObservesAFullIdentityRelease()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(4, 4, 4, 1, MaxCallsPerSecond: 1, MaxActiveIdentities: 2), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        await using var held = await service.AcquireGatewayAsync("api", method,
            new("first", new SharpLinkAuthenticationContext("owner")), ct);

        // Two other subjects are already sampling when the owner starts.
        // Only the owner's per-identity quota is exhausted during this race.
        Task? middle = null, winner = null;
        clock.Timestamp += clock.TimestampFrequency;
        clock.OnTimestamp = () =>
        {
            clock.OnTimestamp = () =>
            {
                clock.OnTimestamp = () =>
                {
                    clock.Timestamp += clock.TimestampFrequency;
                    Check(held.DisposeAsync().AsTask().IsCompletedSuccessfully, "The owner did not return its slot.");
                };
                winner = UseAsync("owner", ct);
                cancel.Cancel();
            };
            middle = UseAsync("middle", cancel.Token);
        };
        await ExpectAsync<OperationCanceledException>(() => UseAsync("outer", cancel.Token),
            e => e.CancellationToken == cancel.Token);
        await ExpectAsync<OperationCanceledException>(() => middle!, e => e.CancellationToken == cancel.Token);
        await winner!.WaitAsync(ct);
        await ExpectAsync<SharpLinkException>(() => UseAsync("owner", ct),
            e => e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.AdmissionRate);
        Check(node.AdmissionSnapshot == default, "Cancelled samples retained a partition.");

        async Task UseAsync(string subject, CancellationToken token)
        {
            await using var lease = await service.AcquireGatewayAsync("api", method,
                new("session", new SharpLinkAuthenticationContext(subject)), token);
        }
    }

    [Test]
    [Arguments("partition")]
    [Arguments("contract")]
    [Arguments("method")]
    public async Task IndependentQuotaReleasesCannotStarveAnEligibleCaller(string quota)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var other = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(4, quota == "contract" ? 1 : 4, quota == "method" ? 1 : 4, 2,
            MaxActiveIdentities: 2), cancellationToken: ct);
        await node.StartAsync(ct);
        var methods = node.ResolveContract(typeof(INodeV5Counter)).Contract.Methods;
        var add = methods.Single(m => m.Name == nameof(INodeV5Counter.Add)).MethodId;
        var observe = methods.Single(m => m.Name == nameof(INodeV5Counter.Observe)).MethodId;
        var hold = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;
        var alice = new SharpLinkCallContextSnapshot("alice", new SharpLinkAuthenticationContext("alice"));
        var bob = new SharpLinkCallContextSnapshot("bob", new SharpLinkAuthenticationContext("bob"));

        // Alice continuously owns her partition while Bob takes and returns the last one.
        await using var held = quota == "partition" ? await service.AcquireGatewayAsync("api", add, alice, ct) : null;
        int samples = 0;
        clock.OnTimestamp = Compete;
        void Compete()
        {
            Check(ReturnAsync().IsCompletedSuccessfully, "Bob could not return the independent quota.");
            if (++samples == 2) cancel.Cancel();
            else clock.OnTimestamp = Compete;
        }
        try
        {
            await using var next = await service.AcquireGatewayAsync("api", add, alice, cancel.Token);
            Check(samples == 1, "An unrelated release invalidated the sample.");
        }
        finally { clock.OnTimestamp = null; }
        if (held != null) await held.DisposeAsync();
        Check(node.AdmissionSnapshot == default && node.AdmissionRejections == default, "Unexpected quota ownership.");

        async Task ReturnAsync()
        {
            if (quota == "contract")
            {
                await using var lease = await other.AcquireGatewayAsync("api", hold, bob, ct);
            }
            else
            {
                await using var lease = await service.AcquireGatewayAsync("api", quota == "method" ? observe : add, bob, ct);
            }
        }
    }

    [Test]
    public async Task BusySamplingSlotsDoNotCoupleTwoIndependentIdentities()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = new AdmissionReentryClock();
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api")
            .ConfigureRuntime(runtime => runtime.UseTimeProvider(clock)).Build();
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), Expose.On("api"), ct);
        await node.UpdateAdmissionAsync(new(4, 4, 4, 1, MaxActiveIdentities: 2), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;

        // Both tracking slots stay occupied while Alice samples. Only Bob's
        // own quota becomes full. Bound a broken retry loop at its second read.
        Task? middle = null, alice = null;
        int samples = 0;
        clock.OnTimestamp = () =>
        {
            clock.OnTimestamp = () =>
            {
                clock.OnTimestamp = Compete;
                alice = UseAsync("alice", cancel.Token);
                clock.OnTimestamp = null;
            };
            middle = UseAsync("middle", ct);
        };
        await UseAsync("outer", ct);
        await middle!.WaitAsync(ct);
        await alice!.WaitAsync(ct);
        Check(samples == 1 && node.AdmissionSnapshot == default, "A busy sampling table coupled unrelated identities.");

        void Compete()
        {
            Check(UseAsync("bob", ct).IsCompletedSuccessfully, "Bob did not release his slot.");
            if (++samples == 2) cancel.Cancel();
            else clock.OnTimestamp = Compete;
        }

        async Task UseAsync(string subject, CancellationToken token)
        {
            await using var lease = await service.AcquireGatewayAsync("api", method,
                new("session", new SharpLinkAuthenticationContext(subject)), token);
        }
    }
}
