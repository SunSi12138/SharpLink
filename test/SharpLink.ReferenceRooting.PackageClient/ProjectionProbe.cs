using System.Reflection;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Abstractions.Generated;
using SharpLink.ReferenceRooting.PackageContracts;

namespace SharpLink.ReferenceRooting.PackageClient;

// This is a package consumer. Inspect the Proxy and Stub emitted into the contracts DLL,
// then call the internal implementation exported by the separate services DLL.
internal static class ProjectionProbe
{
    internal static async Task RunAsync(ISharpLinkClient client, CancellationToken token)
    {
        var owner = typeof(IReferencedPackageService).Assembly;
        var locator = owner.GetCustomAttribute<SharpLinkGeneratedAssemblyManifestAttribute>();
        if (locator is not { ApiVersion: 7, ProtocolVersion: 4, SchemaVersion: 1,
                AbiIdentity: "sharplink-5.0-api7-protocol4-schema-v1" } ||
            locator.ManifestType.Assembly != owner || string.IsNullOrWhiteSpace(locator.GeneratorVersion) ||
            owner.GetReferencedAssemblies().Any(a => a.Name is "SharpLink.Runtime" or "SharpLink.Generator" ||
                a.Name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)))
            throw new InvalidOperationException("Unexpected packaged ABI or runtime dependencies.");

        var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot().Single(m => m.OwnerAssembly == owner);
        var contract = manifest.Contracts.Single();
        var stub = contract.StubFactory(client.RuntimeContext.Codecs);
        var channel = new ProjectionChannel(client.CreateContractChannel(client.GetLocalContract<IReferencedPackageService>()), token);
        await channel.PrepareAsync(TimeSpan.FromSeconds(5), token);
        var proxy = (IReferencedPackageService)contract.ProxyFactory(channel, client.RuntimeContext.Codecs);
        await ExerciseAsync(proxy, channel, token);
        await channel.CheckStreamIdsAsync();
        var descriptors = channel.Methods;

        using var schema = JsonDocument.Parse(SharpLinkGeneratedSchemas.Get<IReferencedPackageService>().ToArray());
        var methods = schema.RootElement.GetProperty("methods").EnumerateArray()
            .ToDictionary(m => m.GetProperty("name").GetString()!);
        var types = schema.RootElement.GetProperty("types");
        if (contract.ContractType != typeof(IReferencedPackageService) || contract.Methods.Count != 7 ||
            descriptors.Count != 7 || methods.Count != 7 || manifest.GetType() != locator.ManifestType ||
            schema.RootElement.GetProperty("contractId").GetInt64() != contract.ContractId)
            throw new InvalidOperationException("Missing or duplicate package projections.");

        Check(nameof(proxy.IdentifyAsync), RpcMethodKind.Unary, 0, 0);
        Check(nameof(proxy.NotifyAsync), RpcMethodKind.OneWay, 1, 0);
        Check(nameof(proxy.SumAsync), RpcMethodKind.ClientStreaming, 2, 1);
        Check(nameof(proxy.FollowAsync), RpcMethodKind.ServerStreaming, 3, 0);
        Check(nameof(proxy.DoubleAsync), RpcMethodKind.DuplexStreaming, 4, 1);
        Check(nameof(proxy.MergeAsync), RpcMethodKind.ClientStreaming, 5, 2);
        Check(nameof(proxy.SplitAsync), RpcMethodKind.DuplexStreaming, 5, 2);

