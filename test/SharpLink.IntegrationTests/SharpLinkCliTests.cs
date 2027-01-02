using System.Text;
using System.Text.Json;
using SharpLink.Cli;
using SharpLink.Schema;
using CliProgram = SharpLink.Cli.Program;

namespace SharpLink.IntegrationTests;

public enum CliState : ulong { Ready = 1, Legacy = 1, Complete = ulong.MaxValue }

[RpcContract, SharpLinkDiscoverable]
public interface ICliCalculator : IService
{
    [NonCancellable] ValueTask<CliState> EchoStateAsync(CliState state);

    [Idempotent, SharpLink.Sdk.Timeout(1.25)]
    ValueTask<int> AddAsync(int left, int right, CancellationToken cancellationToken);

    ValueTask<int> SumAsync(IAsyncEnumerable<int> rows, int offset, CancellationToken cancellationToken);

    IAsyncEnumerable<int> RepeatAsync(IAsyncEnumerable<int> rows, CancellationToken cancellationToken);
}

public sealed class CliCalculator : ICliCalculator
{
    public ValueTask<CliState> EchoStateAsync(CliState state) => ValueTask.FromResult(state);

    public ValueTask<int> AddAsync(int left, int right, CancellationToken cancellationToken)
        => ValueTask.FromResult(left + right);

    public async ValueTask<int> SumAsync(IAsyncEnumerable<int> rows, int offset, CancellationToken cancellationToken)
    {
        await foreach (var value in rows.WithCancellation(cancellationToken))
            offset += value;
        return offset;
    }

    internal TaskCompletionSource? Paused { get; init; }

    public IAsyncEnumerable<int> RepeatAsync(IAsyncEnumerable<int> rows, CancellationToken cancellationToken)
        => Paused == null ? rows : HoldAfterPrefix(rows, cancellationToken);

    private async IAsyncEnumerable<int> HoldAfterPrefix(IAsyncEnumerable<int> rows,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var row in rows.WithCancellation(cancellationToken)) yield return row;
        Paused!.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }
}

public sealed class CliProduct
{
    [RpcMember(3)] public int? Count;
    [RpcMember(8), RpcRequired] public string Label { get; set; } = "";
    [RpcMember(12)] public byte[]? Bytes { get; set; }
    [RpcMember(21)] public Dictionary<string, string?>? Tags { get; set; }
    [RpcMember(22)] public CliState? State { get; set; }
    [RpcMember(23)] public int get_Count;
}

[RpcContract, SharpLinkDiscoverable(Version = "ignored\n#error ignored")]
public interface ICliProducts : IService
{
    [NonCancellable, Oneway] ValueTask NotifyAsync(CliProduct product);
    [SharpLink.Sdk.Timeout] Task<CliProduct?> FindAsync(Guid id, CancellationToken cancellationToken);
    IAsyncEnumerable<CliProduct> JoinAsync(IAsyncEnumerable<int> left, int position, IAsyncEnumerable<int> right,
        CancellationToken cancellationToken);
}

[RpcContract, SharpLinkDiscoverable]
public interface ICliUploads : IService
{
    [NonCancellable] ValueTask UploadAsync(byte[] file);
    ValueTask<int> ImportAsync(IAsyncEnumerable<int> record, int required, CancellationToken cancellationToken);
}

[NotInParallel]
public sealed class SharpLinkCliTests
{
    [Test]
    public void PullEscapesContextualParameterNamesWithoutChangingSchemaNames()
    {
        var schema = Read<ICliUploads>();
        var upload = schema.Methods.Single(m => m.Name == nameof(ICliUploads.UploadAsync));
        var import = schema.Methods.Single(m => m.Name == nameof(ICliUploads.ImportAsync));
        var source = ContractSource.Generate(schema);
        Check(source.Contains("UploadAsync(byte[] @file);", StringComparison.Ordinal));
        Check(source.Contains("IAsyncEnumerable<int> @record, int @required,", StringComparison.Ordinal));
        Check(schema.Types[upload.RequestTypeIndex].Fields!.Single().Name == "file");
        Check(import.Streams!.Single().Name == "record");
        Check(schema.Types[import.RequestTypeIndex].Fields!.Single().Name == "required");

        var types = schema.Types.ToArray();
        var request = types[import.RequestTypeIndex];
        var field = request.Fields!.Single();
        // A legal identifier cannot silently change the schema under an
        // existing method signature, including on the named upload slot.
        var renamed = import with
        {
            StreamParameterName = "replacement",
            Streams = [import.Streams!.Single() with { Name = "replacement" }]
        };
        RejectRenamed(schema with { Methods = schema.Methods.Select(m => m == import ? renamed : m).ToArray() });
        types[import.RequestTypeIndex] = request with { Fields = [field with { Name = "replacement" }] };
        RejectRenamed(schema with { Types = types });

        static void RejectRenamed(SharpLinkContractSchema candidate)
        {
            try { ContractSource.Generate(candidate); }
            catch (InvalidDataException error) when (error.Message ==
                "Reconstructed signature differs from the advertised signature of ImportAsync.")
            {
                return;
            }
            throw new InvalidOperationException("An old signature survived a named parameter change.");
        }

        foreach (var invalid in new[] { "class", "__arglist", "@file", "record", "0file", "file;", "文件", new string('a', 129) })
        {
            // The stream already owns the unescaped name "record".
            types[import.RequestTypeIndex] = request with { Fields = [field with { Name = invalid }] };
            Reject(schema with { Types = types });
        }
    }

