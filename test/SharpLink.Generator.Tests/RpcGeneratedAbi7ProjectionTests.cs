using System;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public void GeneratedManifestAndSchemaFollowOnlyTheReachableCodecChange()
    {
        const string contract = """
            #nullable enable
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using SharpLink.Sdk;
            using SharpLink.Abstractions;
            [RpcContract, SharpLinkDiscoverable]
            public interface IStock : IService
            {
                ValueTask<int> Merge(IAsyncEnumerable<Row> left, int[]? weights,
                    IAsyncEnumerable<int> right, CancellationToken token);
                ValueTask<int> Ping(int value, CancellationToken token);
            }
            """;
        const string dto = """
            using SharpLink.Sdk;
            using SharpLink.Abstractions;
            public sealed class Row
            {
                [RpcMember(1)] public int Value { get; set; }
                public int Compute() => 5;
            }
            """;
        var baseCompilation = GeneratorTestHarness.CreateCompilation("StockContracts", "",
            [RealAbstractionsCompilationReference.Create()]).RemoveAllSyntaxTrees();
        var declarations = CSharpSyntaxTree.ParseText(contract, path: "/first/Stock.cs");
        var model = CSharpSyntaxTree.ParseText(dto, path: "/first/Row.cs");
        var original = baseCompilation.AddSyntaxTrees(declarations, model);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [((IIncrementalGenerator)new RpcGenerator()).AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));
        var initial = Analyze(original);
        var moved = Analyze(baseCompilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(dto.Replace("=> 5", "=> 9"), path: "/moved/Row.cs"),
            CSharpSyntaxTree.ParseText(contract, path: "/moved/Stock.cs")));
        Ensure(initial == moved, "File order, checkout location and business code changed the schema.");
        var changed = Analyze(original.ReplaceSyntaxTree(model,
            CSharpSyntaxTree.ParseText(dto.Replace("int Value", "long Value"), path: "/first/Row.cs")));
        var reasons = driver.GetRunResult().Results.Single().TrackedSteps
            .SelectMany(pair => pair.Value).SelectMany(step => step.Outputs)
            .GroupBy(output => output.Reason).ToDictionary(group => group.Key, group => group.Count());
        Ensure(reasons.Count > 0, "Expected incremental generator steps for the DTO edit.");
        Console.WriteLine("One DTO layout edit, tracked Roslyn outputs " +
            string.Join(", ", reasons.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}={pair.Value}")));
        Ensure(changed.Merge != initial.Merge && changed.Ping == initial.Ping,
            "Only signatures that depend on the changed physical layout should change.");

        (string Schema, ulong Merge, ulong Ping) Analyze(Compilation compilation)
        {
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
            var errors = diagnostics.Concat(output.GetDiagnostics())
                .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785").ToArray();
            Ensure(errors.Length == 0, FormatDiagnostics(errors));
            var generated = driver.GetRunResult().Results.Single().GeneratedSources;
            var tree = generated.Single(item => item.HintName == SchemaHint).SyntaxTree;
            var literal = tree.GetRoot().DescendantTokens().Single(t => t.IsKind(SyntaxKind.Utf8StringLiteralToken));
            using var json = JsonDocument.Parse(literal.ValueText);
            var methods = json.RootElement.GetProperty("methods").EnumerateArray()
                .ToDictionary(item => item.GetProperty("name").GetString()!);
            var merge = methods["Merge"];
            var request = json.RootElement.GetProperty("types")[merge.GetProperty("requestTypeIndex").GetInt32()];
            var fields = request.GetProperty("fields");
            Ensure(merge.GetProperty("hasCancellationToken").GetBoolean() &&
                merge.GetProperty("parameterLayout").GetString() == "svs" &&
                merge.GetProperty("streams").GetArrayLength() == 2 &&
                fields.GetArrayLength() == 1 && fields[0].GetProperty("name").GetString() == "weights" &&
                fields[0].GetProperty("isNullable").GetBoolean(), "Unexpected projected business argument slots.");
            return (literal.ValueText, merge.GetProperty("signatureHash").GetUInt64(),
                methods["Ping"].GetProperty("signatureHash").GetUInt64());
        }
    }
}
