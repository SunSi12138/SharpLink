using System.Text;
using System.Text.Json;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    private const string MountedQuotes = "SharpLink.IntegrationTests.IJsonGateway";
    private const string MountedTouch = """
        {"jsonrpc":"2.0","id":1,"method":"SharpLink.DynamicPlugin.IRetiredConnectionService.TouchAsync","params":{"value":2}}
        """;
    private const string MountList = """{"jsonrpc":"2.0","id":2,"method":"sharplink.schema.list"}""";

    [Test, NotInParallel]
    public async Task JsonGatewayMountFollowsAuthorizedTcpPublicationsWithoutLocalContractRegistration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var plugin = PluginBundle.Load("mounted-schema");
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(plugin.ContractAssembly, out var manifest).Succeeded,
            "load the plugin contract on the server");
        var id = manifest!.Contracts.Single(c => c.ContractName == PublishedPluginContract).ContractId;
        Ensure(SharpLinkAssemblyManifestLoader.TryLoad(typeof(IJsonGateway).Assembly, out var host).Succeeded,
            "load static host contracts");
        var service = new JsonGateway();
        using var resume = new ManualResetEventSlim(initialState: true);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await DynamicHarness.CreateAsync(
            configureClient: client => client.UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
                .UseAuthenticator(SharpLinkAuthenticator.CreateClient(
                    static _ => ValueTask.FromResult<ReadOnlyMemory<byte>>("reader"u8.ToArray()))),
            configureServer: server =>
            {
                server.UseGeneratedManifestSource(new FixedGeneratedManifestSource([host!]))
                    .ReplaceService<IJsonGateway>(service);
                server.RequireAuthentication().UseAuthenticator(SharpLinkAuthenticator.CreateServer(
                    static (request, _) => ValueTask.FromResult(request.Payload.Span.SequenceEqual("reader"u8)
                        ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("reader"))
                        : SharpLinkAuthenticationResult.Reject())));
                server.EnableSchemaIntrospection(options =>
                {
                    options.Authorize = identity =>
                    {
                        if (!resume.IsSet)
                        {
                            paused.TrySetResult();
                            resume.Wait(ct);
                        }
                        return identity.Subject == "reader";
                    };
                    options.Allow<IJsonGateway>();
                    options.Allow(id);
                });
            });

        await VerifyMountConflictsAsync(harness.Client, ct);
        var allow = false;
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions
        {
            EnableSchemaIntrospection = true,
            ForwardedMetadataKeys = ["tag"],
            Authorize = (_, method) => method != PublishedPluginContract + ".TouchAsync" || allow
        });
        string[] rules = [MountedQuotes, "SharpLink.DynamicPlugin.*"];
        await gateway.MountSchemasAsync(harness.Client, rules, ct);
        rules[1] = "Changed.After.Mount";
        await ExpectCatalogAsync(false);
        var label = await SendAsync("""
            {"jsonrpc":"2.0","id":3,"method":"SharpLink.IntegrationTests.IJsonGateway.LabelAsync",
             "params":{"number":7,"value":"abc"},"_meta":{"X-SharpLink-Meta-Tag":"gateway"}}
            """);
        Ensure(label.GetProperty("result").GetString() == "abc/7/reader/gateway",
            "the native hop carries its own identity and the external metadata");
        var filtered = await SendAsync("""
            {"jsonrpc":"2.0","id":4,"method":"SharpLink.IntegrationTests.IJsonGateway.LabelAsync",
             "params":{"number":7,"value":"abc"},"_meta":{"X-SharpLink-Meta-Other":"private"}}
            """);
        Ensure(filtered.GetProperty("result").GetString() == "abc/7/reader/",
            "unlisted metadata must stay at the gateway");
        // A local observer update is not a remote publication.
        var native = (SharpLinkClient)harness.Client;
        var before = native.SchemaCatalogChanged;
        var quotesId = host!.Contracts.Single(c => c.ContractName == MountedQuotes).ContractId;
        harness.Client.WatchCanary(quotesId, null);
        Ensure(!before.IsCompleted && ReferenceEquals(before, native.SchemaCatalogChanged),
            "stopping a canary must not revoke the schema catalog");
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.HeldLabel = held;
        var pending = SendAsync("""
            {"jsonrpc":"2.0","id":4,"method":"SharpLink.IntegrationTests.IJsonGateway.LabelAsync","params":["abc",7]}
            """);
        try
        {
            await service.Started.Task.WaitAsync(ct);
            // Pause the next upstream inventory reply while the gateway takes a
            // second request for an unchanged owner on the original connection.
            Task<JsonElement> unchanged;
            resume.Reset();
            var addition = AddPluginAsync(plugin);
            try
            {
                await paused.Task.WaitAsync(ct);
                Ensure(before.IsCompleted, "the server manifest must wake the gateway");
                var listing = (await SendAsync("""
                    {"jsonrpc":"2.0","id":8,"method":"sharplink.schema.list"}
                    """)).GetProperty("result");
                Ensure(listing.EnumerateArray().Any(name => name.ValueEquals(MountedQuotes)),
                    "a pending refresh must not hide unrelated contracts");
                unchanged = SendAsync("""
                    {"jsonrpc":"2.0","id":7,"method":"SharpLink.IntegrationTests.IJsonGateway.AddAsync","params":[20,22]}
                    """);
            }
            finally { resume.Set(); }
            Ensure((await unchanged).GetProperty("result").GetInt32() == 42,
                "a pending refresh must not revoke unrelated routes");
            await addition;
            Ensure(Error(await SendAsync(MountedTouch)) == -32007, "mounted methods still pass gateway authorization");
            allow = true;
            Ensure((await SendAsync(MountedTouch)).GetProperty("result").GetInt32() == 42,
                "a newly published route is callable over the existing connection");
        }
        finally { held.TrySetResult("first generation"); }
        Ensure((await pending).GetProperty("result").GetString() == "first generation",
            "an in-flight invocation retained its original route during publication");

        var waiting = SendAsync("""
            {"jsonrpc":"2.0","id":5,"method":"SharpLink.IntegrationTests.IJsonGateway.WaitAsync"}
            """);
        await gateway.HandleMessageAsync("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":5}}"""u8.ToArray(), ct);
        Ensure(Error(await waiting) == -32001, "mounted requests remain cancellable");
        var expired = await SendAsync("""
            {"jsonrpc":"2.0","id":6,"method":"SharpLink.IntegrationTests.IJsonGateway.WaitAsync","_meta":{"timeoutMs":100}}
            """);
        Ensure(Error(expired) == -32002, "mounted requests respect the caller's budget");

        await UnregisterSchemaPluginAsync(harness.Server, plugin, ct);
        await ExpectCatalogAsync(false);
        Ensure(Error(await SendAsync(MountedTouch)) == -32601, "retired route was withdrawn");
        using var replacement = PluginBundle.Load("remounted-schema");
        await AddPluginAsync(replacement);
        Ensure((await SendAsync(MountedTouch)).GetProperty("result").GetInt32() == 42,
            "a new registration can be called without restarting or remounting the gateway");
        await UnregisterSchemaPluginAsync(harness.Server, replacement, ct);
        await ExpectCatalogAsync(false);

        async Task AddPluginAsync(PluginBundle bundle)
        {
            bundle.InvokeServiceStatic("SharpLink.DynamicPlugin.RetiredConnectionService", "ReleaseDispose");
            RegisterSchemaPlugin(harness.Server, bundle);
            await ExpectCatalogAsync(true);
        }

        async Task ExpectCatalogAsync(bool present)
        {
            while (true)
            {
                var names = (await SendAsync(MountList)).GetProperty("result").EnumerateArray()
                    .Select(item => item.GetString()).ToArray();
                if (names.Contains(MountedQuotes) && names.Contains(PublishedPluginContract) == present) return;
                await Task.Delay(20, ct);
            }
        }

        async Task<JsonElement> SendAsync(string message)
        {
            var reply = await gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(message), ct);
            using var document = JsonDocument.Parse(reply!);
            return document.RootElement.Clone();
        }

        static int Error(JsonElement reply) => reply.GetProperty("error").GetProperty("code").GetInt32();
    }

    private static async Task VerifyMountConflictsAsync(ISharpLinkClient client, CancellationToken ct)
    {
        await using var gateway = new JsonRpcBridgeDispatcher(new JsonRpcBridgeOptions { EnableSchemaIntrospection = true });
        var local = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<IJsonGateway>());
        gateway.RegisterContract(local with { ContractName = MountedQuotes },
            new Dictionary<string, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>>());
        foreach (var rule in new[] { "*", ".*", "SharpLink.*.IJsonGateway", MountedQuotes })
        {
            try
            {
                await gateway.MountSchemasAsync(client, [rule], ct);
                throw new InvalidOperationException("Invalid or conflicting mount was accepted.");
            }
            catch (ArgumentException) { }
        }
        await gateway.MountSchemasAsync(client, ["SharpLink.Integration.*"], ct);
        var reply = await gateway.HandleMessageAsync("""
            {"jsonrpc":"2.0","id":1,"method":"SharpLink.IntegrationTests.IJsonGateway.AddAsync","params":[1,2]}
            """u8.ToArray(), ct);
        using var document = JsonDocument.Parse(reply!);
        Ensure(document.RootElement.GetProperty("error").GetProperty("code").GetInt32() == -32601,
            "a namespace prefix must end at a dot, and conflicting mounts must never publish partial routes");
    }
}
