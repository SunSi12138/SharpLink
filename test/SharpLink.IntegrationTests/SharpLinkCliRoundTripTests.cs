using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using SharpLink.Schema;
using CliProgram = SharpLink.Cli.Program;

namespace SharpLink.IntegrationTests;

public sealed record CliTiny(int A, int B, long Timestamp);
public sealed record CliOrder(long Id, string Customer, double Total, string[] Items);
public sealed record CliBulk(long Seq, string Tag, byte[] Payload);

[RpcCodecAdapter(typeof(SharpPackRpcCodecAdapter))]
public sealed class CliSidecar
{
    public string Code { get; set; } = "";
    public CliState State { get; set; }
    public int set_Optional;
    public int? Optional;
    public Dictionary<string, string?> Labels { get; set; } = [];
    public string[] Items { get; set; } = [];
    public byte[] Data { get; set; } = [];
}

[RpcContract, SharpLinkDiscoverable]
public interface ICliRoundTrip : IService
{
    [NonCancellable] ValueTask<CliTiny> TinyAsync(CliTiny data);
    [NonCancellable] ValueTask<CliOrder> OrderAsync(CliOrder data);
    [NonCancellable] ValueTask<CliBulk> BulkAsync(CliBulk file);
    [NonCancellable] ValueTask<CliState> StateAsync(CliState state);
    [NonCancellable] ValueTask<CliSidecar> PackedAsync(CliSidecar data);
    [NonCancellable] ValueTask<CliProduct> ProductAsync(CliProduct product);
}

[RpcContract, SharpLinkDiscoverable]
public interface ICliSibling : IService
{
    [NonCancellable] ValueTask<CliState> StateAsync(CliState state);
}

[NotInParallel]
public sealed class SharpLinkCliRoundTripTests
{
    private sealed class Store : ICliRoundTrip, ICliSibling
    {
        public int Calls;

        public ValueTask<CliTiny> TinyAsync(CliTiny data)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult(data with { A = data.A + data.B });
        }

