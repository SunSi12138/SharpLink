using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    private const string SchemaHint = "SharpLink.GeneratedSchemas.g.cs";

    [Test]
    public void UnmarkedContractsDoNotEmitOrReferenceSchemas()
    {
        var result = GeneratorTestHarness.Run("Unmarked", """
            using SharpLink.Sdk;
            using System.Threading.Tasks;
            [RpcContract]
            public interface IPrivate : IService
            {
                [NonCancellable] ValueTask<int> Call(int value);
            }
            """, [RealAbstractionsCompilationReference.Create()]);
        Ensure(result.Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error && d.Id != "CS8785"),
            FormatDiagnostics(result.Diagnostics));
        Ensure(result.GeneratedTrees.Length > 0 && !result.GeneratedTrees.Any(tree =>
            tree.ToString().Contains("ISharpLinkGeneratedSchemaManifest", StringComparison.Ordinal) ||
            tree.FilePath.EndsWith(SchemaHint, StringComparison.Ordinal)), "unmarked contracts must not emit schemas");
    }

    [Test]
    [Arguments("true", 2)]
    [Arguments("FALSE", 1)]
    [Arguments("invalid", 1)]
    public void ProjectSchemaOptInIsExplicitAndPreservesContractOverrides(string setting, int count)
    {
        var input = GeneratorTestHarness.CreateCompilation("ProjectOptIn", """
            using System.Threading.Tasks;
            using SharpLink.Abstractions;
            using SharpLink.Sdk;
            [RpcContract] public interface IFirst : IService { [NonCancellable] ValueTask<int> Read(); }
            [RpcContract, SharpLinkDiscoverable(Version = "contract-label")]
            public interface ISecond : IService { [NonCancellable] ValueTask<int> Read(); }
            """, [RealAbstractionsCompilationReference.Create()]);
        var options = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string>
        {
            ["build_property.SharpLinkGenerateContractSchemas"] = setting
        });
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new RpcGenerator().AsSourceGenerator()],
            [], CSharpParseOptions.Default, options);
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);
        var errors = diagnostics.Concat(output.GetDiagnostics()).Where(d =>
            d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785").ToArray();
        Ensure(errors.Length == 0, FormatDiagnostics(errors));
        var tree = driver.GetRunResult().GeneratedTrees.Single(t => t.FilePath.EndsWith(SchemaHint, StringComparison.Ordinal));
        var documents = tree.GetRoot().DescendantTokens().Where(t => t.IsKind(SyntaxKind.Utf8StringLiteralToken))
            .Select(t => t.ValueText).ToArray();
        Ensure(documents.Length == count && documents.Count(t => t.Contains("contract-label", StringComparison.Ordinal)) == 1,
            "the project opt-in must neither drop nor duplicate explicit per-contract schemas");
    }

    [Test]
    public void SchemaRegistrationPublishesExactContractAndMethodIdentitiesAndWireShapes()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using SharpLink.Abstractions;
            using SharpLink.Sdk;

            namespace Products;

            public enum Rank : ushort { Normal = 0, First = 1 }

            public sealed class Product
            {
                [RpcMember(11)] public string? Label { get; set; }
                [RpcMember(4)] public int? Count { get; set; }
                [RpcMember(16)] public Dictionary<string, string?>? Attributes { get; set; }
                [RpcMember(7)] public Rank Rank { get; set; }
                [RpcMember(20)] public byte[] Data { get; set; } = [];
                [RpcIgnore] public int Ignored { get; set; }
            }

            [RpcContract, SharpLinkDiscoverable(Version = "版本 \"β\"")]
            public interface ICatalog : IService
            {
                [Idempotent]
                ValueTask<Product?> FindAsync(string? text, int id, Product filter, CancellationToken cancellationToken);
                [Oneway, NonCancellable] Task Notify();
                IAsyncEnumerable<int> Watch(int[] ids, CancellationToken cancellationToken);
                Task<int> Put(IAsyncEnumerable<Product> rows, CancellationToken cancellationToken);
                IAsyncEnumerable<int> Reflect(IAsyncEnumerable<int> input, CancellationToken cancellationToken);
                Task<int> Join(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, CancellationToken cancellationToken);
            }

            [RpcContract]
            public interface IHidden : IService
            {
                [NonCancellable] Task<int> Call();
            }

            public static class Probe
            {
                public static byte[] Read()
                {
                    if (!SharpLinkGeneratedSchemas.Get<IHidden>().IsEmpty)
                        throw new Exception("Unmarked contract was exposed.");
                    var bytes = SharpLinkGeneratedSchemas.Get<ICatalog>().ToArray();
                    if (!SharpLinkGeneratedSchemas.Get(typeof(ICatalog)).SequenceEqual(bytes))
                        throw new Exception("Typed and untyped lookup disagree.");
                    var manifest = SharpLink.Abstractions.Generated.SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
                        .OfType<SharpLink.Abstractions.Generated.ISharpLinkGeneratedSchemaManifest>()
                        .Single(m => m.OwnerAssembly == typeof(ICatalog).Assembly);
                    using var legacy = JsonDocument.Parse(manifest.GetSchema(typeof(ICatalog)).ToArray());
                    if (legacy.RootElement.TryGetProperty("enums", out _))
                        throw new Exception("A 4.0 reader cannot accept enum declarations.");
                    var contract = SharpLink.Abstractions.Generated.SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
                        .SelectMany(m => m.Contracts).Single(c => c.ContractType == typeof(ICatalog));
                    using var document = JsonDocument.Parse(bytes);
                    var root = document.RootElement;
                    if (contract.ContractId != root.GetProperty("contractId").GetInt64())
                        throw new Exception("Wrong contract ID.");
                    foreach (var entry in root.GetProperty("methods").EnumerateArray())
                    {
                        var method = contract.Methods.Single(m => m.Name == entry.GetProperty("name").GetString());
                        if (method.MethodId != entry.GetProperty("methodId").GetInt64() ||
                            method.SignatureHash == 0 || method.SignatureHash != entry.GetProperty("signatureHash").GetUInt64())
                            throw new Exception("Schema and runtime method identities disagree.");
                    }
                    return bytes;
                }
            }
            """;

        var reference = RealAbstractionsCompilationReference.Create();
        var input = GeneratorTestHarness.CreateCompilation("SchemaProbe", source, [reference]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RpcGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);
        Ensure(diagnostics.All(d => d.Severity != DiagnosticSeverity.Error && d.Id != "CS8785"),
            FormatDiagnostics(diagnostics));
        var generated = driver.GetRunResult().Results.Single().GeneratedSources.Single(x => x.HintName == SchemaHint);
        Ensure(generated.SourceText.ToString().Contains("\"u8;", StringComparison.Ordinal),
            "generated schema data must be a static UTF-8 literal");
        using var image = new MemoryStream();
        var result = output.Emit(image);
        Ensure(result.Success, FormatDiagnostics(result.Diagnostics));

        var context = new AssemblyLoadContext("SchemaProbe", isCollectible: true);
        byte[] bytes;
        try
        {
            context.LoadFromAssemblyPath(reference.Display!);
            image.Position = 0;
            var assembly = context.LoadFromStream(image);
            bytes = (byte[])assembly.GetType("Products.Probe", throwOnError: true)!
                .GetMethod("Read")!.Invoke(null, null)!;
        }
        finally
        {
            context.Unload();
        }

        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Ensure(root.GetProperty("contractName").GetString() == "ICatalog" &&
               root.GetProperty("namespace").GetString() == "Products" &&
               root.GetProperty("version").GetString() == "版本 \"β\"", "contract metadata must round-trip");
        var methods = root.GetProperty("methods").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!);
        var types = root.GetProperty("types");
        JsonElement TypeOf(JsonElement field) => types[field.GetProperty("typeIndex").GetInt32()];
        static int Kind(JsonElement element) => element.GetProperty("kind").GetInt32();
        static bool Flag(JsonElement element, string name) => element.TryGetProperty(name, out var flag) && flag.GetBoolean();

        var declaration = root.GetProperty("enums")[0];
        Ensure(Kind(TypeOf(declaration)) == 18 &&
            declaration.GetProperty("members")[0].GetProperty("name").GetString() == "First" &&
            declaration.GetProperty("members")[0].GetProperty("value").GetString() == "1",
            "an enriched document must include original enum values in ordinal name order");
        var find = methods["FindAsync"];
        Ensure(Kind(find) == 0 && Flag(find, "isIdempotent") && Flag(find, "responseNullable"), "unary flags");
        var args = types[find.GetProperty("requestTypeIndex").GetInt32()];
        var parameters = args.GetProperty("fields");
        Ensure(Kind(args) == 10 && parameters.GetArrayLength() == 3 &&
            parameters[0].GetProperty("name").GetString() == "text" && Flag(parameters[0], "isNullable") &&
            Flag(parameters[0], "isLengthDelimited") && !Flag(parameters[1], "isLengthDelimited") &&
            Flag(parameters[2], "isLengthDelimited"), "argument order, length prefixes and control exclusion");
        Ensure(parameters[2].GetProperty("typeIndex").GetInt32() == find.GetProperty("responseTypeIndex").GetInt32(),
            "nullable references must share a DTO definition");
        var product = TypeOf(parameters[2]);
        var fields = product.GetProperty("fields");
        Ensure(Kind(product) == 23 && fields.GetArrayLength() == 5 &&
               fields[0].GetProperty("fieldId").GetInt32() == 4 && Kind(TypeOf(fields[0])) == 30 &&
               Kind(TypeOf(fields[1])) == 18 && Kind(TypeOf(fields[2])) == 24 &&
               Flag(fields[2], "isNullable") && Kind(TypeOf(fields[3])) == 26 &&
               Flag(TypeOf(fields[3]), "elementNullable") && Kind(TypeOf(fields[4])) == 6,
            "tagged DTO field order, nullable scalar, enum, string, dictionary and byte array");
        Ensure(Kind(methods["Notify"]) == 1 && Flag(methods["Notify"], "isOneWay") &&
               methods["Notify"].GetProperty("requestTypeIndex").GetInt32() == -1 &&
               methods["Notify"].GetProperty("responseTypeIndex").GetInt32() == -1, "empty notification");
        Ensure(Kind(methods["Put"]) == 2 && methods["Put"].GetProperty("streamParameterName").GetString() == "rows" &&
               Kind(methods["Watch"]) == 3 && Kind(methods["Reflect"]) == 4 &&
               Kind(methods["Join"]) == 5 && methods["Join"].GetProperty("streams").GetArrayLength() == 2,
            "client, server, duplex and named streams");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void DiscoverableSharpPackObjectsUseTheirActualStringLayout(bool sharpPackable)
    {
        var source = BuildSharpPackContractSource("""
            global::System.Threading.Tasks.Task<Item> Read(Item item, global::System.Threading.CancellationToken token);
            """, """
            public sealed class Item { public string Name { get; set; } = ""; }
            namespace SharpLink.Abstractions
            {
                [AttributeUsage(AttributeTargets.Interface)]
                public sealed class SharpLinkDiscoverableAttribute : Attribute { }
            }
            """).Replace("[SharpLink.Sdk.RpcContract]",
                "[SharpLink.Sdk.RpcContract, SharpLink.Abstractions.SharpLinkDiscoverable]", StringComparison.Ordinal);
        if (sharpPackable)
            source = source.Replace("public sealed class Item", "[SharpPack.SharpPackable] public sealed partial class Item",
                StringComparison.Ordinal);
        var result = GeneratorTestHarness.Run("DiscoverableSidecar", source);
        Ensure(!result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785"),
            FormatDiagnostics(result.Diagnostics));
        var tree = result.Results.Single().GeneratedSources.Single(item => item.HintName == SchemaHint).SyntaxTree;
        var literal = tree.GetRoot().DescendantTokens().Single(t => t.IsKind(SyntaxKind.Utf8StringLiteralToken));
        using var json = JsonDocument.Parse(literal.ValueText);
        var types = json.RootElement.GetProperty("types");
        var product = types.EnumerateArray().Single(t => t.GetProperty("kind").GetInt32() == 7);
        var name = product.GetProperty("fields")[0];
        Ensure(types[name.GetProperty("typeIndex").GetInt32()].GetProperty("kind").GetInt32() == 5,
            "SharpPack object members must use SharpPack string encoding");
    }

    [Test]
    public void DiscoverableContractsRejectAmbiguousOrUnsupportedWireLayoutsAndOversizedSchemas()
    {
        var reference = RealAbstractionsCompilationReference.Create();
        foreach (var members in new[]
        {
            "[NonCancellable] Task<int> Read(int x); [NonCancellable] Task<int> Read(long x);",
            "[NonCancellable] Task<Raw> Read();",
            "[NonCancellable] Task<Dictionary<int, string>> Read();",
            string.Join("\n", Enumerable.Range(0, 257).Select(i => $"[NonCancellable] Task<int> Read{i}();"))
        })
        {
            var source = $$"""
                using System.Collections.Generic;
                using System.Threading.Tasks;
                using SharpLink.Sdk;
                using SharpLink.Abstractions;
                public struct Raw { public int Value; }
                [RpcContract, SharpLinkDiscoverable]
                public interface IInvalid : IService
                {
                    {{members}}
                }
                """;
            var result = GeneratorTestHarness.Run("BadSchema", source, [reference]);
            Ensure(result.Diagnostics.Any(d => d.Id == "SHARPLINK067" && d.Severity == DiagnosticSeverity.Error)
                && !result.Diagnostics.Any(d => d.Id == "CS8785"), FormatDiagnostics(result.Diagnostics));
            Ensure(!result.GeneratedTrees.Any(t => t.FilePath.EndsWith(SchemaHint, StringComparison.Ordinal)),
                "invalid schema should fail closed");
        }
    }
}
