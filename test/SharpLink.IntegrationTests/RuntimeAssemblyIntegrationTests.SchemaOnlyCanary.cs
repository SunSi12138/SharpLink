using Microsoft.Extensions.DependencyInjection;
using SharpLink.DynamicClient;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test, NotInParallel]
    [Arguments("promote", true)]
    [Arguments("discard", false)]
    [Arguments("withdraw-primary", false)]
    [Arguments("withdraw-candidate", true)]
    public async Task SchemaOnlyRolloutUsesItsOwnGrantAndReconcilesBothGenerations(string decision, bool watch)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var budget = TimeSpan.FromSeconds(5);
        using var original = PluginBundle.Load("schema-only-R1");
        var loader = new SharedContractServiceLoadContext(original.ContractAssembly);
        const string service = "SharpLink.DynamicPlugin.RetiredConnectionService";
        try
        {
            var next = loader.LoadFromAssemblyPath(original.ServiceAssembly.Location);
            var second = next.GetType(service, throwOnError: true)!;
            second.GetProperty("TouchOffset")!.SetValue(null, 80);
            second.GetMethod("ReleaseDispose")!.Invoke(null, null);
            original.InvokeServiceStatic(service, "ReleaseDispose");
            Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IShutdownCleanupProbe).Assembly, out var host).Succeeded,
                "generated static host");
            Ensure(SharpLinkAssemblyManifestLoader.TryLoad(original.ContractAssembly, out var manifest).Succeeded,
                "generated plugin");
            var id = manifest!.Contracts.Single(c => c.ContractType.FullName == PublishedPluginContract).ContractId;
            await using var provider = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
            var builder = NewNStudyServer(new FixedGeneratedManifestSource([host!]), provider);
            builder.UseTcp(0, IPAddress.Loopback);
            builder.EnableSchemaIntrospection(options =>
            {
                options.Allow(id);
                options.Authorize = static identity => identity.Subject == "n-validation";
            });
            var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
            await using var server = (SharpLinkServer)builder.Build();
            RegisterSchemaPlugin(server, original);
            await server.StartAsync(ct);
            await using var client = NewSchemaCanaryClient(port);
            await client.ConnectAsync(ct);
            var api = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
            await api.PrepareAsync(budget, ct);
            var session = NStudyClientSession(client);
            var old = session.CapturePreparedRoute(id, schema: true);
            var initial = session.ContractBindOperationForDiagnostics;
            Ensure(session.PreparedBindingCount == 1 && await ReadSchemaTouchAsync(api, ct) == 41,
                "empty proxy catalog supplied only a discovered binding");
            var connection = client.GetVersionConnections().Single();
            var weight = new SharpLinkWeightedGenerationRouter();
            if (watch)
                client.WatchCanary(id, weight, connection);
            Ensure((await server.StageCanaryAsync(original.ServiceAssembly, next)).Succeeded, "publish R2");
            if (watch)
                await WaitForNStudyAsync(() => old.Candidate is not null, ct);
            else
                Ensure(await client.PrepareCanaryAsync(id, weight, ct, connection), "schema-only candidate prepared");
            var candidate = old.Candidate!;
            Ensure(old.Token != candidate.Token && old.IsOpenOn(session) && candidate.IsOpenOn(session) &&
                   candidate.Target == server.ReadVersionTarget(next, id), "two independent generation grants");
            weight.CanaryWeightPercent = 50;
            var calls = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ReadSchemaTouchAsync(api, ct)));
            Ensure(calls.Count(value => value == 41) == 10 && calls.Count(value => value == 81) == 10,
                "real 50/50 dispatch through dynamic JSON codecs");
            weight.RollbackToPrimary();
            Ensure(await ReadSchemaTouchAsync(api, ct) == 41, "local rollback");
            weight.CanaryWeightPercent = 100;
            Ensure(await ReadSchemaTouchAsync(api, ct) == 81 &&
                   session.ContractBindOperationForDiagnostics == initial + 1, "no Bind during weight changes");

            if (decision == "promote")
            {
                await CheckServerBindingPolicyAsync(server, client, api, port, id, ct);
                await CheckServerHandshakePolicyAsync(server, manifest!, port, id, old.Target, candidate.Target, ct);
                Ensure(await client.PromoteCanaryAsync(id, ct, connection), "promote discovered grant");
            }
            else if (decision == "discard")
            {
                Ensure(await client.DiscardCanaryAsync(id, ct, connection), "discard discovered grant");
            }
            else
            {
                if (watch)
                    client.WatchCanary(id, null, connection);
                var retiring = decision == "withdraw-primary" ? original.ServiceAssembly : next;
                Ensure((await server.UnregisterAssemblyAsync(retiring, budget, ct)).ReferencesReleased,
                    "withdraw generation");
            }

            var keepNew = decision is "promote" or "withdraw-primary";
            var kept = keepNew ? candidate : old;
            var retired = keepNew ? old : candidate;
            await WaitForNStudyAsync(() => !retired.IsOpenOn(session), ct);
            var fresh = await SharpLinkDynamicClient.CreateAsync(client, id, ct);
            var expected = keepNew ? 81 : 41;
            Ensure(await ReadSchemaTouchAsync(api, ct) == expected && await ReadSchemaTouchAsync(fresh, ct) == expected &&
                   ReferenceEquals(kept, session.CapturePreparedRoute(id, schema: true)) &&
                   session.ContractBindOperationForDiagnostics == initial + 1 && kept.Candidate is null &&
                   session.PreparedBindingCount == 1 && ReferenceEquals(session, NStudyClientSession(client)),
                "existing and new dynamic views reuse the kept grant on the original TCP session");
        }
        finally { loader.Unload(); }
    }

    private static SharpLinkClient NewSchemaCanaryClient(int port, NStudyHeldCompression? sender = null)
    {
        var builder = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", port)
            .DisableImplicitContractBinding().DisableRequestTimeout()
            .UseAuthenticator(SharpLinkAuthenticator.CreateClient(static _ =>
                ValueTask.FromResult<ReadOnlyMemory<byte>>(NStudyAuthenticationPayload)));
        if (sender is not null)
            builder.UseRuntime(options => options.Compression.Providers.Add(sender))
                .UseRequestCompressionPolicy(new SharpLinkCompressionSendPolicy { MinimumPayloadBytes = 4096 });
        return (SharpLinkClient)builder.BuildSchemaOnlyClient();
    }

    private static async Task<int> ReadSchemaTouchAsync(SharpLinkDynamicClient api, CancellationToken ct)
    {
        var response = await api.InvokeAsync("TouchAsync", "[1]"u8.ToArray(), cancellationToken: ct);
        return System.Text.Json.JsonSerializer.Deserialize<int>(response);
    }

    private sealed class DetachDuringBinding(ISharpLinkServer server) : ISharpLinkGenerationRouter
    {
        internal SharpLinkGenerationContext Seen;

        public bool UseCanary(in SharpLinkGenerationContext context)
        {
            Seen = context;
            server.SetCanaryRouter(context.ContractId, null);
            return true;
        }
    }

    private static async Task CheckServerHandshakePolicyAsync(ISharpLinkServer server,
        ISharpLinkGeneratedAssemblyManifest manifest, int port, long id, VersionTarget primary,
        VersionTarget candidate, CancellationToken ct)
    {
        var source = new FixedGeneratedManifestSource([manifest]);
        var contract = manifest.Contracts.Single(c => c.ContractId == id).ContractType;
        async Task CheckGrantAsync(VersionTarget target)
        {
            // A separate client explicitly declares one generated contract in the handshake.
            await using var caller = NewNStudyClient(source, port, memoryName: null, configure: builder =>
                typeof(SharpLinkClientBuilder).GetMethod(nameof(SharpLinkClientBuilder.RequireContract))!
                    .MakeGenericMethod(contract).Invoke(builder, null));
            await caller.ConnectAsync(ct);
            var session = NStudyClientSession(caller);
            var grant = session.CapturePreparedRoute(id);
            Ensure(grant.FromHandshake && grant.Target == target &&
                   session.ContractBindOperationForDiagnostics == 0, "the initial handshake owns the decision");
        }

        server.SetCanaryRouter(id, new SharpLinkWeightedGenerationRouter(100));
        try
        {
            await CheckGrantAsync(candidate);
            var detach = new DetachDuringBinding(server);
            server.SetCanaryRouter(id, detach);
            await CheckGrantAsync(primary);
            Ensure(detach.Seen == new SharpLinkGenerationContext(id, 0, null, primary.Publication, candidate.Publication),
                "detaching inside a policy callback invalidates its stale decision before the grant");
        }
        finally { server.SetCanaryRouter(id, null); }
    }

    private static async Task CheckServerBindingPolicyAsync(ISharpLinkServer server, SharpLinkClient established,
        SharpLinkDynamicClient active, int port, long id, CancellationToken ct)
    {
        var policy = new SharpLinkWeightedGenerationRouter(100);
        server.SetCanaryRouter(id, policy);
        var prior = NStudyClientSession(established);
        try
        {
            await using var first = NewSchemaCanaryClient(port);
            await first.ConnectAsync(ct);
            var pinned = await SharpLinkDynamicClient.CreateAsync(first, id, ct);
            Ensure(await ReadSchemaTouchAsync(pinned, ct) == 81, "new unqualified binding selected R2");
            policy.RollbackToPrimary();
            await using var second = NewSchemaCanaryClient(port);
            await second.ConnectAsync(ct);
            var primary = await SharpLinkDynamicClient.CreateAsync(second, id, ct);
            Ensure(await ReadSchemaTouchAsync(primary, ct) == 41 && await ReadSchemaTouchAsync(pinned, ct) == 81 &&
                   await ReadSchemaTouchAsync(active, ct) == 81 && ReferenceEquals(prior, NStudyClientSession(established)),
                "server requests affect new grants only, both existing sessions remain pinned");
            Ensure(await second.PrepareCanaryAsync(id, new SharpLinkWeightedGenerationRouter(100), ct) &&
                   await ReadSchemaTouchAsync(primary, ct) == 81, "exact client choice overrides the Bind policy");
        }
        finally { server.SetCanaryRouter(id, null); }
    }
}
