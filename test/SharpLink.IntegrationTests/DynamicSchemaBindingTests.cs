using System.Reflection;
using SharpLink.DynamicClient;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public partial class IntegrationBehaviorTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CurrentSchemaAndEarlierGeneratedSubsetKeepTheirOwnRoutes(bool handshake)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var current = SchemaManifest();
        var previous = new SchemaRevision(current, subset: true);
        var label = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        label.SetResult("extra");
        var service = new JsonGateway { HeldLabel = label };
        var host = SchemaHost(current, service);
        var port = ((IPEndPoint)host.Transport!.LocalEndPoint!).Port;
        await using var server = host.Build();
        await server.StartAsync(ct);
        var dialer = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseGeneratedManifestSource(new FixedGeneratedManifestSource([previous]));
        if (handshake) dialer.RequireContract<IJsonGateway>();
        else dialer.DisableImplicitContractBinding();
        await using var client = (SharpLinkClient)dialer.Build();
        var typed = client.CreateProxy<IJsonGateway>(new RpcProxyOptions { RequireExplicitPreparation = true });
        await client.ConnectAsync(ct);
        var document = CachedSchema(current);
        await client.WaitForRemoteContractAsync(document.Entry.ContractId, current.RpcAssemblyHash, ct);
        await typed.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var session = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single().Session;
        var subset = session.CapturePreparedRoute(document.Entry.ContractId);
        var extra = current.Contracts.Single(c => c.ContractType == typeof(IJsonGateway)).Methods
            .Single(m => m.Name == nameof(IJsonGateway.LabelAsync));
        Ensure(subset.Hash == previous.RpcAssemblyHash && subset.Acknowledgement.Routes is { Length: 3 } routes &&
               routes.All(route => route.MethodId != extra.MethodId), "the generated grant excludes the new method");
        Ensure(await typed.Service.AddAsync(40, 2).AsTask().WaitAsync(ct) == 42, "the generated subset is prepared");

        var remote = SharpLinkDynamicClient.Create(client, document);
        await InvokeAddedMethodAsync();
        var operations = session.ContractBindOperationForDiagnostics;
        Ensure(await typed.Service.AddAsync(19, 23).AsTask().WaitAsync(ct) == 42,
            "using the current schema must not unprepare the earlier generated proxy");
        await InvokeAddedMethodAsync();
        Ensure(await client.GetProxy<IJsonGateway>().AddAsync(20, 22).AsTask().WaitAsync(ct) == 42 &&
               service.AddCalls == 3 && session.ContractBindOperationForDiagnostics == operations &&
               ReferenceEquals(session, ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single().Session),
            "alternating the two views reuses the grants on the same physical session");

        async Task InvokeAddedMethodAsync()
        {
            var result = await remote.InvokeAsync(nameof(IJsonGateway.LabelAsync), "[\"abc\",7]"u8.ToArray(),
                cancellationToken: ct);
            Ensure(result.AsSpan().SequenceEqual("\"extra\""u8), "the current document reaches the additional method");
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DynamicSchemaMustNotBorrowACompatibleGeneratedSubset(bool handshake)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var current = SchemaManifest();
        var previous = new SchemaRevision(current, subset: true);
        var service = new JsonGateway();
        var host = SchemaHost(current, service);
        var port = ((IPEndPoint)host.Transport!.LocalEndPoint!).Port;
        await using var server = host.Build();
        await server.StartAsync(ct);
        var dialer = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port).UseRequestTimeout()
            .UseGeneratedManifestSource(new FixedGeneratedManifestSource([previous]));
        if (handshake) dialer.RequireContract<IJsonGateway>();
        else dialer.DisableImplicitContractBinding();
        await using var client = (SharpLinkClient)dialer.Build();
        await client.ConnectAsync(ct);
        var document = CachedSchema(previous);
        await client.WaitForRemoteContractAsync(document.Entry.ContractId, current.RpcAssemblyHash, ct);
        var remote = SharpLinkDynamicClient.Create(client, document);
        var typed = client.CreateProxy<IJsonGateway>();
        var session = ReadCreditTestField<ClientConnection[]>(client, "_readyConnections").Single().Session;
        Ensure(session.PreparedBindingCount == (handshake ? 1 : 0), "known initial binding state");

        // The first dynamic waiter must reject an old document even when the handshake
        // already granted precisely its requested method subset and echoed its hash.
        var operations = session.ContractBindOperationForDiagnostics;
        await RejectStaleSchemaAsync(remote.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask());
        Ensure(session.ContractBindOperationForDiagnostics == operations, "the stale view did not negotiate a new route");
        await typed.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var grant = session.CapturePreparedRoute(document.Entry.ContractId);
        Ensure(grant.Hash == previous.RpcAssemblyHash && grant.Hash != current.RpcAssemblyHash,
            "the generated grant is compatible but does not prove remote ownership");
        Ensure(grant.Acknowledgement.Routes is { Length: 3 }, "only the older subset was granted");
        await RejectStaleSchemaAsync(remote.InvokeAsync(nameof(IJsonGateway.AddAsync),
            "[20,22]"u8.ToArray(), cancellationToken: ct).AsTask());
        await RejectStaleSchemaAsync(remote.InvokeAsync(nameof(IJsonGateway.NotifyAsync),
            "[35]"u8.ToArray(), cancellationToken: ct).AsTask());
        await RejectStaleSchemaAsync(CollectAsync(remote.InvokeServerStreamingAsync(nameof(IJsonGateway.RangeAsync),
            "[1]"u8.ToArray(), cancellationToken: ct), ct));
        Ensure(service.AddCalls == 0 && service.Observed == 0, "no request was dispatched from the old document");
        Ensure(await typed.Service.AddAsync(20, 22) == 42 && service.AddCalls == 1 &&
            ReferenceEquals(grant, session.CapturePreparedRoute(document.Entry.ContractId)),
            "rejecting a stale dynamic view leaves the typed route callable and unchanged");
    }

    [Test]
    public async Task ExistingDynamicViewMustRecheckTheOwnerOnReconnect()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = guard.Token;
        var previous = SchemaManifest();
        var current = new SchemaRevision(previous, subset: false);
        var host = SchemaHost(previous, new JsonGateway());
        var port = ((IPEndPoint)host.Transport!.LocalEndPoint!).Port;
        await using var first = host.Build();
        await first.StartAsync(ct);
        await using var client = (SharpLinkClient)SharpLinkClientBuilder.Create()
            .UseTcp("127.0.0.1", port).UseRequestTimeout().RequireContract<IJsonGateway>().Build();
        await client.ConnectAsync(ct);
        var typed = client.CreateProxy<IJsonGateway>();
        var document = CachedSchema(previous);
        var remote = SharpLinkDynamicClient.Create(client, document);
        await remote.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var result = await remote.InvokeAsync(nameof(IJsonGateway.AddAsync), "[20,22]"u8.ToArray(), cancellationToken: ct);
        Ensure(result.AsSpan().SequenceEqual("42"u8), "matching schema is callable on the original session");

        await first.StopAsync(TimeSpan.Zero, ct);
        await WaitUntilAsync(() => client.ReadyConnectionCount == 0);
        var service = new JsonGateway();
        await using var second = SchemaHost(current, service, port).Build();
        await second.StartAsync(ct);
        await client.WaitForRemoteContractAsync(document.Entry.ContractId, current.RpcAssemblyHash, ct);
        Ensure(await typed.Service.AddAsync(40, 2) == 42, "compatible proxy reused on the new session");
        await RejectStaleSchemaAsync(remote.InvokeAsync(nameof(IJsonGateway.AddAsync),
            "[1,2]"u8.ToArray(), cancellationToken: ct).AsTask());
        await RejectStaleSchemaAsync(remote.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask());
        Ensure(service.AddCalls == 1, "the old schema never dispatched on the replacement session");
    }

    private static async Task RejectStaleSchemaAsync(Task operation)
        => Ensure(await CaptureExceptionAsync(operation) is SharpLinkException { Code: SharpLinkErrorCode.FailedPrecondition },
            "expected the exact schema owner check to fail");

    private static ISharpLinkGeneratedAssemblyManifest SchemaManifest()
        => SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().Single(item => item.OwnerAssembly == typeof(IJsonGateway).Assembly);

    private static SharpLinkServerBuilder SchemaHost(ISharpLinkGeneratedAssemblyManifest manifest, JsonGateway service, int port = 0)
        => SharpLinkServerBuilder.Create().UseGeneratedManifestSource(new FixedGeneratedManifestSource([manifest]))
            .DisableAutomaticServiceRegistration().ReplaceService<IJsonGateway>(service).UseTcp(port, IPAddress.Loopback);

    private static SharpLinkSchemaDocument CachedSchema(ISharpLinkGeneratedAssemblyManifest manifest)
    {
        var contract = manifest.Contracts.Single(item => item.ContractType == typeof(IJsonGateway));
        var schema = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<IJsonGateway>());
        var methods = schema.Methods.Where(method => contract.Methods.Any(item => item.MethodId == method.MethodId)).ToArray();
        // The entire document belongs to the simulated revision. An inconsistent
        // local header would skip the remote ownership check this fixture exercises.
        var revision = schema with { Methods = methods, AssemblyHash = manifest.RpcAssemblyHash };
        return new(new SharpLinkSchemaEntry(contract.ContractId, contract.ContractName, manifest.RpcAssemblyHash),
            SharpLinkSchemaCodec.Encode(revision));
    }

    // Project the real generated artifacts onto another owner revision, preserving
    // signatures and codecs. The older client declares only three business methods.
    private sealed class SchemaRevision(ISharpLinkGeneratedAssemblyManifest source, bool subset)
        : ISharpLinkGeneratedAssemblyManifest
    {
        public int ApiVersion => source.ApiVersion;
        public int ProtocolVersion => source.ProtocolVersion;
        public string GeneratorVersion => source.GeneratorVersion;
        public Assembly OwnerAssembly => source.OwnerAssembly;
        public RpcHash128 RpcAssemblyHash => new(source.RpcAssemblyHash.High ^ 1UL, source.RpcAssemblyHash.Low);
        public string CompileTimeDescriptor => source.CompileTimeDescriptor;
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; } = source.Contracts.Select(contract =>
            subset && contract.ContractType == typeof(IJsonGateway) ? contract with
            {
                Methods = contract.Methods.Where(method => method.Name is nameof(IJsonGateway.AddAsync)
                    or nameof(IJsonGateway.NotifyAsync) or nameof(IJsonGateway.RangeAsync)).ToArray()
            } : contract).ToArray();
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => source.Services;
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => source.Codecs;
        public IReadOnlyList<IRpcGeneratedCodecFactory> ContractCodecs => source.ContractCodecs;
        public IReadOnlyList<string> Dependencies => source.Dependencies;
        public IReadOnlyList<string> ContractDependencies => source.ContractDependencies;
    }
}