        public ValueTask<CliOrder> OrderAsync(CliOrder data)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult(data with { Total = data.Total * data.Items.Length });
        }

        public ValueTask<CliBulk> BulkAsync(CliBulk file)
        {
            Interlocked.Increment(ref Calls);
            Array.Reverse(file.Payload);
            return ValueTask.FromResult(file with { Seq = file.Seq + 1 });
        }

        public ValueTask<CliProduct> ProductAsync(CliProduct product)
        {
            Interlocked.Increment(ref Calls);
            if (product.Label == "unset" ? product.State is not null : product.State != CliState.Complete)
                throw new InvalidOperationException("Incorrect nullable enum on the server.");
            return ValueTask.FromResult(product);
        }

        public ValueTask<CliSidecar> PackedAsync(CliSidecar data)
        {
            Interlocked.Increment(ref Calls);
            data.Optional = data.Items.Length;
            return ValueTask.FromResult(data);
        }

        public ValueTask<CliState> StateAsync(CliState state)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult(state);
        }
    }

    [Test]
    public async Task DiscoveryProjectsMethodsAndReachableTypesForNativeAndGatewayClients()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var pipe = "n5-view-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).Gateway("web")
            .AllowAnonymous("api", "web").AllowDiscovery("api", "web").Build();
        var exposure = Expose.On("api", "web").RequireMethodScope(nameof(ICliRoundTrip.TinyAsync), "private");
        await using var service = await server.CreateServiceAsync<ICliRoundTrip>(new Store(), exposure, ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("hub", ct);
        var entry = (await session.ListSchemasAsync(ct)).Single();
        var doc = await session.GetSchemaAsync(entry.ContractId, ct);
        if (doc.Entry != entry || entry.PublisherEpoch != server.PublisherEpoch || entry.CatalogRevision <= 0)
            throw new InvalidDataException("The catalog identity was lost.");
        Verify(doc.Utf8Json.Span);
        var dynamicClient = SharpLink.DynamicClient.SharpLinkDynamicClient.Create(session, doc);
        await dynamicClient.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var state = await dynamicClient.InvokeAsync(nameof(ICliRoundTrip.StateAsync), "[0]"u8.ToArray(), cancellationToken: ct);
        if (state.Length == 0) throw new InvalidDataException("Projected method invocation failed.");
        await using var gateway = new SharpLink.Interop.JsonRpc.JsonRpcBridgeDispatcher(new() { EnableSchemaIntrospection = true });
        gateway.RegisterService(service, "web");
        var reply = await gateway.HandleMessageAsync(
            """{"jsonrpc":"2.0","id":1,"method":"sharplink.schema.get","params":{"contract":"ICliRoundTrip"}}"""u8.ToArray(), ct);
        using var parsed = JsonDocument.Parse(reply!);
        Verify(Encoding.UTF8.GetBytes(parsed.RootElement.GetProperty("result").GetRawText()));
        foreach (var (label, value) in new[] { ("unset", "null"), ("done", "18446744073709551615") })
        {
            var product = $$$"""{"Label":"{{{label}}}","Count":17,"get_Count":42,"Tags":null,"State":{{{value}}},"Bytes":"AP8="}""";
            var args = $$$"""{"product":{{{product}}}}""";
            var native = await dynamicClient.InvokeAsync(nameof(ICliRoundTrip.ProductAsync), Encoding.UTF8.GetBytes(args),
                cancellationToken: ct);
            var request = $$$"""{"jsonrpc":"2.0","id":2,"method":"ICliRoundTrip.ProductAsync","params":{{{args}}}}""";
            var remote = await gateway.HandleMessageAsync(Encoding.UTF8.GetBytes(request), ct);
            using var expected = JsonDocument.Parse(product);
            using var actual = JsonDocument.Parse(native);
            using var jsonRpc = JsonDocument.Parse(remote!);
            if (!JsonElement.DeepEquals(expected.RootElement, actual.RootElement) ||
                !JsonElement.DeepEquals(expected.RootElement, jsonRpc.RootElement.GetProperty("result")))
                throw new InvalidDataException("The projected product changed during a round trip.");
        }

        await service.ReplaceServiceAsync(new Store(), cancellationToken: ct);
        var updated = (await session.ListSchemasAsync(ct)).Single();
        if (updated.CatalogRevision <= entry.CatalogRevision || updated.PublisherEpoch != entry.PublisherEpoch)
            throw new InvalidDataException("Replacement did not advance the catalog revision.");

        static void Verify(ReadOnlySpan<byte> bytes)
        {
            var schema = SharpLink.Schema.SharpLinkSchemaCodec.Decode(bytes);
            if (schema.Methods.Count != 5 || schema.Methods.Any(m => m.Name == nameof(ICliRoundTrip.TinyAsync)) ||
                schema.Types.Any(t => t.Name.Contains(nameof(CliTiny), StringComparison.Ordinal)))
                throw new InvalidDataException("Unauthorized method or DTO leaked through discovery.");
        }
    }

    [Test]
    public async Task PullBuildAndInvokeRemoteServiceWithoutProducerAssembly()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var store = new Store();
        await using var server = Publisher().Build();
        await using var service = await server.CreateServiceAsync<ICliRoundTrip>(store, Expose.On("cli"), ct);
        await using var sibling = await server.CreateServiceAsync<ICliSibling>(store, Expose.On("cli"), ct);
        await server.StartAsync(ct);
        var endpoint = (IPEndPoint)server.GetLocalEndPoint("cli")!;
        var directory = Directory.CreateTempSubdirectory("sl-cli-").FullName;
        var variable = "SL_CLI_TEST_" + Guid.NewGuid().ToString("N");
        try
        {
            Environment.SetEnvironmentVariable(variable, "cli-loopback");
            using var error = new StringWriter();
            var exit = await CliProgram.RunAsync(["pull", endpoint.ToString(), typeof(ICliRoundTrip).FullName!,
                "--auth-env", variable, "--output", Path.Combine(directory, "Contract.cs")],
                TextWriter.Null, error, ct);
            if (exit != 0) throw new InvalidOperationException(error.ToString());

            // Compile the pulled declarations and a trusted test driver with one sibling contract.
            // Neither a producer reference nor a package source is available to the consumer.
            PrepareConsumer(directory);
            await DotnetAsync(directory, ct, "restore", "Probe.csproj", "--configfile", "NuGet.Config",
                "--disable-build-servers", "--disable-parallel");
            await DotnetAsync(directory, ct, "build", "Probe.csproj", "-c", "Release", "--no-restore",
                "--disable-build-servers", "-m:1", "--tl:off", "-flp:logfile=build.log;verbosity=minimal");
            await DotnetAsync(directory, ct, Path.Combine("bin", "Release", "net10.0", "SharpLink.IntegrationTests.dll"),
                endpoint.Port.ToString(CultureInfo.InvariantCulture));
            if (Volatile.Read(ref store.Calls) != 7)
                throw new InvalidOperationException("The generated proxy did not issue all seven calls.");
            var hash = await File.ReadAllTextAsync(Path.Combine(directory, "fingerprint.txt"), ct);
            await PullAssemblyAsync(store, variable, new RpcHash128(
                ulong.Parse(hash[..16], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                ulong.Parse(hash[16..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)), ct);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static SharpLinkNodeBuilder Publisher()
        => SharpLinkNode.CreateBuilder()
            .ListenTcp("cli", IPAddress.Loopback, 0)
            .AllowDiscovery("cli")
            .Authenticate("cli", SharpLinkAuthenticator.CreateServer(static (request, _) =>
                ValueTask.FromResult(request.Payload.Span.SequenceEqual("cli-loopback"u8)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("cli"))
                    : SharpLinkAuthenticationResult.Reject())));

    private static async Task PullAssemblyAsync(Store store, string variable, RpcHash128 hash, CancellationToken ct)
    {
        // Publish only this pair, with the fingerprint independently calculated by the consumer's
        // generator. The test assembly itself has other unrelated, deliberately hidden contracts.
        var original = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().OfType<ISharpLinkGeneratedSchemaManifest>()
            .Single(item => item.OwnerAssembly == typeof(ICliRoundTrip).Assembly);
        await using var server = Publisher().UseGeneratedManifests([new PairManifest(original, hash)]).Build();
        await using var service = await server.CreateServiceAsync<ICliRoundTrip>(store, Expose.On("cli"), ct);
        await using var sibling = await server.CreateServiceAsync<ICliSibling>(store, Expose.On("cli"), ct);
        await server.StartAsync(ct);
        var endpoint = (IPEndPoint)server.GetLocalEndPoint("cli")!;
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await CliProgram.RunAsync(["pull", endpoint.ToString(), typeof(ICliRoundTrip).FullName!,
            "--auth-env", variable, "--assembly"], output, error, ct);
        var source = output.ToString();
        if (exit != 0 || !source.Contains("interface ICliSibling", StringComparison.Ordinal) ||
            !source.Contains("interface ICliRoundTrip", StringComparison.Ordinal) ||
            !source.Contains("global::SharpLink.IntegrationTests.CliState? State", StringComparison.Ordinal) ||
            source.Split("public enum CliState", StringSplitOptions.None).Length != 2)
            throw new InvalidOperationException($"Expected two contracts with one shared enum. {error}");
    }

    [Test]
    [Arguments("get", true)]
    [Arguments("get", false)]
    [Arguments("pull", true)]
    [Arguments("pull", false)]
    public async Task OnlineExportRejectsStaleDocumentBeforeReplacingDestination(string command, bool byId)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var original = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().OfType<ISharpLinkGeneratedSchemaManifest>()
            .Single(item => item.OwnerAssembly == typeof(ICliSibling).Assembly);
        var hash = original.RpcAssemblyHash;
        var manifest = new PairManifest(original, hash);
        var current = original.GetSchemaWithEnumMembers(typeof(ICliSibling)).ToArray();
        var stale = SharpLinkSchemaCodec.Encode(SharpLinkSchemaCodec.Decode(current) with
        {
            AssemblyHash = new RpcHash128(hash.High ^ 1, hash.Low)
        });
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("cli", IPAddress.Loopback, 0)
            .AllowAnonymous("cli").AllowDiscovery("cli").UseGeneratedManifests([manifest]).Build();
        var store = new Store();
        await using var service = await server.CreateServiceAsync<ICliSibling>(store, Expose.On("cli"), ct);
        await using var primary = await server.CreateServiceAsync<ICliRoundTrip>(store, Expose.On("cli"), ct);
        await server.StartAsync(ct);
        var endpoint = (IPEndPoint)server.GetLocalEndPoint("cli")!;
        var contract = manifest.Contracts.Single(item => item.ContractType == typeof(ICliSibling));
        var selection = byId ? contract.ContractId.ToString(CultureInfo.InvariantCulture) : contract.ContractName;
        var directory = Directory.CreateTempSubdirectory("sl-cli-owner-");
        try
        {
            var destination = Path.Combine(directory.FullName, command == "get" ? "schema.json" : "Contract.cs");
            byte[] keep = [0xff, 0x00, 0x42];
            await File.WriteAllBytesAsync(destination, keep, ct);
            if (!byId) manifest.SiblingReplies.Enqueue(current);
            manifest.SiblingReplies.Enqueue(stale);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var exit = await CliProgram.RunAsync([command, endpoint.ToString(), selection, "--force", "--output", destination],
                output, error, ct);
            if (exit != 2 || output.ToString().Length != 0 || !error.ToString().Contains("assemblyHash", StringComparison.Ordinal)
                || !await PreservedAsync())
                throw new InvalidOperationException($"Stale {command} export did not preserve the destination. Exit {exit}, {error}");
            if (command != "pull") return;

            var selected = manifest.Contracts.Single(item => item.ContractType == typeof(ICliRoundTrip));
            var target = byId ? selected.ContractId.ToString(CultureInfo.InvariantCulture) : selected.ContractName;
            var siblingId = contract.ContractId.ToString(CultureInfo.InvariantCulture);
            await RejectAssemblyAsync(stale, 2, "Check assemblyHash.");
            await RejectAssemblyAsync(Change(doc => doc["contractId"] = selected.ContractId), 2, "Check contractId.");
            await RejectAssemblyAsync(Change(doc => doc["contractName"] = "private-value"), 2, "Check contractName.");
            await RejectAssemblyAsync(Change(doc =>
            {
                doc["types"]![0]!["name"] = "private-value";
                doc["types"]![0]!["elementTypeIndex"] = int.MaxValue;
            }), 4, "(ProtocolViolation) Check types[0].");
            await RejectAssemblyAsync("private-value"u8.ToArray(), 4, "(ProtocolViolation) Check $.");
            await RejectAssemblyAsync([], 4, "(NotFound)");

            byte[] Change(Action<JsonNode> edit)
            {
                var doc = JsonNode.Parse(current)!;
                edit(doc);
                return Encoding.UTF8.GetBytes(doc.ToJsonString());
            }

            async Task<bool> PreservedAsync()
                => (await File.ReadAllBytesAsync(destination, ct)).SequenceEqual(keep) && directory.GetFiles().Length == 1;

            async Task RejectAssemblyAsync(byte[] reply, int expected, string detail)
            {
                // List sees both contracts. Only the sibling's subsequent Get changes or disappears.
                manifest.SiblingReplies.Enqueue(current);
                manifest.SiblingReplies.Enqueue(reply);
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var code = await CliProgram.RunAsync(["pull", endpoint.ToString(), target, "--assembly", "--verbose",
                    "--force", "--output", destination], stdout, stderr, ct);
                var diagnostic = stderr.ToString();
                if (code != expected || stdout.ToString().Length != 0 || !manifest.SiblingReplies.IsEmpty ||
                    !diagnostic.TrimEnd().EndsWith($"{detail} Contract {siblingId}.", StringComparison.Ordinal) ||
                    diagnostic.Contains("private-value", StringComparison.Ordinal) || !await PreservedAsync())
                    throw new InvalidOperationException($"Expected sibling failure {detail} with intact output. Exit {code}, {stderr}");
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class PairManifest(ISharpLinkGeneratedSchemaManifest original, RpcHash128 hash)
        : ISharpLinkGeneratedSchemaManifest
    {
        public int ApiVersion => original.ApiVersion;
        public int ProtocolVersion => original.ProtocolVersion;
        public string GeneratorVersion => original.GeneratorVersion;
        public System.Reflection.Assembly OwnerAssembly => original.OwnerAssembly;
        public RpcHash128 RpcAssemblyHash => hash;
        public string CompileTimeDescriptor => original.CompileTimeDescriptor;
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; } = original.Contracts.Where(c =>
            c.ContractType == typeof(ICliRoundTrip) || c.ContractType == typeof(ICliSibling)).ToArray();
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => [];
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => original.Codecs;
        public IReadOnlyList<IRpcGeneratedCodecFactory> ContractCodecs => original.ContractCodecs;
        public IReadOnlyList<string> Dependencies => original.Dependencies;
        public IReadOnlyList<string> ContractDependencies => original.ContractDependencies;
        public ReadOnlySpan<byte> GetSchema(Type type) => WithOwner(original.GetSchema(type));
        internal ConcurrentQueue<byte[]> SiblingReplies { get; } = new();
        public ReadOnlySpan<byte> GetSchemaWithEnumMembers(Type type)
            => type == typeof(ICliSibling) && SiblingReplies.TryDequeue(out var reply)
                ? reply : WithOwner(original.GetSchemaWithEnumMembers(type));

        // The published pair has a different fingerprint from the complete test assembly.
        private ReadOnlySpan<byte> WithOwner(ReadOnlySpan<byte> bytes)
            => bytes.IsEmpty ? default : SharpLinkSchemaCodec.Encode(
                SharpLinkSchemaCodec.Decode(bytes) with { AssemblyHash = hash });
    }

    private static void PrepareConsumer(string directory)
    {
        var refs = Directory.CreateDirectory(Path.Combine(directory, "refs")).FullName;
        // This offline probe uses file references. Copy the DiagnosticSource runtime
        // asset selected by Logging.Abstractions too, since net10 ships an older assembly.
        foreach (var name in new[] { "SharpLink.Abstractions", "SharpLink.Client", "SharpLink.Runtime", "SharpLink.Sdk",
            "SharpLink.Server", "Microsoft.Extensions.DependencyInjection", "System.Threading.RateLimiting",
            "System.Diagnostics.DiagnosticSource",
            "Microsoft.Extensions.DependencyInjection.Abstractions", "Microsoft.Extensions.Logging.Abstractions" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, name + ".dll"), Path.Combine(refs, name + ".dll"));

        foreach (var assembly in new[] { typeof(SharpPackRpcCodecAdapter).Assembly, typeof(SharpPackFormatter<>).Assembly,
            typeof(SharpPackableAttribute).Assembly }.Distinct())
            File.Copy(assembly.Location, Path.Combine(refs, Path.GetFileName(assembly.Location)));

        var analyzers = Directory.CreateDirectory(Path.Combine(directory, "analyzers")).FullName;
        var source = Path.Combine(BuildPaths.SourceRoot(), "src", "SharpLink.Generator");
        var output = Path.Combine(Path.GetDirectoryName(BuildPaths.Output("SharpLink.Generator", "src"))!, "netstandard2.0");
        var closure = XDocument.Load(Path.Combine(source, "SharpLink.Generator.AnalyzerDependencies.props"));
        foreach (var name in closure.Descendants("_SharpLinkAnalyzerDependencyName")
            .SelectMany(node => node.Attribute("Include")!.Value.Split(';')).Append("SharpLink.Generator"))
            File.Copy(Path.Combine(output, name + ".dll"), Path.Combine(analyzers, name + ".dll"));

        File.WriteAllText(Path.Combine(directory, "NuGet.Config"),
            "<configuration><packageSources><clear /></packageSources></configuration>");
        File.WriteAllText(Path.Combine(directory, "Probe.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <AssemblyName>SharpLink.IntegrationTests</AssemblyName>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <UseSharedCompilation>false</UseSharedCompilation>
                <UseAppHost>false</UseAppHost>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="refs/*.dll" />
                <Analyzer Include="analyzers/*.dll" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "Sibling.cs"), """
            using SharpLink.Sdk;
            namespace SharpLink.IntegrationTests;
            [RpcContract]
            public interface ICliSibling : IService
            {
                [NonCancellable] ValueTask<CliState> StateAsync(CliState state);
            }
            """);
        File.WriteAllText(Path.Combine(directory, "Program.cs"), """
            using SharpLink.Abstractions;
            using SharpLink;
            using SharpLink.IntegrationTests;
            using SharpLink.Abstractions.Generated;

            var stage = "manifest";
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            using var watchdog = guard.Token.Register(() => Environment.FailFast($"Generated CLI probe stalled in {stage}"));
            var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
                .Single(item => item.OwnerAssembly == typeof(ICliRoundTrip).Assembly);
            File.WriteAllText("fingerprint.txt", manifest.RpcAssemblyHash.ToString());

            stage = "open session";
            await using var client = SharpLinkNode.CreateBuilder()
                .DialTcp("server", "127.0.0.1", int.Parse(args[0], System.Globalization.CultureInfo.InvariantCulture))
                .UseCredentials("server", SharpLinkAuthenticator.CreateClient(static _ =>
                    ValueTask.FromResult<ReadOnlyMemory<byte>>("cli-loopback"u8.ToArray())))
                .Build();
            await client.StartAsync(guard.Token);
            await using var session = await client.OpenSessionAsync("server", guard.Token);
            stage = "prepare";
            var handle = session.CreateProxy<ICliRoundTrip>();
            await handle.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
            var proxy = handle.Service;
            stage = "Tiny";
            var tiny = await proxy.TinyAsync(new CliTiny { A = 42, B = 99, Timestamp = 1735344000000L });
            if (tiny.A != 141 || tiny.B != 99 || tiny.Timestamp != 1735344000000L) throw new Exception("tiny");
            var items = Enumerable.Range(0, 10).Select(i => "茶" + i).ToArray();
            stage = "Order";
            var order = await proxy.OrderAsync(new CliOrder { Id = 17, Customer = "R", Total = 2.5, Items = items });
            if (order.Id != 17 || order.Customer != "R" || order.Total != 25 || !order.Items.SequenceEqual(items))
                throw new Exception("order");
            var bytes = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();
            stage = "Bulk";
            var bulk = await proxy.BulkAsync(file: new CliBulk { Seq = 777, Tag = "sample", Payload = bytes });
            if (bulk.Seq != 778 || bulk.Tag != "sample" || !bulk.Payload.SequenceEqual(bytes.Reverse()))
                throw new Exception("bulk");
            stage = "State";
            if (await proxy.StateAsync(CliState.Complete) != CliState.Complete) throw new Exception("enum");
            stage = "Product";
            var unset = await proxy.ProductAsync(new CliProduct { Label = "unset", State = null });
            var complete = await proxy.ProductAsync(new CliProduct
            {
                Label = "done", Count = 17, get_Count = 42, State = CliState.Complete, Bytes = [0, 255]
            });
            if (unset.Label != "unset" || unset.State != null || complete.Label != "done" ||
                complete.State != CliState.Complete || complete.Count != 17 || complete.get_Count != 42 ||
                complete.Bytes is not [0, 255]) throw new Exception("product");
            stage = "Packed";
            var packed = await proxy.PackedAsync(new CliSidecar
            {
                Code = "备货", State = CliState.Complete, Items = items, set_Optional = 23, Data = [0, 255],
                Labels = new() { ["sku"] = "A", ["note"] = null }
            });
            if (packed.Code != "备货" || packed.State != CliState.Complete || packed.Optional != 10 || packed.Labels["note"] != null ||
                packed.Labels["sku"] != "A" || packed.set_Optional != 23 || !packed.Items.SequenceEqual(items) ||
                packed.Data is not [0, 255]) throw new Exception("sidecar");
            stage = "drain";
            await session.InitiateGoAwayAsync(cancellationToken: guard.Token);
            """);
    }

    private static async Task DotnetAsync(string directory, CancellationToken ct, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Unable to start .NET.");
        var output = child.StandardOutput.ReadToEndAsync(ct);
        var error = child.StandardError.ReadToEndAsync(ct);
        try { await child.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        await Task.WhenAll(output, error);
        if (child.ExitCode == 0) return;

        var diagnostics = $"{await output}\n{await error}".Trim();
        var log = Path.Combine(directory, "build.log");
        if (diagnostics.Length == 0 && arguments[0] == "build" && File.Exists(log))
            diagnostics = (await File.ReadAllTextAsync(log, CancellationToken.None)).Trim();
        if (diagnostics.Length == 0) diagnostics = "No diagnostics were emitted.";
        throw new InvalidOperationException(
            $"Consumer dotnet {arguments[0]} (PID {child.Id}) exited {child.ExitCode}. {diagnostics}");
    }
}
