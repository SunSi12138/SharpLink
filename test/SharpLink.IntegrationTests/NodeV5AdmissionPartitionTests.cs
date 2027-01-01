namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task OverlappingIdentitiesAndSessionCloseKeepTheLastPhysicalLease()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        await using var node = SharpLinkNode.CreateBuilder().Gateway("api").AllowAnonymous("api").Build();
        var exposure = Expose.On("api").RequireMethodScope(nameof(IJsonQuotaProbe.Hold), "hold");
        await using var service = await node.CreateServiceAsync<IJsonQuotaProbe>(new QuotaProbe(), exposure, ct);
        await node.UpdateAdmissionAsync(new(8, 8, 8, 2, MaxActiveIdentities: 2), cancellationToken: ct);
        await node.StartAsync(ct);
        var method = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract.Methods.Single().MethodId;

        ValueTask<RpcServiceCall<IJsonQuotaProbe>> Acquire(string session, string tenant)
            => service.AcquireGatewayAsync("api", method, new(session, new SharpLinkAuthenticationContext("same", tenant, ["hold"])), ct);

        await using var first = await Acquire("a", "north");
        await using var second = await Acquire("b", "south");
        await first.DisposeAsync();
        // Revisit the second partition while the first slot is free.
        await using var repeated = await Acquire("b", "south");
        Check(node.AdmissionSnapshot is { Active: 2, IdentityPartitions: 1 }, "A live tenant split into two partitions.");
        await ExpectAsync<SharpLinkException>(async () => { await using var extra = await Acquire("c", "south"); },
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        await using var replacement = await Acquire("c", "east");
        Check(node.AdmissionSnapshot is { Active: 3, IdentityPartitions: 2 } && node.AdmissionRejections.Identity == 1,
            "The returning tenant's quota leaked into a new partition.");

        // The old calls entered with spare capacity. Replacement must keep
        // their charges, including after tightening below the live count.
        var next = new QuotaProbe();
        var retired = (await service.ReplaceServiceAsync(next, cancellationToken: ct)).Retirement;
        await node.UpdateAdmissionAsync(new(8, 8, 8, 4, MaxActiveIdentities: 1), cancellationToken: ct);
        await ExpectAsync<SharpLinkException>(async () => { await using var extra = await Acquire("d", "west"); },
            e => e.Code == SharpLinkErrorCode.ResourceExhausted);
        await ExpectAsync<SharpLinkException>(async () =>
        {
            await using var denied = await service.AcquireGatewayAsync("api", method,
                new("c", new SharpLinkAuthenticationContext("same", "east")), ct);
        }, e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        await using var active = await Acquire("d", "east");
        Check(ReferenceEquals(active.Instance, next) && retired.RemainingCalls == 3 &&
            node.AdmissionSnapshot is { Active: 4, IdentityPartitions: 2 } && node.AdmissionRejections.Partition == 1,
            "Replacement lost a charge, bypassed a scope or blocked an existing partition.");
        await active.DisposeAsync();

        var close = node.CloseSessionAsync("b").AsTask();
        await repeated.DisposeAsync();
        Check(!close.IsCompleted, "Session cleanup passed a live call.");
        await second.DisposeAsync();
        await close.WaitAsync(ct);
        Check(node.AdmissionSnapshot is { Active: 1, IdentityPartitions: 1 }, "Session cleanup released the wrong partition.");
        Check(retired.RemainingCalls == 1 && !retired.ReferencesReleased, "A new generation released an old lease.");
        await replacement.DisposeAsync();
        await retired.WaitAsync(ct);
        Check(node.AdmissionSnapshot is { Active: 0, IdentityPartitions: 0 }, "Physical return retained an idle partition.");
    }
}
