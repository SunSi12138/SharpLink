using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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
                    IAsyncEnumerable<int> right, CancellationToken token, SharpLinkCallContextValue context = default);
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
        // GeneratorDriver is immutable. Fork *each* experiment from the same populated cache.
        var baseline = AnalyzeProjection(driver, original, "int", inspectReferences: true);
        var relocated = AnalyzeProjection(baseline.Driver, baseCompilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(contract, path: "/moved/Stock.cs"),
            CSharpSyntaxTree.ParseText(dto, path: "/moved/Row.cs")), "int");
        var reordered = AnalyzeProjection(baseline.Driver, baseCompilation.AddSyntaxTrees(model, declarations), "int");
        var body = AnalyzeProjection(baseline.Driver, EditRow("=> 5", "=> 9"), "int");
        foreach (var control in new[] { relocated, reordered, body })
            Ensure(baseline.Sources.SequenceEqual(control.Sources), "A non-contract edit changed generated sources.");

        var changed = AnalyzeProjection(baseline.Driver, EditRow("int Value", "long Value"), "long");
        Ensure(changed.ContractId == baseline.ContractId && changed.MergeId == baseline.MergeId &&
               changed.PingId == baseline.PingId, "A field layout edit changed a contract or method ID.");
        Ensure(changed.Merge != baseline.Merge && changed.Ping == baseline.Ping,
            "Only signatures that depend on the changed physical layout should change.");

        CheckDtoPropagation(baseline, changed);

        Compilation EditRow(string before, string after) => original.ReplaceSyntaxTree(model,
            CSharpSyntaxTree.ParseText(dto.Replace(before, after), path: model.FilePath));
    }

    private sealed record GeneratedProjection(GeneratorDriver Driver, (string Name, string Text)[] Sources,
        long ContractId, long MergeId, long PingId, ulong Merge, ulong Ping);

    private static void CheckDtoPropagation(GeneratedProjection baseline, GeneratedProjection changed)
    {
        var delta = changed.Sources.Except(baseline.Sources).Select(s => s.Name).ToArray();
        Ensure(delta.SequenceEqual(["SharpLink.ContractManifest.g.cs", "SharpLink.GeneratedAssemblyManifest.g.cs",
                "SharpLink.GeneratedCodecs.g.cs", SchemaHint]) &&
            baseline.Sources.Select(s => s.Name).SequenceEqual(changed.Sources.Select(s => s.Name)),
            "Unexpected changed artifacts: " + string.Join(", ", delta));

        var steps = changed.Driver.GetRunResult().Results.Single().TrackedSteps;
        var outputs = steps.Values.SelectMany(group => group).SelectMany(step => step.Outputs).ToArray();
        var sinks = steps["SourceOutput"].SelectMany(step => step.Outputs).ToArray();
        // Named steps omit intermediate nodes. Walk every source output back to its inputs once.
        var graph = new HashSet<IncrementalGeneratorRunStep>();
        foreach (var sink in steps["SourceOutput"]) Visit(sink);
        void Visit(IncrementalGeneratorRunStep step)
        {
            if (!graph.Add(step)) return;
            foreach (var (source, _) in step.Inputs) Visit(source);
        }
        int modified = graph.Count(step => step.Outputs.Any(o => o.Reason == IncrementalStepRunReason.Modified));
        var evidence = $"Row.Value int -> long, Roslyn {typeof(Compilation).Assembly.GetName().Version}, " +
            $"modified nodes={modified}/{graph.Count}, named outputs " +
            string.Join(", ", outputs.GroupBy(o => o.Reason).OrderBy(g => g.Key).Select(g => $"{g.Key}={g.Count()}")) +
            $", SourceOutput modified={sinks.Count(o => o.Reason == IncrementalStepRunReason.Modified)}/{sinks.Length}, " +
            "changed files=" + string.Join(", ", delta);
        Console.WriteLine(evidence);
        // These counts refer to our single DTO + one contract under the repository's pinned Roslyn.
        Ensure(graph.Count == 79 && modified == 35 && outputs.Length == 42 &&
            outputs.Count(o => o.Reason == IncrementalStepRunReason.Modified) == 20 &&
            outputs.Count(o => o.Reason == IncrementalStepRunReason.Unchanged) == 5 &&
            outputs.Count(o => o.Reason == IncrementalStepRunReason.Cached) == 17 &&
            sinks.Length == 9 && sinks.Count(o => o.Reason == IncrementalStepRunReason.Modified) == 5 &&
            sinks.Count(o => o.Reason == IncrementalStepRunReason.Cached) == 4 &&
            steps["SharpLink.ContractManifestAnalysis"].Single().Outputs.Single().Reason == IncrementalStepRunReason.Modified,
            evidence);
    }

    private static GeneratedProjection AnalyzeProjection(GeneratorDriver seed, Compilation compilation,
        string valueType, bool inspectReferences = false)
    {
        var next = seed.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = diagnostics.Concat(output.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785").ToArray();
        Ensure(errors.Length == 0, FormatDiagnostics(errors));
        if (inspectReferences) CheckProjectedAssembly(output);
        var generated = next.GetRunResult().Results.Single().GeneratedSources;
        SyntaxNode Root(string suffix) => generated.Single(item =>
            item.HintName.EndsWith(suffix, StringComparison.Ordinal)).SyntaxTree.GetRoot();
        var literal = Root(SchemaHint).DescendantTokens().Single(t => t.IsKind(SyntaxKind.Utf8StringLiteralToken));
        using var json = JsonDocument.Parse(literal.ValueText);
        var schema = json.RootElement;
        var contractId = schema.GetProperty("contractId").GetInt64();
        var methods = schema.GetProperty("methods").EnumerateArray()
            .ToDictionary(item => item.GetProperty("name").GetString()!);
        var merge = methods["Merge"];
        var proxy = Root("_ProxyImpl.g.cs");
        var stub = Root("_Stub.g.cs");
        var assembly = Root("SharpLink.GeneratedAssemblyManifest.g.cs");
        CheckBusinessSlots(Root("SharpLink.ContractManifest.g.cs"), schema, merge, valueType);
        CheckInvocationDescriptors(output, proxy, stub, assembly, contractId, methods.Values);
        CheckProxyAndStubSlots(output, proxy, Root("_Proxy.g.cs"), stub);
        return new(next, generated.OrderBy(s => s.HintName, StringComparer.Ordinal)
                .Select(s => (s.HintName, s.SourceText.ToString())).ToArray(), contractId,
            merge.GetProperty("methodId").GetInt64(), methods["Ping"].GetProperty("methodId").GetInt64(),
            merge.GetProperty("signatureHash").GetUInt64(), methods["Ping"].GetProperty("signatureHash").GetUInt64());
    }

    private static void CheckProjectedAssembly(Compilation output)
    {
        using var image = new MemoryStream();
        var emitted = output.Emit(image);
        Ensure(emitted.Success, FormatDiagnostics(emitted.Diagnostics));
        image.Position = 0;
        using var pe = new PEReader(image);
        var metadata = pe.GetMetadataReader();
        var references = metadata.AssemblyReferences
            .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();
        Ensure(references.Contains("SharpLink.Abstractions") && !references.Any(name =>
            name is "SharpLink.Runtime" or "SharpLink.Generator" || name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)),
            "Unexpected generated assembly references: " + string.Join(", ", references));
    }

    private static void CheckBusinessSlots(SyntaxNode manifestSource, JsonElement schema, JsonElement merge, string valueType)
    {
        var types = schema.GetProperty("types");
        var fields = types[merge.GetProperty("requestTypeIndex").GetInt32()].GetProperty("fields");
        var streams = merge.GetProperty("streams");
        Ensure(schema.GetProperty("methods").GetArrayLength() == 2 && merge.GetProperty("hasCancellationToken").GetBoolean() &&
            merge.GetProperty("parameterLayout").GetString() == "svs" &&
            merge.GetProperty("kind").GetInt32() == 5 && streams.GetArrayLength() == 2 &&
            fields.GetArrayLength() == 1, "Unexpected projected business argument slots.");
        var row = types[streams[0].GetProperty("typeIndex").GetInt32()].GetProperty("fields").EnumerateArray().Single();
        Ensure(row.GetProperty("name").GetString() == "Value" && row.GetProperty("fieldId").GetInt32() == 1 &&
            types[row.GetProperty("typeIndex").GetInt32()].GetProperty("name").GetString() == valueType,
            "The schema did not follow the physical DTO layout.");

        using var contractJson = JsonDocument.Parse(manifestSource
            .DescendantTokens().Single(t => t.IsKind(SyntaxKind.StringLiteralToken)).ValueText);
        var contract = contractJson.RootElement.GetProperty("contracts").EnumerateArray().Single();
        var manifest = contract.GetProperty("methods").EnumerateArray().Single(m => m.GetProperty("name").GetString() == "Merge");
        var request = manifest.GetProperty("request");
        Ensure(contract.GetProperty("id").GetInt64() == schema.GetProperty("contractId").GetInt64() &&
            manifest.GetProperty("id").GetInt64() == merge.GetProperty("methodId").GetInt64() &&
            manifest.GetProperty("shape").GetString() == "ClientStreaming" && manifest.GetProperty("cancellable").GetBoolean() &&
            request.GetArrayLength() == 3, "Contract manifest added an injected parameter to the business slots.");
        CheckSlot(0, streams[0], 0, "left", "Row", stream: true, nullable: false);
        CheckSlot(1, fields[0], 0, "weights", "int[]", stream: false, nullable: true);
        CheckSlot(2, streams[1], 1, "right", "int", stream: true, nullable: false);

        void CheckSlot(int position, JsonElement field, int slot, string name, string type, bool stream, bool nullable)
        {
            var item = request[position];
            Ensure(field.GetProperty("slot").GetInt32() == slot && field.GetProperty("name").GetString() == name &&
                types[field.GetProperty("typeIndex").GetInt32()].GetProperty("name").GetString() == type &&
                (field.TryGetProperty("isNullable", out var flag) && flag.GetBoolean()) == nullable &&
                item.GetProperty("name").GetString() == name && item.GetProperty("type").GetString() == type &&
                item.GetProperty("nullable").GetBoolean() == nullable && item.GetProperty("stream").GetBoolean() == stream,
                $"Contract manifest and schema disagree at request position {position} ({name}).");
        }
    }

    private static void CheckInvocationDescriptors(Compilation output, SyntaxNode proxy, SyntaxNode stub,
        SyntaxNode assembly, long contractId, IEnumerable<JsonElement> methods)
    {
        foreach (var method in methods)
        {
            long id = method.GetProperty("methodId").GetInt64();
            var entry = assembly.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                .Single(c => c.Type.ToString() == "SharpLinkGeneratedMethodDescriptor" &&
                    c.ArgumentList!.Arguments[0].Expression.GetFirstToken().ValueText == method.GetProperty("name").GetString());
            var hash = entry.Initializer!.Expressions.OfType<AssignmentExpressionSyntax>()
                .Single(e => e.Left.ToString() == "SignatureHash");
            Ensure((ulong)hash.Right.GetFirstToken().Value! == method.GetProperty("signatureHash").GetUInt64(),
                "Assembly manifest and schema signatures disagree.");
            if (method.GetProperty("name").GetString() == "Merge")
            {
                const string shape = "left:global::System.Collections.Generic.IAsyncEnumerable<global::Row>:stream:required;" +
                    "weights:int[]:value:nullable;right:global::System.Collections.Generic.IAsyncEnumerable<int>:stream:required";
                Ensure(ConstantIn(output, entry.ArgumentList!.Arguments[1]) is string request && request == shape,
                    "Unexpected business slots in the runtime assembly manifest.");
            }
            var descriptor = entry.ArgumentList!.Arguments.Last().Expression;
            foreach (var root in new[] { proxy, stub })
            {
                var generatedDescriptor = root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                    .Single(c => c.Type.ToString() == "RpcMethodDescriptor" &&
                        ConstantIn(output, c.ArgumentList!.Arguments[1]) is long methodId && methodId == id);
                Ensure(SyntaxFactory.AreEquivalent(generatedDescriptor, descriptor) &&
                    ConstantIn(output, generatedDescriptor.ArgumentList!.Arguments[0]) is long owner && owner == contractId,
                    $"Expected {descriptor}, got {generatedDescriptor} in {root.SyntaxTree.FilePath} for contract {contractId}.");
            }
        }
    }

    private static object? ConstantIn(Compilation output, ArgumentSyntax argument) =>
        output.GetSemanticModel(argument.SyntaxTree).GetConstantValue(argument.Expression).Value;

    private static void CheckProxyAndStubSlots(Compilation output, SyntaxNode proxy, SyntaxNode helpers, SyntaxNode stub)
    {
        var implementation = proxy.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(m => m.Identifier.Text == "Merge");
        var args = implementation.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
            .Where(c => c.Type.ToString().Contains("_SharpLink", StringComparison.Ordinal)).ToArray();
        Ensure(args.Length == 2 && args[0].ArgumentList!.Arguments.Single().Expression.ToString() == "weights" &&
            args[1].ArgumentList!.Arguments.Count == 4 &&
            args[1].ArgumentList!.Arguments[0].Expression.ToString() == "left" &&
            args[1].ArgumentList!.Arguments[2].Expression.ToString() == "right" &&
            Calls(implementation, "InvokeClientStreamingAsync").Single().ArgumentList.Arguments.Last().Expression.ToString() == "token",
            "The proxy did not separate the nullable value, two streams and cancellation token.");

        var request = output.GetSemanticModel(proxy.SyntaxTree).GetTypeInfo(args[0]).Type!;
        var field = request.GetMembers().OfType<IFieldSymbol>().Single(f => !f.IsStatic);
        Ensure(field.Name == "weights" && field.NullableAnnotation == NullableAnnotation.Annotated &&
            field.Type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Int32 },
            "Only the nullable array belongs in the wire request.");

        var writes = Calls(helpers, "SendClientStreamAsync");
        var reads = Calls(stub, "CreateInboundStream");
        var invocations = Calls(stub, "Merge");
        Ensure(writes.Length == 2 && reads.Length == 4 && invocations.Length == 2,
            "Expected two stream sends and two receives for each stub dispatch path.");
        foreach (var (name, id, type) in new[] { ("left", 1, "Row"), ("right", 2, "int") })
        {
            var send = writes.Single(call => call.ArgumentList.Arguments[2].Expression.ToString() == "_" + name);
            var receive = reads.Where(call =>
                call.Ancestors().OfType<VariableDeclaratorSyntax>().Single().Identifier.Text == "stream_" + name).ToArray();
            Ensure(receive.Length == 2 && receive.Append(send).All(call =>
                ConstantIn(output, call.ArgumentList.Arguments[1]) is ushort slot && slot == id &&
                output.GetSemanticModel(call.SyntaxTree).GetSymbolInfo(call).Symbol is IMethodSymbol method &&
                method.TypeArguments.Single().ToDisplayString() == type),
                $"Mismatched stream ID or item type for {name}.");
        }
        foreach (var call in invocations)
        {
            var parameters = call.ArgumentList.Arguments;
            Ensure(parameters.Count == 5 &&
                Calls(parameters[0], "InterceptRequestMessages").Single().ArgumentList.Arguments[0].Expression.ToString() == "stream_left" &&
                parameters[1].Expression.ToString() is "arg_weights" or "__payload" &&
                Calls(parameters[2], "InterceptRequestMessages").Single().ArgumentList.Arguments[0].Expression.ToString() == "stream_right" &&
                parameters[3].Expression.ToString() is "arg_token" or "__arg_token" &&
                parameters[4].Expression.ToString() is "arg_context" or "__arg_context",
                "Direct and intercepted stub calls must preserve all business and injected slots.");
        }

        static InvocationExpressionSyntax[] Calls(SyntaxNode root, string name) => root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>().Where(call =>
                call.Expression is MemberAccessExpressionSyntax target && target.Name.Identifier.Text == name).ToArray();
    }
}