    [Test]
    public void PullReconstructsActualGeneratedShapesAndCodecIdentities()
    {
        var schema = Read<ICliProducts>();
        var source = ContractSource.Generate(schema);
        Check(source.Contains("namespace SharpLink.IntegrationTests", StringComparison.Ordinal));
        Check(source.Contains("public interface ICliProducts : global::SharpLink.Sdk.IService", StringComparison.Ordinal));
        Check(source.Contains("public sealed class CliProduct", StringComparison.Ordinal));
        Check(source.Contains("[global::SharpLink.Sdk.RpcMember(8)]", StringComparison.Ordinal));
        Check(source.Contains("[global::SharpLink.Sdk.RpcRequired]", StringComparison.Ordinal));
        Check(source.Contains("public int? Count", StringComparison.Ordinal));
        Check(source.Contains("public byte[]? Bytes", StringComparison.Ordinal));
        Check(source.Contains("Dictionary<string, string?>? Tags", StringComparison.Ordinal));
        Check(source.Contains("[global::SharpLink.Sdk.Oneway]", StringComparison.Ordinal));
        Check(source.Contains("[global::SharpLink.Sdk.NonCancellable]", StringComparison.Ordinal));
        Check(source.Contains("[global::SharpLink.Sdk.Timeout]", StringComparison.Ordinal));
        Check(source.Contains("CliProduct?> FindAsync(global::System.Guid id,", StringComparison.Ordinal));
        Check(source.Contains("IAsyncEnumerable<global::SharpLink.IntegrationTests.CliProduct> JoinAsync(",
            StringComparison.Ordinal));
        Check(source.Contains("IAsyncEnumerable<int> left, int position, global::System.Collections.Generic.IAsyncEnumerable<int> right",
            StringComparison.Ordinal));
        Check(!source.Contains("ignored", StringComparison.Ordinal));
        Check(!source.Contains("SharpLinkDiscoverable", StringComparison.Ordinal));
        Check(source == ContractSource.Generate(SharpLinkSchemaCodec.Decode(SharpLinkSchemaCodec.Encode(schema))));
        CheckAssemblyDeclarations(schema);
        CheckAssemblySourceLimit();

        var calculator = ContractSource.Generate(Read<ICliCalculator>());
        Check(calculator.Contains("public enum CliState : ulong", StringComparison.Ordinal));
        Check(calculator.Contains("Complete = 18446744073709551615,", StringComparison.Ordinal));
        Check(calculator.Contains("Legacy = 1,", StringComparison.Ordinal));
        Check(calculator.Contains("[global::SharpLink.Sdk.Timeout(1.25d)]", StringComparison.Ordinal));
        Check(calculator.Contains("[global::SharpLink.Sdk.Idempotent]", StringComparison.Ordinal));
        Check(calculator.Contains("global::System.Threading.CancellationToken cancellationToken = default",
            StringComparison.Ordinal));
    }

    private static void CheckAssemblyDeclarations(SharpLinkContractSchema products)
    {
        // Both real contracts use CliProduct. A legal field rename preserves its tagged codec
        // but changes the generated declaration. Refresh the method shapes to reach the merge.
        var other = Read<ICliRoundTrip>();
        var compatible = new ContractSource.AssemblySource(products.AssemblyHash);
        compatible.Add(other);
        compatible.Add(products);
        var types = products.Types.ToArray();
        var index = Array.FindIndex(types, type => type.Name == typeof(CliProduct).FullName);
        var fields = types[index].Fields!.ToArray();
        fields[0] = fields[0] with { Name = "RevisedCount" };
        types[index] = types[index] with { Fields = fields };
        var shapes = new RpcSchemaShape(types);
        var methods = products.Methods.Select(method => method with
        {
            SignatureHash = Convert.ToUInt64(shapes.Signature(method, method.CodecIdentity!)[..16], 16)
        }).ToArray();
        var revised = products with { Types = types, Methods = methods };
        Check(ContractSource.Generate(revised).Contains("RevisedCount", StringComparison.Ordinal));
        RejectAt(revised, $"types[{index}]");
        RejectAt(products with { AssemblyName = "Different" }, "assemblyName");
        RejectAt(other, "contractId");

        void RejectAt(SharpLinkContractSchema candidate, string path)
        {
            var assembly = new ContractSource.AssemblySource(products.AssemblyHash);
            assembly.Add(other);
            try { assembly.Add(candidate); }
            catch (InvalidDataException error)
            {
                Check(error.Data["SchemaPath"] as string == path);
                Check(error.Data["ContractId"] is long id && id == candidate.ContractId);
                return;
            }
            throw new InvalidOperationException("An incompatible contract was accepted by assembly pull.");
        }
    }

