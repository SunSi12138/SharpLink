using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    private const string InlineEnumPreamble = """
        #nullable enable
        using System.Threading.Tasks;
        using SharpLink.Abstractions;
        using SharpLink.Sdk;

        namespace Catalog;

        public enum CliState : ulong { Ready = 1, Legacy = 1, Complete = ulong.MaxValue }

        public sealed class CliProduct
        {
            [RpcMember(22)] public CliState? State { get; set; }
            [RpcMember(23)] public CliState? Previous { get; set; }
            [RpcMember(24)] public CliState Initial { get; set; }
        }
        """;

    [Test]
    public void HiddenNullableEnumRootDoesNotChangeTheTaggedFieldLayout()
    {
        var source = InlineEnumPreamble + "\n" + """
            [RpcContract, SharpLinkDiscoverable]
            public interface ICliProducts : IService
            {
                [NonCancellable] ValueTask<CliProduct> EchoAsync(CliProduct product, CliState current);
            }

            [RpcContract]
            public interface IRaw : IService
            {
                [NonCancellable] ValueTask<CliState?> EchoAsync(CliState? value);
            }
            """;
        var input = GeneratorTestHarness.CreateCompilation("InlineEnum", source,
            [RealAbstractionsCompilationReference.Create()]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RpcGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);
        Ensure(!diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785"),
            FormatDiagnostics(diagnostics));
        using var image = new MemoryStream();
        var result = output.Emit(image);
        Ensure(result.Success, FormatDiagnostics(result.Diagnostics));

        var trees = driver.GetRunResult().GeneratedTrees;
        Ensure(trees.Any(t => t.ToString().Contains("IRpcGeneratedUnsafeBlitCodecFactory", StringComparison.Ordinal)),
            "The unmarked contract must still have its standalone nullable enum factory.");
        var schema = trees.Single(t => t.FilePath.EndsWith(SchemaHint, StringComparison.Ordinal));
        var documents = schema.GetRoot().DescendantTokens().Where(t => t.IsKind(SyntaxKind.Utf8StringLiteralToken))
            .Select(t => t.ValueText).ToArray();
        Ensure(documents.Length == 2, "Only the marked contract emits legacy and enriched schemas.");
        var enriched = 0;
        foreach (var json in documents)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            Ensure(root.GetProperty("contractName").GetString() == "ICliProducts", "A hidden contract leaked.");
            var types = root.GetProperty("types");
            var method = root.GetProperty("methods")[0];
            var fields = types[method.GetProperty("responseTypeIndex").GetInt32()].GetProperty("fields");
            var nullable = Index(fields[0]);
            Ensure(nullable == Index(fields[1]) && Kind(types[nullable]) == 30,
                "Repeated inline fields must share one BuiltInNullable node.");
            foreach (var field in fields.EnumerateArray().Take(2))
                Ensure(field.GetProperty("isNullable").GetBoolean() && !field.TryGetProperty("isLengthDelimited", out _),
                    "The field tag encodes null or the fixed integer width.");
            var enumeration = types[nullable].GetProperty("elementTypeIndex").GetInt32();
            var args = types[method.GetProperty("requestTypeIndex").GetInt32()].GetProperty("fields");
            Ensure(enumeration == Index(fields[2]) && enumeration == Index(args[1]) &&
                   Kind(types[enumeration]) == 18 && Kind(types[types[enumeration].GetProperty("elementTypeIndex").GetInt32()]) == 16,
                "The nullable, fixed and ordinary enum uses must share the same UInt64-backed enum.");
            if (root.TryGetProperty("enums", out var declarations))
            {
                enriched++;
                Ensure(declarations.GetArrayLength() == 1 && Index(declarations[0]) == enumeration &&
                       declarations[0].GetProperty("members").GetArrayLength() == 3,
                    "Exactly one enum declaration must retain all values and aliases.");
            }
        }
        Ensure(enriched == 1, "The legacy schema must omit the enum extension.");

        static int Index(JsonElement field) => field.GetProperty("typeIndex").GetInt32();
        static int Kind(JsonElement type) => type.GetProperty("kind").GetInt32();
    }

    [Test]
    [Arguments("CliState?", "CliState?")]
    [Arguments("CliProduct", "CliState?")]
    [Arguments("CliState?", "CliProduct")]
    public void DiscoverableBareNullableEnumStillRejectsUnsafeBlit(string request, string response)
    {
        // Arguments are visited before the return type. The DTO-first case
        // ensures that a cached inline node cannot authorize the bare result.
        var source = InlineEnumPreamble + "\n" + $$"""
            [RpcContract, SharpLinkDiscoverable]
            public interface IRaw : IService
            {
                [NonCancellable] ValueTask<{{response}}> EchoAsync({{request}} value);
            }
            """;
        var result = GeneratorTestHarness.Run("BareEnum", source, [RealAbstractionsCompilationReference.Create()]);
        Ensure(result.Diagnostics.Any(d => d.Id == "SHARPLINK067" && d.Severity == DiagnosticSeverity.Error &&
                   d.GetMessage().Contains("UnsafeBlit", StringComparison.Ordinal)) &&
               !result.Diagnostics.Any(d => d.Id == "CS8785"), FormatDiagnostics(result.Diagnostics));
        Ensure(!result.GeneratedTrees.Any(t => t.FilePath.EndsWith(SchemaHint, StringComparison.Ordinal)),
            "An unsupported bare root cannot be exposed.");
    }
}
