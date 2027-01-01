using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public void NullablePayloadsPreserveUseSiteAnnotationsWithOneCodecPerRuntimeType()
    {
        const string optional = """
            [RpcMember(1)] public byte[]? Bytes { get; set; }
            [RpcMember(2)] public Dictionary<string, string?>? Tags { get; set; }
            [RpcMember(5)] public Box<Dictionary<string, string?>?>? OptionalBox { get; set; }
            [RpcMember(7)] public string[]? OptionalArray { get; set; }
            [RpcMember(8)] public string?[] OptionalItems { get; set; } = [];
            """;
        const string required = """
            [RpcMember(3)] public byte[] Data { get; set; } = [];
            [RpcMember(4)] public Dictionary<string, string> Labels { get; set; } = new();
            [RpcMember(6)] public Box<Dictionary<string, string>> RequiredBox { get; set; } = new();
            """;
        const string find = "Task<Product?> FindAsync(Guid id, CancellationToken token);";
        const string echo = "ValueTask<Product> EchoAsync(Product value, CancellationToken token);";

        var reference = RealAbstractionsCompilationReference.Create();
        foreach (var nullableFirst in new[] { true, false })
        {
            var source = $$"""
                #nullable enable
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                using System.Collections.Generic;
                using SharpLink.Sdk;
                using SharpLink.Abstractions;

                namespace Catalog;

                public sealed class Box<T>
                {
                    [RpcMember(1)] public T Value { get; set; } = default!;
                    [RpcMember(2)] public Dictionary<string, string?>? Extra { get; set; }
                }

                public sealed class Product
                {
                    {{(nullableFirst ? optional : required)}}
                    {{(nullableFirst ? required : optional)}}
                }

                [RpcContract, SharpLinkDiscoverable]
                public interface IProducts : IService
                {
                    {{(nullableFirst ? find : echo)}}
                    {{(nullableFirst ? echo : find)}}
                    [NonCancellable, Oneway] ValueTask NotifyAsync(Product product);
                    ValueTask<Dictionary<string, string?>?> UpdateAsync(
                        Dictionary<string, string?>? tags, CancellationToken token);
                    IAsyncEnumerable<Product> JoinAsync(IAsyncEnumerable<int> left, int position,
                        IAsyncEnumerable<int> right, CancellationToken token);
                    IAsyncEnumerable<Product?> RelayAsync(IAsyncEnumerable<Product?> rows, CancellationToken token);
                }
                """;
            var input = GeneratorTestHarness.CreateCompilation("NullableCatalog", source, [reference]);
            input = input.WithOptions(input.Options.WithGeneralDiagnosticOption(ReportDiagnostic.Error));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(new RpcGenerator());
            driver = driver.RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);
            var failures = diagnostics.Concat(output.GetDiagnostics())
                .Where(static d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning).ToArray();
            Ensure(failures.Length == 0, FormatDiagnostics(failures));

            var generated = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(tree => tree.ToString()));
            const string map = "global::System.Collections.Generic.Dictionary<string, string?>?";
            Ensure(generated.Contains("IRpcSizedCodec<byte[]?>", StringComparison.Ordinal) &&
                   generated.Contains($"IRpcSizedCodec<{map}>", StringComparison.Ordinal) &&
                   generated.Contains($"{map} local_Tags", StringComparison.Ordinal) &&
                   generated.Contains($"{map} local_Extra", StringComparison.Ordinal) &&
                   generated.Contains("Dictionary<string, string> local_Value", StringComparison.Ordinal) &&
                   generated.Contains("IRpcCodec<global::Catalog.Product?> __responseCodec_", StringComparison.Ordinal),
                "Snapshots, decoded locals and RPC response bindings must preserve use-site annotations.");
            Ensure(CountOccurrences(generated, ": IRpcCodec<global::System.Collections.Generic.Dictionary<string, string>>") == 1 &&
                   CountOccurrences(generated, ": IRpcCodec<global::Catalog.Product>, IRpcSizedCodec<") == 1,
                "Nullable annotations must not create extra codec implementations.");
        }
    }
}
