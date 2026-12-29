using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void SchemaKeepsConstructedMemberNullabilityInEitherDeclarationOrder(bool optionalFirst)
    {
        const string optional = "[RpcMember(1)] public Box<string?> Optional { get; set; } = new();";
        const string strict = "[RpcMember(2)] public Box<string> Strict { get; set; } = new();";
        var source = $$"""
            #nullable enable
            using System.Threading.Tasks;
            using SharpLink.Abstractions;
            using SharpLink.Sdk;
            namespace Catalog;

            public sealed class Box<T>
            {
                [RpcMember(1)] public T Value { get; set; } = default!;
                [RpcMember(2)] public T Copy = default!;
            }

            public sealed class Pair
            {
                {{(optionalFirst ? optional : strict)}}
                {{(optionalFirst ? strict : optional)}}
            }

            [RpcContract, SharpLinkDiscoverable]
            public interface IPairs : IService
            {
                [NonCancellable] ValueTask<Pair> EchoAsync(Pair pair);
            }
            """;
        var result = GeneratorTestHarness.Run("GenericSchema", source, [RealAbstractionsCompilationReference.Create()]);
        Ensure(!result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785"),
            FormatDiagnostics(result.Diagnostics));
        var tree = result.Results.Single().GeneratedSources.Single(item => item.HintName == SchemaHint).SyntaxTree;
        var literal = tree.GetRoot().DescendantTokens().Single(t => t.IsKind(SyntaxKind.Utf8StringLiteralToken));
        using var document = JsonDocument.Parse(literal.ValueText);
        var root = document.RootElement;
        var types = root.GetProperty("types");
        var pair = types[root.GetProperty("methods")[0].GetProperty("responseTypeIndex").GetInt32()];
        var fields = pair.GetProperty("fields").EnumerateArray().ToDictionary(
            f => f.GetProperty("name").GetString()!, f => f.GetProperty("typeIndex").GetInt32());
        Ensure(fields["Optional"] != fields["Strict"], "Constructed DTOs must keep separate schema entries.");
        foreach (var (name, index) in fields)
        {
            var members = types[index].GetProperty("fields");
            Ensure(members.GetArrayLength() == 2, "Both the field and property must be described.");
            foreach (var member in members.EnumerateArray())
            {
                var nullable = member.TryGetProperty("isNullable", out var flag) && flag.GetBoolean();
                Ensure(nullable == (name == "Optional"), $"Unexpected nullability in {name} with optionalFirst={optionalFirst}.");
            }
        }
    }
}
