namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static ISharpLinkServerAuthenticator RolloutIdentity(string? tenant, params string[] scopes)
        => SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("peer", tenant, scopes))));

    [Test]
    public async Task ExplicitGenerationsCoexistAtZeroWeightAndNeverRedirectAfterRetirement()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-exact-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .Authenticate("api", RolloutIdentity("tenant-a", "route")).AllowDiscovery("api")
            .UseLimits(new() { MaxRoutes = 15 }).Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1),
            Expose.On("api").AllowGenerationSelection("route"), ct);
        var contract = registration.LastChange.AffectedContracts.Single();
        var first = registration.GetPrimaryGeneration(contract);
        var rollout = await registration.StageServiceAsync(new Counter(2), cancellationToken: ct);
        var second = rollout.GetCandidateGeneration(contract);
        Check(first.PublisherEpoch == server.PublisherEpoch && first.RegistrationId == registration.RegistrationId &&
            first.Generation != second.Generation, "The two generations need distinct physical identities.");
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .RequireContract<INodeV5Counter>("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        RpcProxy<INodeV5Counter> Exact(RpcGenerationId id)
            => peer.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.Exact(id));
        var a = Exact(first);
        var b = Exact(second);
        // The required default binding plus A and B consume exactly 15 routes.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Exact(i % 2 == 0 ? first : second).PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask()));
        Check(await a.Service.Add(0, ct) == 1 && await b.Service.Add(0, ct) == 2 &&
            await peer.GetProxy<INodeV5Counter>().Add(0, ct) == 1, "Exact selection changed the default zero-weight route.");
        await using var stream = a.Service.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await stream.MoveNextAsync() && stream.Current == 1, "The old stream did not start on A.");
        var commit = await rollout.PromoteAsync(cancellationToken: ct);
        await peer.ListSchemasAsync(ct); // Observe all earlier route invalidations on the ordered control lane.
        Check(!commit.Retirement.ReferencesReleased && registration.GetPrimaryGeneration(contract) == second,
            "Promotion replaced B's identity or released A while its stream was active.");
        await ExpectAsync<SharpLinkException>(() => a.Service.Add(0, ct).AsTask(), e => e.Code == SharpLinkErrorCode.RouteRetired);
        Check(await b.Service.Add(0, ct) == 2, "The promoted target did not survive rebind.");
        Check(await stream.MoveNextAsync() && stream.Current == 2 && !await stream.MoveNextAsync(),
            "The old stream switched generations.");
        await commit.Retirement.WaitAsync(ct);

        var discarded = await registration.StageServiceAsync(new Counter(3), cancellationToken: ct);
        var third = discarded.GetCandidateGeneration(contract);
        await discarded.DiscardAsync(cancellationToken: ct);
        var next = await registration.StageServiceAsync(new Counter(4), cancellationToken: ct);
        await peer.ListSchemasAsync(ct);
        await ExpectAsync<RpcChangeException>(() => Task.FromResult(discarded.GetCandidateGeneration(contract)),
            e => e.Code == RpcChangeCode.Conflict);
        foreach (var stale in new[] { third, second with { PublisherEpoch = Guid.NewGuid() },
            second with { RegistrationId = Guid.NewGuid() } })
            await ExpectAsync<SharpLinkException>(() => Exact(stale).Service.Add(0, ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.RouteRetired);
        Check(await Exact(next.GetCandidateGeneration(contract)).Service.Add(0, ct) == 4, "A new candidate could not bind.");
    }

    [Test]
    public async Task BusinessBucketsAndAuthenticatedTenantAreStableAcrossBindingsAndSessions()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-cohort-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .Authenticate("api", RolloutIdentity("tenant-a", "route")).UseLimits(new() { MaxRoutes = 15 }).Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1),
            Expose.On("api").AllowGenerationSelection("route"), ct);
        var rollout = await registration.StageServiceAsync(new Counter(2), cancellationToken: ct);
        await rollout.SetWeightAsync(50, cancellationToken: ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe)
            .Authenticate("hub", RolloutIdentity("tenant-b", "route")).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var first = await client.OpenSessionAsync("hub", ct);
        var second = await client.OpenSessionAsync("hub", ct);
        var key = RpcGenerationSelection.ForKey("invoice-1");
        foreach (var peer in new[] { first, second })
        {
            var candidate = peer.CreateRoutedProxy<INodeV5Counter>(key).Service;
            var primary = peer.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.ForKey("invoice-2")).Service;
            var tenant = peer.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.ForTenant()).Service;
            // Buckets 1, 69 and 12. The caller sees the opposite direction's tenant-b (55).
            Check(await candidate.Add(0, ct) == 2 && await primary.Add(0, ct) == 1 && await tenant.Add(0, ct) == 2,
                "An affinity decision used a random bucket or the wrong direction's tenant.");
            var same = peer.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.ForKey("invoice-59")).Service;
            Check(await same.Add(0, ct) == 2, "Equivalent buckets consumed independent route slots.");
            await peer.ReleaseBindingsAsync<INodeV5Counter>(ct);
            Check(await candidate.Add(0, ct) == 2 && await primary.Add(0, ct) == 1, "Rebinding changed key ownership.");
        }
        var endpoint = client.Peers.GetEndpoint("peer", "tenant-b", "route").CreateRoutedProxy<INodeV5Counter>(key);
        Check(await endpoint.Service.Add(0, ct) == 2, "Endpoint preparation lost the stable selector.");
        await rollout.SetWeightAsync(1, cancellationToken: ct);
        var fresh = await client.OpenSessionAsync("hub", ct);
        Check(await fresh.CreateRoutedProxy<INodeV5Counter>(key).Service.Add(0, ct) == 1,
            "The new binding ignored the exact weight boundary.");
    }

    [Test]
    public async Task GenerationSelectorsRequireOptInAndNeverReplaceContractOrMethodPermissions()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-permissions-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .Authenticate("api", RolloutIdentity(null, "read", "route")).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .UseLimits(new() { MaxRoutes = 5 }).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        await using (var hidden = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct))
        {
            var id = hidden.GetPrimaryGeneration(hidden.LastChange.AffectedContracts.Single());
            await ExpectAsync<SharpLinkException>(() => peer.CreateRoutedProxy<INodeV5Counter>(
                RpcGenerationSelection.Exact(id)).Service.Add(0, ct).AsTask(), e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        }

        foreach (var exposure in new[] { Expose.On("api").RequireScope("read").AllowGenerationSelection("admin"),
            Expose.On("api").AllowGenerationSelection("route").RequireScope("admin") })
        {
            await using var restricted = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), exposure, ct);
            var id = restricted.GetPrimaryGeneration(restricted.LastChange.AffectedContracts.Single());
            foreach (var selection in new[] { RpcGenerationSelection.Exact(id), RpcGenerationSelection.ForKey("key"),
                RpcGenerationSelection.ForTenant() })
                await ExpectAsync<SharpLinkException>(() => peer.CreateRoutedProxy<INodeV5Counter>(selection).Service.Add(0, ct).AsTask(),
                    e => e.Code == (exposure.Scope == "read" ? SharpLinkErrorCode.AuthorizationDenied : SharpLinkErrorCode.NotFound));
        }

        var policy = Expose.On("api").AllowGenerationSelection("route").RequireScope("read")
            .RequireMethodScope(nameof(INodeV5Counter.Add), "write");
        await using var allowed = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), policy, ct);
        var contract = allowed.LastChange.AffectedContracts.Single();
        var rollout = await allowed.StageServiceAsync(new Counter(2), cancellationToken: ct);
        await ExpectAsync<SharpLinkException>(() => peer.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.ForTenant())
            .PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask(), e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        var exact = RpcGenerationSelection.Exact(rollout.GetCandidateGeneration(contract));
        var proxy = peer.CreateRoutedProxy<INodeV5Counter>(exact).Service;
        await ExpectAsync<SharpLinkException>(() => proxy.Add(0, ct).AsTask(), e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        Check(server.AdmissionSnapshot.Active == 0, "A denied method consumed a service lease.");
        await using var reader = proxy.Count(1, ct).GetAsyncEnumerator(ct);
        Check(await reader.MoveNextAsync() && reader.Current == 2, "An authorized method lost its partial grant.");
    }

    private sealed class FailedStreamCandidate : INodeV5Counter
    {
        public ValueTask<int> Add(int value, CancellationToken cancellationToken = default) => ValueTask.FromResult(value + 2);

        public async IAsyncEnumerable<int> Count(int count, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return 2;
            await Task.Yield();
            throw new InvalidOperationException("Failed after first item.");
        }

        public ValueTask<int> Sum(IAsyncEnumerable<int> first, IAsyncEnumerable<int> second, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<int> Map(IAsyncEnumerable<int> items, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public ValueTask Observe(int value) => throw new NotSupportedException();
    }

    [Test]
    public async Task CandidateStreamFailureSuspendsExplicitSelectionOnlyOnThatSession()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-suspend-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .Authenticate("api", RolloutIdentity("tenant-a", "route")).Build();
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1),
            Expose.On("api").AllowGenerationSelection("route"), ct);
        var contract = registration.LastChange.AffectedContracts.Single();
        var rollout = await registration.StageServiceAsync(new FailedStreamCandidate(), cancellationToken: ct);
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        await rollout.UpdateHealthAsync(new(1, 100), cancellationToken: ct);
        var target = RpcGenerationSelection.Exact(rollout.GetCandidateGeneration(contract));
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var candidate = peer.CreateRoutedProxy<INodeV5Counter>(target).Service;
        await using var stream = candidate.Count(2, ct).GetAsyncEnumerator(ct);
        Check(await stream.MoveNextAsync() && stream.Current == 2, "The candidate did not return its first item.");
        var binding = server.Peers.Sessions.Single().SessionId;
        Check(rollout.GetHealth(binding, contract).Completed == 0, "The first stream item was counted as a successful attempt.");
        await ExpectAsync<SharpLinkException>(() => stream.MoveNextAsync().AsTask(), e => e.Code == SharpLinkErrorCode.RemoteError);
        Check(rollout.GetHealth(binding, contract) == new RpcRolloutHealth(1, 1, true), "The terminal failure was not measured once.");
        await ExpectAsync<SharpLinkException>(() => candidate.Add(0, ct).AsTask(), e => e.Code == SharpLinkErrorCode.RouteRetired);
        Check(await peer.CreateRoutedProxy<INodeV5Counter>(RpcGenerationSelection.ForKey("invoice-1")).Service.Add(0, ct) == 1,
            "A weighted selection ignored the local suspension.");
        var other = await client.OpenSessionAsync("hub", ct);
        Check(await other.CreateRoutedProxy<INodeV5Counter>(target).Service.Add(0, ct) == 2,
            "A suspended binding disabled the entire rollout.");
    }

    [Test]
    public async Task GenerationBindSuffixIsCanonicalAndMalformedSelectorsNeverBecomeDefaultBindings()
    {
        var method = new SharpLinkGeneratedMethodDescriptor("M", "", "", "",
            new(1, 2, RpcMethodKind.Unary, true, false, false, null))
        { SignatureHash = 3 };
        const string prefix = "0100000000000000000000000000000000000000000000000100000002000000000000000300000000000000";
        Check(Convert.ToHexString(new ContractView(1, default, [method]).Encode()) == prefix, "Default Bind vector changed.");
        var generation = new RpcGenerationId(Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"),
            Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f"), 9);
        (RpcGenerationSelection Selection, string Suffix)[] vectors =
        [
            (RpcGenerationSelection.Exact(generation), "47010133221100554477668899AABBCCDDEEFF433221106554877698A9BACBDCEDFE0F0900000000000000"),
            (RpcGenerationSelection.ForKey("invoice-1"), "47010201"),
            (RpcGenerationSelection.ForTenant(), "470103")
        ];
        foreach (var (selection, suffix) in vectors)
        {
            var request = new RoutedContractView(1, default, [method], selection).Encode();
            Check(Convert.ToHexString(request) == prefix + suffix, "Generation selection wire vector changed.");
            var decoded = RpcGenerationSelection.Read(Convert.FromHexString(suffix));
            Check(new RoutedContractView(1, default, [method], decoded).Encode().SequenceEqual(request), "Selector decode changed its value.");
        }
        foreach (var malformed in new[] { "47", "480103", "470203", "470104", "47010264", "470102", "47010300",
            "47010100", "470101" + new string('0', 80), vectors[0].Suffix + "00" })
            await ExpectAsync<SharpLinkException>(() => Task.FromResult(RpcGenerationSelection.Read(Convert.FromHexString(malformed))),
                e => e.Code == SharpLinkErrorCode.ProtocolViolation);
    }
}