        void Check(string name, RpcMethodKind kind, int schemaKind, int inputs)
        {
            var entry = contract.Methods.Single(m => m.Name == name);
            var method = methods[name];
            bool cancellable = name != nameof(proxy.IdentifyAsync);
            if (entry.Invocation.ContractId != contract.ContractId || entry.Kind != kind ||
                entry.Invocation.ClientStreamCount != inputs || entry.Invocation.HasClientStreams != (inputs > 0) ||
                entry.SupportsCancellation != cancellable || entry.Invocation.HasResponsePayload != (kind != RpcMethodKind.OneWay) ||
                !stub.TryPrepareMethod(entry.MethodId, out var prepared) || prepared.Descriptor != entry.Invocation ||
                prepared.UsesCallContextValue != (inputs == 2) || descriptors[entry.MethodId] != entry.Invocation ||
                entry.MethodId != method.GetProperty("methodId").GetInt64() ||
                entry.SignatureHash == 0 || entry.SignatureHash != method.GetProperty("signatureHash").GetUInt64() ||
                method.GetProperty("kind").GetInt32() != schemaKind ||
                method.GetProperty("isOneWay").GetBoolean() != (kind == RpcMethodKind.OneWay) ||
                Flag(method, "hasCancellationToken") != cancellable ||
                Flag(method, "hasStreamResponse") != (inputs == 2 && kind == RpcMethodKind.DuplexStreaming))
                throw new InvalidOperationException($"Inconsistent package projections for {name}.");

            var responseIndex = method.GetProperty("responseTypeIndex").GetInt32();
            var responseType = name == nameof(proxy.IdentifyAsync) ? "string" : "int";
            if (kind == RpcMethodKind.OneWay ? responseIndex != -1 :
                types[responseIndex].GetProperty("name").GetString() != responseType)
                throw new InvalidOperationException($"Unexpected schema response for {name}.");

            var streams = method.TryGetProperty("streams", out var streamArray) ? streamArray.EnumerateArray().ToArray() : [];
            var requestIndex = method.GetProperty("requestTypeIndex").GetInt32();
            var values = requestIndex == -1 ? [] : types[requestIndex].GetProperty("fields").EnumerateArray().ToArray();
            const string stream = ":global::System.Collections.Generic.IAsyncEnumerable<int>:stream:required";
            var valueName = name == nameof(proxy.FollowAsync) ? "offset" : "value";
            var request = inputs switch
            {
                0 => $"{valueName}:int:value:required",
                1 => "values" + stream,
                _ => "left" + stream + ";weights:int[]:value:nullable;right" + stream
            };
            if (entry.RequestSchema != request || streams.Length != inputs || values.Length != (inputs == 1 ? 0 : 1) ||
                inputs == 2 && method.GetProperty("parameterLayout").GetString() != "svs")
                throw new InvalidOperationException($"Unexpected business argument slots for {name}.");
            if (inputs == 0) CheckSlot(values[0], 0, valueName, "int", false);
            if (inputs == 1) CheckSlot(streams[0], 0, "values", "int", false);
            if (inputs == 2)
            {
                CheckSlot(streams[0], 0, "left", "int", false);
                CheckSlot(values[0], 0, "weights", "int[]", true);
                CheckSlot(streams[1], 1, "right", "int", false);
            }
        }

        void CheckSlot(JsonElement field, int slot, string name, string type, bool nullable)
        {
            if (field.GetProperty("slot").GetInt32() != slot || field.GetProperty("name").GetString() != name ||
                types[field.GetProperty("typeIndex").GetInt32()].GetProperty("name").GetString() != type ||
                Flag(field, "isNullable") != nullable)
                throw new InvalidOperationException($"Wrong package schema slot for {name}.");
        }

        static bool Flag(JsonElement value, string name) => value.TryGetProperty(name, out var flag) && flag.GetBoolean();
    }

    private static async Task ExerciseAsync(IReferencedPackageService proxy, ProjectionChannel channel, CancellationToken token)
    {
        if (await proxy.IdentifyAsync(40) != "package-service:41")
            throw new InvalidOperationException("Unexpected package unary response.");

        // The first server-stream item proves that the OneWay reached the remote handler.
        await proxy.NotifyAsync(17, token);
        await Expect(proxy.FollowAsync(31, token), 17, 31);
        channel.ExpectedInputs = [Pair(2, 3)];
        if (await proxy.SumAsync(channel.ExpectedInputs[0], token) != 5)
            throw new InvalidOperationException("Unexpected single-input sum.");
        channel.ExpectedInputs = [Pair(2, 3)];
        await Expect(proxy.DoubleAsync(channel.ExpectedInputs[0], token), 4, 6);

        foreach (var (weights, first, second) in new (int[]?, int, int)[] { (null, 50, 8), ([2, 3], 10, 24) })
        {
            channel.ExpectedWeights = weights;
            channel.ExpectedInputs = [Pair(2, 3), Pair(1, 7)];
            if (await proxy.MergeAsync(channel.ExpectedInputs[0], weights, channel.ExpectedInputs[1], token) != first + second)
                throw new InvalidOperationException("Incorrect named input or nullable collection binding.");
            channel.ExpectedInputs = [Pair(2, 3), Pair(1, 7)];
            await Expect(proxy.SplitAsync(channel.ExpectedInputs[0], weights, channel.ExpectedInputs[1], token), first, second);
        }

        async Task Expect(IAsyncEnumerable<int> items, int first, int second)
        {
            await using var reader = items.GetAsyncEnumerator(token);
            if (!await reader.MoveNextAsync() || reader.Current != first ||
                !await reader.MoveNextAsync() || reader.Current != second || await reader.MoveNextAsync())
                throw new InvalidOperationException($"Expected exactly [{first}, {second}].");
        }
    }

    private static async IAsyncEnumerable<int> Pair(int first, int second)
    {
        yield return first;
        await Task.Yield();
        yield return second;
    }
}