    private static void CheckAssemblySourceLimit()
    {
        // Each document fits the schema limit and renders on its own. Only their combined
        // output exceeds 1 MiB. Use distinct contracts with identical, parameterless methods.
        var shape = new RpcSchemaShape([]);
        var methods = Enumerable.Range(0, 256).Select(i =>
        {
            var name = new string('M', 120) + i;
            var id = Id(name + "()");
            var parts = RpcMethodSignature.Begin(id, "Unary", false, false, false, null, 0);
            parts.Add("response:void");
            var codec = RpcSchemaShape.Hash(parts);
            var method = new SchemaMethodDescriptor(name, id, 0, -1, -1) { CodecIdentity = codec };
            return method with { SignatureHash = Convert.ToUInt64(shape.Signature(method, codec)[..16], 16) };
        }).ToArray();
        var assembly = new ContractSource.AssemblySource(new RpcHash128(1, 1));
        const int limit = 1024 * 1024;
        var total = 0;
        for (var i = 0; i < 32; i++)
        {
            var name = "ILarge" + i;
            var schema = new SharpLinkContractSchema(name, "", Id(name), [], methods, AssemblyName: "Large");
            var source = ContractSource.Generate(schema);
            var header = source.IndexOf("\n[global::", StringComparison.Ordinal);
            Check(header > 0);
            total += i == 0 ? source.Length : source.Length - header;
            if (total <= limit)
            {
                assembly.Add(schema);
                continue;
            }
            try { assembly.Add(schema); }
            catch (InvalidDataException error)
            {
                Check(error.Data["SchemaPath"] as string == "$");
                Check(error.Data["ContractId"] is long id && id == schema.ContractId);
                Check(error.Data["MaxSourceLength"] is int max && max == limit);
                return;
            }
            throw new InvalidOperationException("Assembly pull exceeded its source limit.");
        }
        throw new InvalidOperationException("The test did not reach the assembly source limit.");

        static long Id(string name)
        {
            ulong hash = 14695981039346656037;
            foreach (var c in name) hash = unchecked((hash ^ c) * 1099511628211);
            return unchecked((long)hash);
        }
    }

    [Test]
    public void PullChecksNullableEnumFramingAndItsFixedMemberSignature()
    {
        var schema = Read<ICliProducts>();
        var dto = schema.Types.Single(t => t.Name == typeof(CliProduct).FullName);
        var state = dto.Fields!.Single(f => f.FieldId == 22);
        var nullable = schema.Types[state.TypeIndex];
        Check(state.IsNullable && !state.IsLengthDelimited && nullable.Kind == SchemaTypeKind.BuiltInNullable);
        Check(schema.Types[nullable.ElementTypeIndex].Kind == SchemaTypeKind.Enum);
        var text = ContractSource.Generate(schema);
        Check(text.Contains("[global::SharpLink.Sdk.RpcMember(22)]", StringComparison.Ordinal));
        Check(text.Contains("public global::SharpLink.IntegrationTests.CliState? State", StringComparison.Ordinal));
        Check(text.Contains("Complete = 18446744073709551615,", StringComparison.Ordinal));
        Reject(schema with { Enums = null });
        var declaration = schema.Enums!.Single();
        Reject(schema with { Enums = [declaration with { Members = [new("Ready", "2")] }] });
        foreach (var invalid in new[] { state with { IsNullable = false }, state with { IsLengthDelimited = true } })
        {
            var fields = dto.Fields!.Select(f => f.FieldId == 22 ? invalid : f).ToArray();
            Reject(schema with { Types = schema.Types.Select(t => t == dto ? t with { Fields = fields } : t).ToArray() });
        }
    }

