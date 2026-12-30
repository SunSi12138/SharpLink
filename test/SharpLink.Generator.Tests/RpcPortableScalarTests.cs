using System;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public void PortableScalarsUseDedicatedWireHelpersAndLeaveClrTypesAsExtensions()
    {
        var result = GeneratorTestHarness.Run("PortableScalars", """
            using System;
            using System.Threading.Tasks;
            using SharpLink.Abstractions;
            using SharpLink.Sdk;

            public sealed class Event
            {
                [RpcMember(1)] public PortableTimestamp At { get; set; }
                [RpcMember(2)] public PortableUuid? Id { get; set; }
            }

            [RpcContract, SharpLinkDiscoverable]
            public interface IEvents : IService
            {
                [NonCancellable] ValueTask<Event> Store(PortableTimestamp at, PortableUuid id);
                [NonCancellable] ValueTask<DateTime> Legacy(DateTime at, Guid id);
            }
            """, [RealAbstractionsCompilationReference.Create()]);
        Ensure(result.Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error && d.Id != "CS8785"),
            FormatDiagnostics(result.Diagnostics));

        var generated = string.Join("\n", result.GeneratedTrees.Select(t => t.ToString()));
        foreach (var scalar in new[] { "PortableTimestamp", "PortableUuid" })
        {
            Ensure(generated.Contains("RpcGeneratedCodecWire.Write" + scalar + "(", StringComparison.Ordinal) &&
                   generated.Contains("RpcGeneratedCodecWire.Read" + scalar + "(", StringComparison.Ordinal),
                "Fixed DTO fields must use the portable scalar helpers, including nullable fields.");
        }

        var schema = result.Results.Single().GeneratedSources.Single(s => s.HintName == SchemaHint).SyntaxTree;
        var literal = schema.GetRoot().DescendantTokens().Single(t => t.IsKind(SyntaxKind.Utf8StringLiteralToken));
        using var json = JsonDocument.Parse(literal.ValueText);
        var types = json.RootElement.GetProperty("types").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
        Check("SharpLink.Abstractions.PortableTimestamp", 20, true);
        Check("SharpLink.Abstractions.PortableUuid", 21, true);
        Check("System.DateTime", 28, false);
        Check("System.Guid", 29, false);
        Check("Store.Arguments", 10, true);
        Check("Legacy.Arguments", 10, false);
        Ensure(types["Event"].GetProperty("kind").GetInt32() == 23, "Tagged class layout");

        void Check(string name, int kind, bool portable)
        {
            var type = types[name];
            Ensure(type.GetProperty("kind").GetInt32() == kind &&
                (!type.TryGetProperty("isPortable", out var marker) || marker.GetBoolean()) == portable, name);
        }
    }

    [Test]
    public void SharpPackObjectCannotExposeRawGuidStorageAsAnRfc4122Field()
    {
        var source = BuildSharpPackContractSource("""
            global::System.Threading.Tasks.Task<Item> Read(Item item, global::System.Threading.CancellationToken token);
            """, """
            public sealed class Item { public SharpLink.Abstractions.PortableUuid Id { get; set; } }
            namespace SharpLink.Abstractions
            {
                public readonly record struct PortableUuid(Guid Value);
                [AttributeUsage(AttributeTargets.Interface)]
                public sealed class SharpLinkDiscoverableAttribute : Attribute { }
            }
            """).Replace("[SharpLink.Sdk.RpcContract]",
                "[SharpLink.Sdk.RpcContract, SharpLink.Abstractions.SharpLinkDiscoverable]", StringComparison.Ordinal);
        var result = GeneratorTestHarness.Run("SharpPackPortableField", source);
        Ensure(result.Diagnostics.Any(d => d.Id == "SHARPLINK067" && d.GetMessage().Contains(
            "PortableUuid", StringComparison.Ordinal)) && !result.GeneratedTrees.Any(t =>
                t.FilePath.EndsWith(SchemaHint, StringComparison.Ordinal)), FormatDiagnostics(result.Diagnostics));
    }
}
