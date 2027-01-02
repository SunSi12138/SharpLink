using System.Text.Json.Nodes;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class SchemaDispatchCounter : ISharpLinkInterceptor
    {
        internal int Calls;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request,
            SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            Interlocked.Increment(ref Calls);
            return next.InvokeAsync(request);
        }
    }

    [Test, NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DynamicPlanRequiresRediscoveryAfterOwnerChangeEvenWithIdenticalMethods(bool reconnect)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = $"n5-schema-roll-{Guid.NewGuid():N}";
        // Both builds publish ICompatible.ConvertAsync. Only the second assembly also declares IExtra.
        using var first = new ModuleLoadContext();
        using var second = new ModuleLoadContext();
        var primary = first.LoadFromAssemblyPath(Path.Combine(BuildPaths.Output("SharpLink.CanarySchemaPrimary"),
            "SharpLink.CanarySchema.dll"));
        var candidate = second.LoadFromAssemblyPath(Path.Combine(BuildPaths.Output("SharpLink.CanarySchemaAlias"),
            "SharpLink.CanarySchema.dll"));
        await using var server = SharpLinkNode.CreateBuilder().UseGeneratedManifests([])
            .ListenPipe("api", pipe).AllowAnonymous("api").AllowDiscovery("api").Build();
        var counter = new SchemaDispatchCounter();
        await server.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around(counter)], cancellationToken: ct);
        await using var service = await server.CreateServiceAsync(primary, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().UseGeneratedManifests([])
            .DialPipe("hub", pipe).Authenticate("hub", RolloutIdentity("east")).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.OpenSessionAsync("hub", ct);
        var endpoint = client.Peers.GetEndpoint("peer", "east");
        var entry = (await endpoint.ListSchemasAsync(ct)).Single();
        var document = await endpoint.GetSchemaAsync(entry.ContractId, ct);
        var view = SharpLinkDynamicClient.Create(endpoint, document);
        var timeout = TimeSpan.FromSeconds(5);
        await view.PrepareAsync(timeout, ct);
        using var plan = view.CreatePlan();
        var convert = plan.BindMethod("ConvertAsync");
        var args = """[{"Name":"caller"}]"""u8.ToArray();
        await CheckPrimaryAsync();

        var rollout = await service.StageServiceAsync(candidate, cancellationToken: ct);
        // Read on the ordered control lane after each commit to observe its route invalidation.
        var staged = (await endpoint.ListSchemasAsync(ct)).Single();
        Check(staged.CatalogRevision > entry.CatalogRevision && staged.AssemblyHash == entry.AssemblyHash,
            "Staging the zero-weight candidate changed the discovered owner.");
        await CheckPrimaryAsync();
        await rollout.SetWeightAsync(100, cancellationToken: ct);
        var weighted = (await endpoint.ListSchemasAsync(ct)).Single();
        Check(weighted.AssemblyHash != entry.AssemblyHash && weighted.CatalogRevision > staged.CatalogRevision,
            "Discovery still returned the primary while the session selected the candidate.");
        await ExpectAsync<SharpLinkException>(() => convert.InvokeUtf8Async(args, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.FailedPrecondition);
        Check(counter.Calls == 2, "The old plan reached the staged service.");
        await VerifySelectedOwnerAsync(weighted.AssemblyHash);

        await rollout.SetWeightAsync(50, cancellationToken: ct);
        var mixed = (await endpoint.ListSchemasAsync(ct)).Single();
        Check(mixed.AssemblyHash == entry.AssemblyHash || mixed.AssemblyHash == weighted.AssemblyHash,
            "Expected a live owner at partial weight.");
        await VerifySelectedOwnerAsync(mixed.AssemblyHash);

        await rollout.SetWeightAsync(0, cancellationToken: ct);
        var reset = (await endpoint.ListSchemasAsync(ct)).Single();
        Check(reset.AssemblyHash == entry.AssemblyHash, "Discovery did not follow the reset.");
        await CheckPrimaryAsync();
        if (reconnect) await session.DisposeAsync();
        var promotion = await rollout.PromoteAsync(cancellationToken: ct);
        await promotion.Retirement.WaitAsync(ct);
        var current = reconnect ? await client.OpenSessionAsync("hub", ct) : session;
        var promoted = (await endpoint.ListSchemasAsync(ct)).Single();
        Check(current.IsActive && (current.SessionId != session.SessionId) == reconnect &&
            promoted.ContractId == entry.ContractId && promoted.PublisherEpoch == entry.PublisherEpoch &&
            promoted.CatalogRevision > reset.CatalogRevision && promoted.AssemblyHash == weighted.AssemblyHash,
            "The promotion did not change the owner on the expected connection.");
        await ExpectAsync<SharpLinkException>(() => convert.InvokeUtf8Async(args, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.FailedPrecondition);
        await ExpectAsync<SharpLinkException>(() => view.PrepareAsync(timeout, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.FailedPrecondition);
        Check(counter.Calls == 5, "The retired plan reached a business handler.");

        var refreshed = await SharpLinkDynamicClient.CreateAsync(endpoint, entry.ContractId, ct);
        var next = refreshed.BindMethod("ConvertAsync");
        Check(next.Schema.MethodId == convert.Schema.MethodId && next.Schema.SignatureHash == convert.Schema.SignatureHash,
            "The test requires identical method signatures under distinct owners.");
        var result = JsonNode.Parse(await next.InvokeUtf8Async(args, ct));
        Check(result?["Name"]?.GetValue<string>() == "B", "Rediscovery did not reach the promoted service.");
        await ExpectAsync<SharpLinkException>(() => convert.InvokeUtf8Async(args, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.FailedPrecondition);
        Check(counter.Calls == 6, "The old plan borrowed the new plan's grant.");

        async Task VerifySelectedOwnerAsync(RpcHash128 owner)
        {
            var selected = await endpoint.GetSchemaAsync(entry.ContractId, ct);
            Check(selected.Entry.AssemblyHash == owner, "List and Get disagreed on the owner.");
            var discovered = SharpLinkDynamicClient.Create(endpoint, selected);
            await discovered.PrepareAsync(timeout, ct);
            var selectedMethod = discovered.BindMethod("ConvertAsync");
            var result = JsonNode.Parse(await selectedMethod.InvokeUtf8Async(args, ct));
            Check(result is JsonObject row && row.ContainsKey("Name") &&
                row["Name"]?.GetValue<string>() == (owner == entry.AssemblyHash ? null : "B"),
                "The selected service did not match the document.");
        }

        async Task CheckPrimaryAsync()
        {
            var result = JsonNode.Parse(await convert.InvokeUtf8Async(args, ct));
            Check(result is JsonObject row && row.ContainsKey("Name") && row["Name"] == null,
                "The primary should return a null Name.");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DynamicPlansRecheckTheEntireProjectionWhenTheReplacementHasFewerScopes(bool discovery)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = $"n5-schema-scope-{Guid.NewGuid():N}";
        var builder = SharpLinkNode.CreateBuilder().ListenPipe("full", pipe)
            .Authenticate("full", RolloutIdentity("east", "read", "label")).AllowDiscovery("full")
            .ListenPipe("limited", pipe + "-limited").Authenticate("limited", RolloutIdentity("east", "read"));
        if (discovery) builder.AllowDiscovery("limited");
        await using var server = builder.Build();
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        reply.SetResult("full");
        var service = new JsonGateway { HeldLabel = reply };
        var exposure = Expose.On("full", "limited").RequireScope("read")
            .RequireMethodScope(nameof(IJsonGateway.LabelAsync), "label");
        await using var registration = await server.CreateServiceAsync<IJsonGateway>(service, exposure, ct);
        await using var client = SharpLinkNode.CreateBuilder()
            .DialPipe("full", pipe).Authenticate("full", RolloutIdentity("east"))
            .DialPipe("other", pipe).Authenticate("other", RolloutIdentity("west"))
            .DialPipe("limited", pipe + "-limited").Authenticate("limited", RolloutIdentity("east")).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var original = await client.OpenSessionAsync("full", ct);
        var target = client.Peers.GetEndpoint("peer", "east");
        var entry = (await target.ListSchemasAsync(ct)).Single();
        var document = await target.GetSchemaAsync(entry.ContractId, ct);
        var pinned = SharpLinkDynamicClient.Create(original, document).BindMethod(nameof(IJsonGateway.AddAsync));
        var view = SharpLinkDynamicClient.Create(target, document);
        using var plan = view.CreatePlan();
        var add = plan.BindMethod(nameof(IJsonGateway.AddAsync));
        var label = plan.BindMethod(nameof(IJsonGateway.LabelAsync));
        var args = new JsonArray(19, 23);
        var labelArgs = """["x",1]"""u8.ToArray();
        Check((await add.InvokeNodeAsync(args, ct))?.GetValue<int>() == 42 &&
            (await pinned.InvokeNodeAsync(args, ct))?.GetValue<int>() == 42, "Initial dynamic calls failed.");
        var initial = await label.InvokeUtf8Async(labelArgs, ct);
        Check(JsonNode.Parse(initial)?.GetValue<string>() == "full" && service.AddCalls == 2 && service.LabelCalls == 1,
            "The original caller did not reach both authorized methods.");

        // Leave another tenant with the same subject and full permissions connected.
        await using var other = await client.OpenSessionAsync("other", ct);
        await original.DisposeAsync();
        await ExpectAsync<SharpLinkException>(() => add.InvokeNodeAsync(args, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.Unavailable);
        await using var replacement = await client.OpenSessionAsync("limited", ct);
        await ExpectAsync<SharpLinkException>(() => pinned.InvokeNodeAsync(args, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.Unavailable);

        // A generated proxy can bind a partial interface even without enumeration rights.
        var direct = replacement.GetProxy<IJsonGateway>();
        Check(await direct.AddAsync(20, 22) == 42, "The allowed direct binding was lost.");
        await ExpectAsync<SharpLinkException>(() => direct.LabelAsync("x", 1).AsTask(),
            e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        await ExpectAsync<SharpLinkException>(() => add.InvokeNodeAsync(args, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        await ExpectAsync<SharpLinkException>(() => label.InvokeUtf8Async(labelArgs, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        await ExpectAsync<SharpLinkException>(() => view.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        Check(service.AddCalls == 3 && service.LabelCalls == 1, "A rejected call reached a service.");

        var entries = await target.ListSchemasAsync(ct);
        if (discovery)
        {
            Check(entries.Single() == entry, "Changing caller scope should preserve the publishing revision.");
            var refreshed = await SharpLinkDynamicClient.CreateAsync(target, entry.ContractId, ct);
            Check(refreshed.Schema.Methods.Count == view.Schema.Methods.Count - 1 &&
                refreshed.Schema.Methods.All(m => m.Name != nameof(IJsonGateway.LabelAsync)),
                "The reduced view retained the hidden method.");
            var allowed = refreshed.BindMethod(nameof(IJsonGateway.AddAsync));
            Check((await allowed.InvokeNodeAsync(args, ct))?.GetValue<int>() == 42, "The projected method failed.");
        }
        else
        {
            Check(entries.Count == 0, "The replacement exposed a catalog without discovery.");
            await ExpectAsync<SharpLinkException>(() => target.GetSchemaAsync(entry.ContractId, ct).AsTask(),
                e => e.Code == SharpLinkErrorCode.NotFound);
        }
        var cached = SharpLinkDynamicClient.Create(replacement, document).BindMethod(nameof(IJsonGateway.AddAsync));
        await ExpectAsync<SharpLinkException>(() => cached.InvokeNodeAsync(args, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        Check(other.IsActive && service.AddCalls == (discovery ? 4 : 3) && service.LabelCalls == 1,
            "A cached full view borrowed a different tenant's or a reduced view's route.");
    }

    [Test]
    public async Task KnownSchemaWithoutDiscoveryMustRebindAfterServiceRepublication()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = $"n5-schema-known-{Guid.NewGuid():N}";
        await using var server = SharpLinkNode.CreateBuilder()
            .ListenPipe("catalog", pipe).ListenPipe("direct", pipe + "-direct")
            .AllowAnonymous("catalog", "direct").AllowDiscovery("catalog").Build();
        var first = new JsonGateway();
        var second = new JsonGateway();
        await using var registration = await server.CreateServiceAsync<IJsonGateway>(first,
            Expose.On("catalog", "direct"), ct);
        await using var client = SharpLinkNode.CreateBuilder()
            .DialPipe("catalog", pipe).Authenticate("catalog", RolloutIdentity("east"))
            .DialPipe("direct", pipe + "-direct").Authenticate("direct", RolloutIdentity("east")).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var catalog = await client.OpenSessionAsync("catalog", ct);
        var endpoint = client.Peers.GetEndpoint("peer", "east");
        var view = await SharpLinkDynamicClient.CreateAsync(endpoint, nameof(IJsonGateway), ct);
        var add = view.BindMethod(nameof(IJsonGateway.AddAsync));
        var args = "[20,22]"u8.ToArray();
        await CheckAddAsync();
        await catalog.DisposeAsync();

        // Discovery and binding are independent. The same authorized method set can bind
        // directly, but the new session cannot enumerate or fetch the document again.
        await using var direct = await client.OpenSessionAsync("direct", ct);
        Check((await endpoint.ListSchemasAsync(ct)).Count == 0, "Unexpected discovery on the direct endpoint.");
        await ExpectAsync<SharpLinkException>(() => endpoint.GetSchemaAsync(view.Schema.ContractId, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.NotFound);
        await CheckAddAsync();
        Check(first.AddCalls == 2, "Direct rebinding did not invoke the original service exactly once.");

        await registration.RemoveServiceAsync(cancellationToken: ct);
        await using var restricted = await server.CreateServiceAsync<IJsonGateway>(second,
            Expose.On("direct").RequireMethodScope(nameof(IJsonGateway.LabelAsync), "label"), ct);
        // Even without a discovery subscription, the prior grant must be invalidated.
        Check((await direct.ListSchemasAsync(ct)).Count == 0, "Republication enabled discovery.");
        await ExpectAsync<SharpLinkException>(() => add.InvokeUtf8Async(args, ct).AsTask(),
            e => e.Code == SharpLinkErrorCode.AuthorizationDenied);
        Check(await direct.GetProxy<IJsonGateway>().AddAsync(20, 22) == 42 && first.AddCalls == 2 && second.AddCalls == 1,
            "The withdrawn view reached a handler or blocked an authorized direct call.");

        async Task CheckAddAsync()
        {
            var result = await add.InvokeUtf8Async(args, ct);
            Check(result.AsSpan().SequenceEqual("42"u8), "Incorrect AddAsync response.");
        }
    }
}
