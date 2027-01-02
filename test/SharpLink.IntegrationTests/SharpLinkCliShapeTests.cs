using SharpLink.Cli;
using SharpLink.Schema;
using CliProgram = SharpLink.Cli.Program;
using K = SharpLink.Schema.SchemaTypeKind;

namespace SharpLink.IntegrationTests;

[NotInParallel]
public sealed class SharpLinkCliShapeTests
{
    [Test]
    public async Task PullRequiresTheSdkSingleStreamName()
    {
        var schema = Generated<ICliCalculator>();
        var methods = schema.Methods.ToArray();
        var repeat = Array.FindIndex(methods, method => method.Name == nameof(ICliCalculator.RepeatAsync));
        if (methods[repeat].StreamParameterName != "rows")
            throw new InvalidOperationException("Expected the SDK to record the input stream name.");
        methods[repeat] = methods[repeat] with { StreamParameterName = null };
        await RejectAsync(schema with { Methods = methods }, $"methods[{repeat}].streamParameterName");
    }

    [Test]
    public async Task PullRequiresSdkTaggedFieldOrder()
    {
        var schema = Generated<ICliProducts>();
        var types = schema.Types.ToArray();
        var dto = Array.FindIndex(types, type => type.Name == typeof(CliProduct).FullName);
        var fields = types[dto].Fields!.ToArray();
        (fields[0], fields[1]) = (fields[1] with { Slot = 0 }, fields[0] with { Slot = 1 });
        types[dto] = types[dto] with { Fields = fields };
        await RejectAsync(schema with { Types = types }, $"types[{dto}].fields[1].fieldId");
    }

    [Test]
    public async Task PullDistinguishesInlineNullableEnumFromStandaloneFraming()
    {
        var schema = Generated<ICliProducts>();
        var types = schema.Types.ToArray();
        var dto = types.Single(type => type.Name == typeof(CliProduct).FullName);
        var state = dto.Fields!.Single(field => field.Name == nameof(CliProduct.State)).TypeIndex;
        types[state] = types[state] with { Kind = K.GeneratedNullable };
        await RejectAsync(schema with { Types = types }, $"types[{state}].kind");
    }

    [Test]
    public async Task PullRequiresTheSharpPackBytesLayout()
    {
        var schema = Generated<ICliRoundTrip>();
        var sidecar = schema.Types.Single(type => type.Name == typeof(CliSidecar).FullName);
        var data = sidecar.Fields!.Single(field => field.Name == nameof(CliSidecar.Data)).TypeIndex;
        if (schema.Types[data].Kind != K.Bytes)
            throw new InvalidOperationException("Expected the SDK to describe a SharpPack byte[] as Bytes.");

        // Both shapes spell byte[] in the sidecar codec identity, but only Bytes survives a rebuild.
        SchemaTypeDescriptor[] types = [.. schema.Types, new("byte", K.UInt8)];
        types[data] = types[data] with { Kind = K.Array, ElementTypeIndex = types.Length - 1 };
        await RejectAsync(schema with { Types = types }, $"types[{data}].kind");
    }

    [Test]
    public async Task PullChecksPortabilityOfLeavesAndParameterVectors()
    {
        var schema = Generated<ICliCalculator>();
        var types = schema.Types.ToArray();
        var add = schema.Methods.Single(method => method.Name == nameof(ICliCalculator.AddAsync));
        var request = add.RequestTypeIndex;
        types[request] = types[request] with { IsPortable = false };
        await RejectAsync(schema with { Types = types }, $"types[{request}].isPortable");

        // Propagate a false leaf to every parent so the general schema validator still accepts the graph.
        var number = add.ResponseTypeIndex;
        types[number] = types[number] with { IsPortable = false };
        for (var i = 0; i < types.Length; i++)
            if (types[i].Fields?.Any(field => field.TypeIndex == number) == true)
                types[i] = types[i] with { IsPortable = false };
        await RejectAsync(schema with { Types = types }, $"types[{number}].isPortable");
    }

    [Test]
    public async Task PullPreservesTheImmutableArrayPortabilityException()
    {
        var schema = Generated<IDefaultArrayResult>();
        var types = schema.Types.ToArray();
        var array = schema.Methods.Single().ResponseTypeIndex;
        types[array] = types[array] with { IsPortable = true };
        await RejectAsync(schema with { Types = types }, $"types[{array}].isPortable");
    }

    private static SharpLinkContractSchema Generated<T>()
    {
        var schema = SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<T>());
        _ = ContractSource.Generate(schema);
        return schema;
    }

    private static async Task RejectAsync(SharpLinkContractSchema schema, string path)
    {
        // Recompute the advertised signatures. A stale signature would fail before CLI reconstruction.
        var shapes = new RpcSchemaShape(schema.Types);
        var methods = schema.Methods.Select(method => method with
        {
            SignatureHash = Convert.ToUInt64(shapes.Signature(method, method.CodecIdentity!)[..16], 16)
        }).ToArray();
        var document = SharpLinkSchemaCodec.Encode(schema with { Methods = methods });
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var folder = Directory.CreateTempSubdirectory("sharplink-cli-shape-");
        try
        {
            var input = Path.Combine(folder.FullName, "schema.json");
            var output = Path.Combine(folder.FullName, "Contract.cs");
            await File.WriteAllBytesAsync(input, document, guard.Token);
            await File.WriteAllTextAsync(output, "original", guard.Token);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = await CliProgram.RunAsync(["pull", "--schema", input, "--output", output, "--force"],
                stdout, stderr, guard.Token);
            if (code != 2 || stdout.ToString().Length != 0 ||
                stderr.ToString() != $"Invalid input or unsupported schema. Check {path}.{Environment.NewLine}" ||
                await File.ReadAllTextAsync(output, guard.Token) != "original" || folder.GetFiles().Length != 2)
                throw new InvalidOperationException($"Expected rejection at {path} with intact output. Exit {code}, {stderr}");
        }
        finally { folder.Delete(recursive: true); }
    }
}