    [Test]
    public void PullDoesNotReuseATaggedNullableEnumAsAStandaloneCodec()
    {
        var schema = Read<ICliRoundTrip>();
        var dto = schema.Types.Single(t => t.Name == typeof(CliProduct).FullName);
        var state = dto.Fields!.Single(f => f.FieldId == 22);
        // ProductAsync resolves its request DTO first. Reuse the very same
        // index as its response to exercise the already-populated type cache.
        var methods = schema.Methods.Select(m => m.Name == nameof(ICliRoundTrip.ProductAsync)
            ? m with { ResponseTypeIndex = state.TypeIndex, ResponseNullable = true } : m).ToArray();
        // The stale signature must fail on its own. Re-sign this local
        // fixture to reach the distinct standalone-codec validation too.
        Reject(schema with { Methods = methods });
        var index = Array.FindIndex(methods, m => m.Name == nameof(ICliRoundTrip.ProductAsync));
        var signature = new RpcSchemaShape(schema.Types).Signature(methods[index], methods[index].CodecIdentity!);
        methods[index] = methods[index] with { SignatureHash = Convert.ToUInt64(signature[..16], 16) };
        try { ContractSource.Generate(schema with { Methods = methods }); }
        catch (InvalidDataException error) when (error.Message == "Inconsistent nullable codec.") { return; }
        throw new InvalidOperationException("Expected a standalone nullable enum codec rejection.");
    }

    [Test]
    public void PullRejectsUnknownLayoutsNamesAndMismatchedSignatures()
    {
        var schema = Read<ICliProducts>();
        Reject(schema with { ContractName = "ICliProducts\n#error rejected" });
        Reject(schema with { ContractId = schema.ContractId ^ 1 });
        var calculator = Read<ICliCalculator>();
        Reject(calculator with { Enums = null });
        var declaration = calculator.Enums!.Single();
        Reject(calculator with { Enums = [declaration with { Members = [new("Substituted", "1")] }] });
        Reject(calculator with { Enums = [declaration with { Members = [new("A; #error", "1")] }] });
        Reject(schema with { AssemblyName = "Contracts\n#error rejected" });
        var methods = schema.Methods.ToArray();
        methods[0] = methods[0] with { SignatureHash = methods[0].SignatureHash ^ 1 };
        Reject(schema with { Methods = methods });
        methods = schema.Methods.Select(m => m with { HasCancellationToken = !m.HasCancellationToken }).ToArray();
        Reject(schema with { Methods = methods });
        methods = schema.Methods.Select(m => m with { ParameterLayout = null }).ToArray();
        Reject(schema with { Methods = methods });

        var types = schema.Types.ToArray();
        var index = Array.FindIndex(types, t => t.Kind == SchemaTypeKind.GeneratedClass);
        var fields = types[index].Fields!.ToArray();
        var first = fields[0];
        fields[0] = first with { Name = "Count; public int Bogus" };
        types[index] = types[index] with { Fields = fields };
        Reject(schema with { Types = types });
        fields[0] = first with { FieldId = 101 };
        Reject(schema with { Types = types });
        fields[0] = first with { IsLengthDelimited = !first.IsLengthDelimited };
        Reject(schema with { Types = types });
        types = schema.Types.Select(t => t.Kind == SchemaTypeKind.Bytes ? t with { Name = "System.IO.File" } : t).ToArray();
        Reject(schema with { Types = types });
        types = schema.Types.Select(t => t.Kind == SchemaTypeKind.Bytes
            ? t with { Kind = SchemaTypeKind.String, Name = "string" } : t).ToArray();
        Reject(schema with { Types = types });
    }

