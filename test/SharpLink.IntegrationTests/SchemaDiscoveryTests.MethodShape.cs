using System.Text.Json;
using System.Text.Json.Nodes;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Schema;

namespace SharpLink.IntegrationTests;

public sealed partial class SchemaDiscoveryTests
{
    [Test]
    [Arguments("stream")]
    [Arguments("layout")]
    [Arguments("nested")]
    [Arguments("codec")]
    [Arguments("nullable")]
    public void GeneratedMethodIdentityRejectsChangesToVisibleSlots(string change)
    {
        var bytes = SharpLinkGeneratedSchemas.Get<IEmitV5>();
        var document = JsonNode.Parse(bytes)!.AsObject();
        var methods = document["methods"]!.AsArray();
        var types = document["types"]!.AsArray();
        var sum = methods.Single(m => (string?)m!["name"] == nameof(IEmitV5.SumAsync))!;
        var streams = sum["streams"]!.AsArray();
        switch (change)
        {
            case "stream":
                streams[0]!["name"] = "right";
                streams[1]!["name"] = "left";
                break;
            case "layout":
                sum["parameterLayout"] = "vss";
                break;
            case "nested":
                var map = types.Single(t => (int)t!["kind"]! == (int)SchemaTypeKind.GeneratedMap)!;
                map["elementNullable"] = true;
                break;
            case "codec":
                sum["codecIdentity"] = new string('1', 32);
                break;
            case "nullable":
                var product = types.Single(t => ((string)t!["name"]!).EndsWith(nameof(EmitV5Product), StringComparison.Ordinal))!;
                product["fields"]![1]!["isNullable"] = true;
                break;
        }

        try { SharpLinkSchemaCodec.Decode(JsonSerializer.SerializeToUtf8Bytes(document)); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.ProtocolViolation &&
            error.Data["SchemaPath"] is string path && path.StartsWith("methods[", StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException("Changed projection accepted under the original method signature.");
    }

    [Test]
    public void GeneratedMethodIdentitySurvivesTypeIndexCompaction()
    {
        var original = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<IEmitV5>());
        var route = original.Methods.Single(m => m.Name == nameof(IEmitV5.SumAsync));
        var request = original.Types[route.RequestTypeIndex];
        var fields = request.Fields!.Select(f => f with { TypeIndex = 1 }).ToArray();
        var streams = route.Streams!.Select(f => f with { TypeIndex = 1 }).ToArray();
        var projection = original with
        {
            Types = [request with { Fields = fields }, original.Types[route.ResponseTypeIndex]],
            Methods = [route with { RequestTypeIndex = 0, ResponseTypeIndex = 1, Streams = streams }]
        };
        var result = SharpLinkSchemaCodec.Decode(SharpLinkSchemaCodec.Encode(projection));
        Check(!result.AssemblyHash.IsEmpty && result.AssemblyHash == original.AssemblyHash &&
            result.Methods.Single().SignatureHash == route.SignatureHash &&
            result.Methods.Single().CodecIdentity is { Length: 32 }, "Compacting a view changed its binding.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ACurrentEntryCannotMakeAnOfflineOrStaleDocumentCallable(bool missingProof)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = $"schema-owner-{Guid.NewGuid():N}";
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("server", pipe)
            .AllowAnonymous("server").AllowDiscovery("server").Build();
        await using var registration = await server.CreateServiceAsync<IEmitV5>(
            new EmitV5Service(), Expose.On("server"), ct);
        await server.StartAsync(ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("client", pipe).AllowAnonymous("client").Build();
        await client.StartAsync(ct);
        var session = await client.ConnectAsync("client", ct);
        var entry = (await session.ListSchemasAsync(ct)).Single();
        var doc = await session.GetSchemaAsync(entry.ContractId, ct);
        var original = SharpLinkSchemaCodec.Decode(doc.Utf8Json.Span);
        Check(original.AssemblyHash == entry.AssemblyHash, "Discovery did not identify its generating manifest.");
        var stale = missingProof
            ? original with { Methods = original.Methods.Select(m => m with { CodecIdentity = null }).ToArray() }
            : original with { AssemblyHash = new RpcHash128(entry.AssemblyHash.High ^ 1, entry.AssemblyHash.Low) };
        var view = SharpLinkDynamicClient.Create(session, doc with { Utf8Json = SharpLinkSchemaCodec.Encode(stale) });
        // A cached plan can reject the document synchronously, before any
        // channel operation exists for the caller to await.
        async Task PrepareAsync() => await view.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        await ExpectAsync(PrepareAsync(), SharpLinkErrorCode.FailedPrecondition, ct);
        await ExpectAsync(view.InvokeAsync("ProductAsync", cancellationToken: ct).AsTask(),
            SharpLinkErrorCode.FailedPrecondition, ct);
        using var emit = new SharpLinkEmitClient(view);
        await ExpectAsync(emit.InvokeAsync("ProductAsync", cancellationToken: ct).AsTask(),
            SharpLinkErrorCode.FailedPrecondition, ct);
        var current = SharpLinkDynamicClient.Create(session, doc);
        await current.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var bytes = await current.InvokeAsync("ProductAsync", cancellationToken: ct);
        using var value = JsonDocument.Parse(bytes);
        Check(value.RootElement.GetProperty("Labels").GetProperty("tea").GetString() == "茶",
            "A rejected view must not poison a valid binding.");
    }
}
