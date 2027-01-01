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
}