    [Test]
    public void SharedEnumAcrossNativeAndSharpPackIndicesMustHaveOneIdenticalDeclaration()
    {
        var schema = Read<ICliRoundTrip>();
        var declarations = schema.Enums!.ToArray();
        Check(declarations.Length == 2);
        Check(declarations.All(item => schema.Types[item.TypeIndex].Name == typeof(CliState).FullName));
        var text = ContractSource.Generate(schema);
        Check(text.Split("public enum CliState", StringSplitOptions.None).Length == 2);
        var packed = schema.Types.Single(item => item.Kind == SchemaTypeKind.Struct);
        var state = packed.Fields!.Single(field => field.Name == nameof(CliSidecar.State));
        var reordered = declarations.Select(item => item.TypeIndex == state.TypeIndex
            ? item with { Members = item.Members.Reverse().ToArray() } : item).ToArray();
        Check(ContractSource.Generate(schema with { Enums = reordered }) == text);
        var invalid = schema with
        {
            Enums = declarations.Select(item => item.TypeIndex == state.TypeIndex
                ? item with { Members = [new("Ready", "2")] } : item).ToArray()
        };
        Reject(invalid);
        // A changed sidecar member declaration cannot be detected from its CLR name alone.
        var assembly = new ContractSource.AssemblySource(new RpcHash128(1, 1));
        assembly.Add(Read<ICliCalculator>());
        try { assembly.Add(invalid); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("An incompatible enum was accepted by assembly pull.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterruptedFileWritePreservesUserEditsAndRemovesTheTemporaryFile(bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var folder = Directory.CreateTempSubdirectory("sharplink-cli-write-");
        try
        {
            var path = Path.Combine(folder.FullName, "Contract.cs");
            var original = "// Existing user edits\r\n"u8.ToArray();
            await File.WriteAllBytesAsync(path, original, guard.Token);
            var prefixWritten = false;
            async ValueTask Interrupt(Stream file, CancellationToken token)
            {
                await file.WriteAsync("// partially generated"u8.ToArray(), token);
                await file.FlushAsync(token);
                Check(file.Length > 0 && folder.GetFiles().Length == 2);
                var duringWrite = await File.ReadAllBytesAsync(path, token);
                Check(original.SequenceEqual(duringWrite));
                prefixWritten = true;
                if (!cancel) throw new IOException("Injected write failure.");
                // The commit check must observe cancellation even if the writer returns normally.
                await guard.CancelAsync();
            }

            try
            {
                await CliProgram.WriteFileAsync(path, overwrite: true, Interrupt, guard.Token);
                throw new InvalidOperationException("An incomplete output was committed.");
            }
            catch (OperationCanceledException error) when (cancel && error.CancellationToken == guard.Token) { }
            catch (IOException error) when (!cancel && error.Message == "Injected write failure.") { }
            Check(prefixWritten && folder.GetFiles().Length == 1);
            var afterFailure = await File.ReadAllBytesAsync(path, CancellationToken.None);
            Check(original.SequenceEqual(afterFailure));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OfflinePullIdentifiesInvalidInputBeforeReplacingTheOutput(bool oversized)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var folder = Directory.CreateTempSubdirectory("sharplink-cli-path-");
        try
        {
            var input = Path.Combine(folder.FullName, "in.json");
            var output = Path.Combine(folder.FullName, "Contract.cs");
            var invalid = oversized ? new string(' ', new SharpLinkSchemaValidationOptions().MaxSchemaBytes + 1) :
                """
                {"contractName":"I","version":"","contractId":1,"methods":[],
                 "types":[{"name":"bool","kind":1},{"name":"R","kind":23,"isPortable":false,
                 "fields":[{"slot":0,"name":"x","fieldId":1,"typeIndex":0},
                           {"slot":1,"name":"x","fieldId":2,"typeIndex":0}]}]}
                """;
            await File.WriteAllTextAsync(input, invalid, guard.Token);
            await File.WriteAllTextAsync(output, "original", guard.Token);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = await CliProgram.RunAsync(["pull", "--schema", input, "--output", output, "--force"],
                stdout, stderr, guard.Token);
            Check(code == 2 && stdout.ToString().Length == 0);
            Check(stderr.ToString().Contains(oversized ? "Check $." : "Check types[1].fields[1].", StringComparison.Ordinal));
            Check(await File.ReadAllTextAsync(output, guard.Token) == "original" && folder.GetFiles().Length == 2);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Test]
    [Arguments("name")]
    [Arguments("value")]
    [Arguments("typeIndex")]
    public async Task InvalidEnumInputIdentifiesThePropertyAndLeavesTheDestinationIntact(string property)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var folder = Directory.CreateTempSubdirectory("sharplink-enum-path-");
        try
        {
            var input = Path.Combine(folder.FullName, "input.json");
            var output = Path.Combine(folder.FullName, "Contract.cs");
            var document = System.Text.Json.Nodes.JsonNode.Parse(SharpLinkGeneratedSchemas.Get<ICliCalculator>())!;
            var declaration = document["enums"]![0]!;
            var members = declaration["members"]!;
            var expected = property == "typeIndex" ? "enums[0].typeIndex" : $"enums[0].members[1].{property}";
            if (property == "typeIndex")
                declaration[property] = -1;
            else
                members[1]![property] = property == "name" ? (string?)members[0]!["name"] : "-1";
            await File.WriteAllTextAsync(input, document.ToJsonString(), guard.Token);
            await File.WriteAllTextAsync(output, "original", guard.Token);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = await CliProgram.RunAsync(["pull", "--schema", input, "--output", output, "--force"],
                stdout, stderr, guard.Token);
            Check(code == 2 && stdout.ToString().Length == 0);
            Check(stderr.ToString().Contains($"Check {expected}.", StringComparison.Ordinal));
            Check(await File.ReadAllTextAsync(output, guard.Token) == "original" && folder.GetFiles().Length == 2);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Test]
    public async Task OfflinePullIdentifiesUnrepresentableCSharpNamesBeforeReplacingTheOutput()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var folder = Directory.CreateTempSubdirectory("sharplink-cli-names-");
        try
        {
            var input = Path.Combine(folder.FullName, "schema.json");
            var output = Path.Combine(folder.FullName, "Contract.cs");
            await File.WriteAllTextAsync(output, "original", guard.Token);
            var schema = Read<ICliProducts>();
            await RejectAt(schema with { ContractName = "class" }, "contractName");
            await RejectAt(schema with { Namespace = "Example.class" }, "namespace");
            await RejectAt(schema with { AssemblyName = "invalid\nname" }, "assemblyName");
            await RejectAt(schema with { Types = [.. schema.Types, new("bool", SchemaTypeKind.Bool)] },
                $"types[{schema.Types.Count}]");

            var declaration = schema.Enums!.Single();
            var members = declaration.Members.ToArray();
            members[1] = members[1] with { Name = "value__" };
            await RejectAt(schema with { Enums = [declaration with { Members = members }] }, "enums[0].members[1].name");

            // Keep the method shape self-consistent so the conflict reaches C# generation.
            var types = schema.Types.ToArray();
            var index = Array.FindIndex(types, type => type.Name == typeof(CliProduct).FullName);
            var fields = types[index].Fields!.ToArray();
            fields[0] = fields[0] with { Name = nameof(CliProduct) };
            types[index] = types[index] with { Fields = fields };
            var shapes = new RpcSchemaShape(types);
            var methods = schema.Methods.Select(method => method with
            {
                SignatureHash = Convert.ToUInt64(shapes.Signature(method, method.CodecIdentity!)[..16], 16)
            }).ToArray();
            await RejectAt(schema with { Types = types, Methods = methods }, $"types[{index}].fields[0].name");

            async Task RejectAt(SharpLinkContractSchema invalid, string path)
            {
                await File.WriteAllBytesAsync(input, SharpLinkSchemaCodec.Encode(invalid), guard.Token);
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var code = await CliProgram.RunAsync(["pull", "--schema", input, "--output", output, "--force"],
                    stdout, stderr, guard.Token);
                Check(code == 2 && stdout.ToString().Length == 0);
                Check(stderr.ToString() == $"Invalid input or unsupported schema. Check {path}.{Environment.NewLine}");
                Check(await File.ReadAllTextAsync(output, guard.Token) == "original" && folder.GetFiles().Length == 2);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    [Test]
    public async Task OfflinePullValidatesBeforeReplacingAnExplicitOutputFile()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var folder = Directory.CreateTempSubdirectory("sharplink-cli-");
        try
        {
            var input = Path.Combine(folder.FullName, "schema.json");
            var output = Path.Combine(folder.FullName, "Contract.cs");
            var schema = Read<ICliProducts>();
            await File.WriteAllBytesAsync(input, SharpLinkSchemaCodec.Encode(schema), guard.Token);
            string[] args = ["pull", "--schema", input, "--output", output];
            await Command(args, guard.Token);
            var expected = ContractSource.Generate(schema);
            Check(await File.ReadAllTextAsync(output, guard.Token) == expected);
            await Command(args, guard.Token, 5);
            var missing = Path.Combine(folder.FullName, "missing", "file");
            await Command(["pull", "--schema", missing, "--output", output, "--force"], guard.Token, 2);
            await Command(["pull", "--schema", input, "--output", missing], guard.Token, 5);
            await File.WriteAllTextAsync(input, "{}", guard.Token);
            await Command([.. args, "--force"], guard.Token, 2);
            Check(await File.ReadAllTextAsync(output, guard.Token) == expected);
            Check(folder.GetFiles().Length == 2);
            await Command(["pull", "--schema", input, "--json", "null"], guard.Token, 2);
            await Command(args, new CancellationToken(true), 130);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task StreamTerminalMatchesTheDeadlineOrUserInterruptExitCode(bool interrupt)
        => VerifyStreamTerminalAsync(interrupt, false);

    [Test]
    public Task DeadlineTerminalRemainsFinalWhenTheUserInterruptsDuringItsWrite()
        => VerifyStreamTerminalAsync(false, true);

    private sealed class InterruptOnTerminal(CancellationTokenSource caller) : StringWriter
    {
        public override async Task WriteLineAsync(string? value)
        {
            await base.WriteLineAsync(value);
            if (value?.Contains("\"type\":\"terminal\"", StringComparison.Ordinal) == true)
                await caller.CancelAsync();
        }
    }

    private static async Task VerifyStreamTerminalAsync(bool interrupt, bool late)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = guard.Token;
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("cli", IPAddress.Loopback, 0)
            .AllowDiscovery("cli").AllowAnonymous("cli").Build();
        await using var service = await server.CreateServiceAsync<ICliCalculator>(
            new CliCalculator { Paused = paused }, Expose.On("cli"), token);
        await server.StartAsync(token);
        using var caller = new CancellationTokenSource();
        using var output = late ? new InterruptOnTerminal(caller) : new StringWriter();
        using var error = new StringWriter();
        var run = CliProgram.RunAsync(["call", server.GetLocalEndPoint("cli")!.ToString()!,
            typeof(ICliCalculator).FullName!, "RepeatAsync", "--streams", """{"rows":[17]}""",
            "--timeout", interrupt ? "15" : "3"], output, error, caller.Token);
        await paused.Task.WaitAsync(token);
        if (interrupt) await caller.CancelAsync();
        Check(await run.WaitAsync(token) == (interrupt ? 130 : 6));
        Check(caller.IsCancellationRequested == (interrupt || late));
        Check(error.ToString().StartsWith(interrupt ? "Cancelled." : "Timed out.", StringComparison.Ordinal));
        var lines = output.ToString().Trim().ReplaceLineEndings("\n").Split('\n');
        Check(lines.Length == 2 && lines[0] == """{"type":"item","seq":0,"data":17}""");
        using var terminal = JsonDocument.Parse(lines[1]);
        Check(terminal.RootElement.GetProperty("type").GetString() == "terminal" &&
            terminal.RootElement.GetProperty("count").GetInt32() == 1 &&
            terminal.RootElement.GetProperty("status").GetString() == (interrupt ? "cancelled" : "timeout"));
    }

    [Test]
    public async Task PortableOnlyIsASingleNetworkFlag()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Check((await Command(["--help"], guard.Token)).Contains("--portable-only", StringComparison.Ordinal));
        await Command(["pull", "--schema", "local.json", "--portable-only"], guard.Token, 2);
        await Command(["list", "127.0.0.1:1", "--portable-only", "--portable-only"], guard.Token, 2);
        await Command(["list", "127.0.0.1:1", "--portable-only", "true"], guard.Token, 2);

        var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenTcp("cli", IPAddress.Loopback, 0)
            .AllowDiscovery("cli").AllowAnonymous("cli")
            .OnPeerConnected(peer => { accepted.TrySetResult(peer.CanInvoke); return default; }).Build();
        await server.StartAsync(guard.Token);
        var endpoint = server.GetLocalEndPoint("cli")!.ToString()!;
        Check((await Command(["list", endpoint, "--portable-only"], guard.Token)).Trim() == "[]");
        Check(!await accepted.Task.WaitAsync(guard.Token));
    }

    private sealed class ReplaceAfterList(RpcService<ICliCalculator> calculator, CancellationToken token) : StringWriter
    {
        public override async Task WriteLineAsync(string? value)
        {
            await base.WriteLineAsync(value);
            // The selection is printed after list and before the first get.
            // Replacing only the implementation keeps all schema identities unchanged.
            if (value?.StartsWith("Contract ", StringComparison.Ordinal) == true)
                await calculator.ReplaceServiceAsync(new CliCalculator(), cancellationToken: token);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AuthenticatedTcpCommandsUseTheRemoteSchemaAndInvokeWithoutLocalProxies(bool portableOnly)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var gateway = new JsonGateway();
        var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = SharpLinkNode.CreateBuilder()
            .ListenTcp("cli", IPAddress.Loopback, 0)
            .OnPeerConnected(peer => { accepted.TrySetResult(peer.CanInvoke); return default; })
            .AllowDiscovery("cli")
            .Authenticate("cli", SharpLinkAuthenticator.CreateServer(static (request, _) =>
                ValueTask.FromResult(request.Payload.Span.SequenceEqual("cli-test"u8)
                    ? SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext("cli"))
                    : SharpLinkAuthenticationResult.Reject())));
        if (portableOnly) builder.RequirePortableWireProfile("cli");
        await using var server = builder.Build();
        await using var calculator = await server.CreateServiceAsync<ICliCalculator>(new CliCalculator(), Expose.On("cli"));
        await using var jsonApi = await server.CreateServiceAsync<IJsonGateway>(gateway, Expose.On("cli"));
        await server.StartAsync(guard.Token);
        var endpoint = server.GetLocalEndPoint("cli")!.ToString()!;
        var variable = "SHARPLINK_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "cli-test");
        try
        {
            string[] auth = ["--auth-env", variable];
            if (portableOnly)
            {
                // The listener's profile also restricts a client which only advertises support.
                var enforced = await Command(["list", endpoint, .. auth], guard.Token);
                Check(!enforced.Contains(nameof(IJsonGateway), StringComparison.Ordinal));
                auth = [.. auth, "--portable-only"];
            }
            var contract = typeof(ICliCalculator).FullName!;
            var listing = await Command(["list", endpoint, .. auth], guard.Token);
            Check(!await accepted.Task.WaitAsync(guard.Token));
            using var json = JsonDocument.Parse(listing);
            Check(json.RootElement.GetArrayLength() == (portableOnly ? 1 : 2));
            var entry = json.RootElement.EnumerateArray().Single(e => e.GetProperty("contractName").GetString() == contract);
            var id = entry.GetProperty("contractId").GetString()!;
            var document = await Command(["get", endpoint, id, .. auth], guard.Token);
            var schema = SharpLinkSchemaCodec.Decode(Encoding.UTF8.GetBytes(document));
            Check(schema.ContractId == Read<ICliCalculator>().ContractId);
            var source = await Command(["pull", endpoint, contract, .. auth], guard.Token);
            Check(source == ContractSource.Generate(schema));
            Check(source.Contains("Complete = 18446744073709551615,", StringComparison.Ordinal));
            var state = await Command(["call", endpoint, contract, "EchoStateAsync", "--json",
                """{"state":18446744073709551615}""", .. auth], guard.Token);
            Check(state.Trim() == "18446744073709551615");
            // This test assembly includes other, deliberately undisclosed contracts.
            var folder = Directory.CreateTempSubdirectory("sharplink-cli-assembly-");
            try
            {
                var path = Path.Combine(folder.FullName, "Contracts.cs");
                await File.WriteAllTextAsync(path, "original", guard.Token);
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var exit = await CliProgram.RunAsync(["pull", endpoint, contract, "--assembly", "--verbose",
                    "--output", path, "--force", .. auth], stdout, stderr, guard.Token);
                Check(exit == 2 && stdout.ToString().Length == 0);
                var diagnostic = stderr.ToString();
                Check(diagnostic.Contains($"Contract {id} owner {schema.AssemblyHash}", StringComparison.Ordinal));
                Check(diagnostic.TrimEnd().EndsWith("Check assemblyHash.", StringComparison.Ordinal));
                Check(!diagnostic.Contains("cli-test", StringComparison.Ordinal));
                Check(await File.ReadAllTextAsync(path, guard.Token) == "original" && folder.GetFiles().Length == 1);

                var firstId = json.RootElement.EnumerateArray()
                    .First(e => e.GetProperty("assemblyHash").GetString() == schema.AssemblyHash.ToString())
                    .GetProperty("contractId").GetString();
                using var changed = new ReplaceAfterList(calculator, guard.Token);
                exit = await CliProgram.RunAsync(["pull", endpoint, contract, "--assembly", "--verbose",
                    "--output", path, "--force", .. auth], stdout, changed, guard.Token);
                Check(exit == 2 && stdout.ToString().Length == 0);
                Check(changed.ToString().TrimEnd().EndsWith($"Check catalogRevision. Contract {firstId}.", StringComparison.Ordinal));
                Check(await File.ReadAllTextAsync(path, guard.Token) == "original" && folder.GetFiles().Length == 1);
            }
            finally { folder.Delete(recursive: true); }
            var sum = await Command(["call", endpoint, contract, "AddAsync", "--json", "[19,23]", .. auth], guard.Token);
            Check(sum.Trim() == "42");

            // AddAsync itself is portable but LabelAsync in the same contract uses a generated CLR string.
            var mixed = await Command(["call", endpoint, typeof(IJsonGateway).FullName!, "AddAsync", "--json",
                "[19,23]", .. auth], guard.Token, portableOnly ? 4 : 0);
            Check(gateway.AddCalls == (portableOnly ? 0 : 1));
            if (!portableOnly) Check(mixed.Trim() == "42");
            var streamed = await Command(["call", endpoint, contract, "SumAsync", "--json", "[2]",
                "--streams", """{"rows":[18,22]}""", .. auth], guard.Token);
            Check(streamed.Trim() == "42");
            var repeated = await Command(["call", endpoint, contract, "RepeatAsync", "--streams",
                """{"rows":[17,25]}""", .. auth], guard.Token);
            Check(repeated.Trim().ReplaceLineEndings("\n") == """
                {"type":"item","seq":0,"data":17}
                {"type":"item","seq":1,"data":25}
                {"type":"terminal","count":2,"status":"ok"}
                """.ReplaceLineEndings("\n"));
            await Command(["get", endpoint, "IMissing", .. auth], guard.Token, 4);
            await Command(["call", endpoint, nameof(ICliCalculator), "SumAsync", "--json", "[2]",
                "--streams", """{"unknown":[1]}""", .. auth], guard.Token, 2);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await server.StopAsync(TimeSpan.FromSeconds(2), stop.Token);
        }
    }

    private static async Task<string> Command(string[] args, CancellationToken ct, int expected = 0)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await CliProgram.RunAsync(args, output, error, ct).WaitAsync(TimeSpan.FromSeconds(10));
        if (exit != expected)
            throw new InvalidOperationException($"Unexpected {args[0]} exit {exit}, expected {expected}. {error}");
        if (exit != 0)
            Check(output.ToString().Length == 0);
        return output.ToString();
    }

    private static SharpLinkContractSchema Read<T>()
        => SharpLinkSchemaCodec.Decode(SharpLinkGeneratedSchemas.Get<T>());

    private static void Reject(SharpLinkContractSchema schema)
    {
        try
        {
            ContractSource.Generate(schema);
        }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid contract source was accepted.");
    }

    private static void Check(bool condition, [CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition)
            throw new InvalidOperationException(expression);
    }
}
