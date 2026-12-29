using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public void RequiredMemberConflictOmitsOnlyTheAffectedSchema(bool optionalFirst, bool compilerRequired)
    {
        // Each case is its own compilation. The first parameter fixes the single
        // CLR codec's required-member null policy for this entire assembly.
        var parameters = optionalFirst
            ? "Box<string?> optional, Box<string> strict"
            : "Box<string> strict, Box<string?> optional";
        var declaration = compilerRequired
            ? "public required T Value { get; set; }"
            : "[RpcRequired] public T Value { get; set; } = default!;";
        var source = $$"""
            #nullable enable
            using System.Threading.Tasks;
            using SharpLink.Abstractions;
            using SharpLink.Sdk;
            namespace Catalog;

            public sealed class Box<T>
            {
                [RpcMember(1)] {{declaration}}
            }

            [RpcContract, SharpLinkDiscoverable]
            public interface IMixed : IService
            {
                [NonCancellable] ValueTask<Box<string?>> EchoAsync({{parameters}});
            }

            [RpcContract, SharpLinkDiscoverable]
            public interface IUnaffected : IService
            {
                [NonCancellable] ValueTask<int> GetAsync(int value);
            }
            """;
        var input = GeneratorTestHarness.CreateCompilation("RequiredSchema", source, [RealAbstractionsCompilationReference.Create()]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RpcGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);
        var warning = diagnostics.SingleOrDefault(d => d.Id == "SHARPLINK069");
        Ensure(warning is { Severity: DiagnosticSeverity.Warning } &&
               warning.GetMessage().Contains("IMixed", StringComparison.Ordinal) &&
               warning.GetMessage().Contains("Value", StringComparison.Ordinal) &&
               warning.GetMessage().Contains("separate DTO types", StringComparison.Ordinal),
            "A conflicting required member needs an actionable discovery warning. " + FormatDiagnostics(diagnostics));
        Ensure(!diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785"),
            FormatDiagnostics(diagnostics));
        var tree = driver.GetRunResult().Results.Single().GeneratedSources.Single(item => item.HintName == SchemaHint).SyntaxTree;
        var literal = tree.GetRoot().DescendantTokens().Single(t => t.IsKind(SyntaxKind.Utf8StringLiteralToken));
        using var schema = JsonDocument.Parse(literal.ValueText);
        Ensure(schema.RootElement.GetProperty("contractName").GetString() == "IUnaffected",
            "A conflicting schema must not hide other discoverable contracts.");
        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        Ensure(emit.Success, FormatDiagnostics(emit.Diagnostics));
    }

    [Test]
    public void RequiredConflictWithoutSchemaOptInKeepsNativeGeneration()
    {
        var result = GeneratorTestHarness.Run("RequiredNative", """
            #nullable enable
            using System.Threading.Tasks;
            using SharpLink.Sdk;
            public sealed class Box<T>
            {
                [RpcMember(1), RpcRequired] public T Value = default!;
            }

            [RpcContract]
            public interface INative : IService
            {
                [NonCancellable] ValueTask<Box<string?>> EchoAsync(Box<string> strict, Box<string?> optional);
            }
            """, [RealAbstractionsCompilationReference.Create()]);
        Ensure(!result.Diagnostics.Any(d => d.Severity is DiagnosticSeverity.Warning or DiagnosticSeverity.Error),
            FormatDiagnostics(result.Diagnostics));
        Ensure(result.GeneratedTrees.Length > 0 && !result.GeneratedTrees.Any(t => t.FilePath.EndsWith(SchemaHint, StringComparison.Ordinal)),
            "An unmarked contract must not be enrolled in schema checks.");
    }
}
