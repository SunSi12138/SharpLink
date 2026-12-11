using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public Task UnaryRequestOverloadNamesDoNotDependOnOrderOrOverloadCount()
    {
        const string ints = "ValueTask<int> AddAsync(int x, int y, CancellationToken ct);";
        const string strings = "ValueTask<string> AddAsync(string x, string y, CancellationToken ct);";
        const string customA = "ValueTask<int> AddAsync(A.Item x, int y, CancellationToken ct);";
        const string customB = "ValueTask<int> AddAsync(B.Item x, int y, CancellationToken ct);";
        const string generic = "ValueTask<int> AddAsync(List<A.Item> x, int y, CancellationToken ct);";

        static string[] Names(string methods)
        {
            var sources = RunGeneratorAndGetSources(BuildSource($$"""
namespace A { [SharpLink.Sdk.RpcSerializable] public struct Item { [SharpLink.Sdk.RpcMember(1)] public int Value; } }
namespace B { [SharpLink.Sdk.RpcSerializable] public struct Item { [SharpLink.Sdk.RpcMember(1)] public int Value; } }
[SharpLink.Sdk.RpcContract]
public interface ICalculator : SharpLink.Sdk.IService
{
    {{methods}}
}
"""));
            return Regex.Matches(string.Join("\n", sources), @"public readonly struct (ICalculator_AddAsync_\w+)")
                .Select(static match => match.Groups[1].Value).Order(StringComparer.Ordinal).ToArray();
        }

        var forward = Names(ints + strings + customA + customB + generic);
        var reversed = Names(generic + customB + customA + strings + ints);
        Ensure(Names(ints).SequenceEqual(["ICalculator_AddAsync_Int32_Int32"]), "one overload keeps the signature-based name");
        Ensure(forward.Length == 5 && forward.Distinct(StringComparer.Ordinal).Count() == 5 &&
            forward.SequenceEqual(reversed), "all overloads, including generic and same short types, keep distinct stable names");
        Ensure(forward.Contains("ICalculator_AddAsync_Int32_Int32") && forward.Contains("ICalculator_AddAsync_String_String"),
            "primitive overloads retain their readable spelling");
        Ensure(Names(customA).Length == 1 && forward.Contains(Names(customA)[0]),
            "adding a coincidentally same short type name does not rename the first wrapper");
        return Task.CompletedTask;
    }

    [Test]
    public Task PublishedWrapperKeepsItsClrFullNameWhenAConflictingShortNameIsAdded()
    {
        const string left = "ValueTask<int> Apply(Left.Value x, int y, CancellationToken ct);";
        const string right = "ValueTask<int> Apply(Right.Value x, int y, CancellationToken ct);";
        var abstractions = RealAbstractionsCompilationReference.Create();

        string[] CompileAndReadTypes(string methods)
        {
            var source = $$"""
using SharpLink.Sdk;
using System.Threading;
using System.Threading.Tasks;
namespace Left { public enum Value { Default } }
namespace Right { public enum Value { Default } }
namespace Stable
{
    [RpcContract]
    public interface IRequest : IService
    {
        {{methods}}
    }
}
""";
            var reference = CompileRequestContract("Stable.Contract", source, abstractions);
            var reader = GeneratorTestHarness.CreateCompilation("Consumer", "", [abstractions, reference]);
            var metadata = (IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(reference)!;
            return metadata.GlobalNamespace.GetNamespaceMembers().Single(ns => ns.Name == "Stable")
                .GetTypeMembers().Where(type => type.IsReadOnly && type.Name.StartsWith("IRequest_Apply_Value_Int32__", StringComparison.Ordinal))
                .OrderBy(type => type.GetMembers("X").OfType<IFieldSymbol>().Single().Type.ToDisplayString(), StringComparer.Ordinal)
                .Select(type => type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)).ToArray();
        }

        var original = CompileAndReadTypes(left);
        var overload = CompileAndReadTypes(left + right);
        var reordered = CompileAndReadTypes(right + left);
        Ensure(original.Length == 1 && overload.Length == 2 && overload.Distinct(StringComparer.Ordinal).Count() == 2 &&
            original[0] == overload[0] && overload.SequenceEqual(reordered),
            "the emitted CLR type belonging to Left.Value must keep its full name across all three Contract builds");
        return Task.CompletedTask;
    }

    [Test]
    public Task InheritedProjectionUsesTheDeclaringAssemblyAndKeepsLegacyFallback()
    {
        const string parent = """
using SharpLink.Sdk;
using System.Threading;
using System.Threading.Tasks;
namespace ParentContracts;
[RpcContract]
public interface IParent : IService
{
    ValueTask<int> PairAsync(int x, int y, CancellationToken ct);
}
""";
        const string consumer = """
using SharpLink.Sdk;
namespace ChildContracts;
[RpcContract]
public interface IChild : ParentContracts.IParent { }
""";
        var abstractions = RealAbstractionsCompilationReference.Create();
        var projectedParent = CompileRequestContract("Parent.Contracts", parent, abstractions);
        // A metadata-only older contract carries no generated request marker.
        var oldParent = CreateMetadataReference("Parent.Contracts", parent, abstractions);
        const string qualified = "global::ParentContracts.IParent_PairAsync_Int32_Int32";
        var projected = string.Join("\n", RunGeneratorAndGetSources(consumer, abstractions, projectedParent));
        var legacy = string.Join("\n", RunGeneratorAndGetSources(consumer, abstractions, oldParent));
        Ensure(projected.Contains($"IRpcGeneratedUnaryClientRequest<{qualified}>", StringComparison.Ordinal) &&
               projected.Contains($"IRpcGeneratedUnaryTerminal<{qualified}, int>", StringComparison.Ordinal) &&
               !projected.Contains("struct IParent_PairAsync_Int32_Int32", StringComparison.Ordinal),
            "the imported declaration binds to its parent assembly's exact type without a duplicate");
        Ensure(!legacy.Contains(qualified, StringComparison.Ordinal) &&
               legacy.Contains("private readonly struct __UnaryRequest_", StringComparison.Ordinal),
            "no marker means the previous local projection, not a fabricated public type");
        EnsureGeneratorOutputCompiles(consumer, abstractions, projectedParent);
        EnsureGeneratorOutputCompiles(consumer, abstractions, oldParent);
        return Task.CompletedTask;
    }

    private static MetadataReference CompileRequestContract(string name, string source, MetadataReference abstractions)
    {
        var compilation = GeneratorTestHarness.CreateCompilation(name, source, [abstractions]);
        CSharpGeneratorDriver.Create(new RpcGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Ensure(!diagnostics.Any(static d => d.Severity == DiagnosticSeverity.Error), FormatDiagnostics(diagnostics));
        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        Ensure(emit.Success, FormatDiagnostics(emit.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    [Test]
    public Task UnaryRequestNamesDoNotBreakExistingVisibleOrHiddenDeclarations()
    {
        const string source = """
using SharpLink.Sdk;
using System.Threading;
using System.Threading.Tasks;
namespace Occupied
{
    internal sealed class ICalculator_AddAsync_Int32_Int32 { }
    namespace IStore_SaveAsync_Int32_Int32 { internal sealed class Marker { } }
    [RpcContract]
    public interface ICalculator : IService
    {
        private int AddLocally(int x, int y) => x + y;
        ValueTask<int> AddAsync(int x, int y, CancellationToken ct);
    }
    [RpcService]
    internal sealed class Calculator : ICalculator
    {
        public Calculator() { }
        public ValueTask<int> AddAsync(int x, int y, CancellationToken ct) => ValueTask.FromResult(x + y);
    }
    [RpcContract]
    public interface IStore : IService
    {
        ValueTask<int> SaveAsync(int x, int y, CancellationToken ct);
    }
    public static class First
    {
        [RpcContract]
        public interface INested : IService
        {
            ValueTask<int> AddAsync(int x, int y, CancellationToken ct);
        }
    }
    public static class Second
    {
        [RpcContract]
        public interface INested : IService
        {
            ValueTask<int> AddAsync(int x, int y, CancellationToken ct);
        }
    }
}
""";
        var abstractions = RealAbstractionsCompilationReference.Create();
        var reference = CompileRequestContract("Occupied.Contracts", source, abstractions);
        var consumer = GeneratorTestHarness.CreateCompilation("Occupied.Consumer", "", [abstractions, reference]);
        var assembly = (IAssemblySymbol)consumer.GetAssemblyOrModuleSymbol(reference)!;
        var projections = assembly.GlobalNamespace.GetNamespaceMembers().Single(ns => ns.Name == "Occupied")
            .GetTypeMembers().Where(type => type.IsReadOnly).Select(type => type.Name).ToArray();
        Ensure(projections.Length == 4 && projections.Distinct(StringComparer.Ordinal).Count() == 4 &&
            projections.Count(name => name.StartsWith("INested_AddAsync_Int32_Int32__", StringComparison.Ordinal)) == 2,
            "both contracts and both nested declarations must keep different public request projections");
        Ensure(projections.Count(name => name.StartsWith("ICalculator_AddAsync_Int32_Int32__", StringComparison.Ordinal)) == 1 &&
            projections.Count(name => name.StartsWith("IStore_SaveAsync_Int32_Int32__", StringComparison.Ordinal)) == 1,
            "existing internal type and namespace owners take precedence over the readable wrapper name");

        const string derived = """
using SharpLink.Sdk;
namespace Downstream;
[RpcContract]
public interface IDerived : Occupied.ICalculator { }
""";
        EnsureGeneratorOutputCompiles(derived, abstractions, reference);
        var selected = projections.Single(name => name.StartsWith("ICalculator_", StringComparison.Ordinal));
        var generated = string.Join("\n", RunGeneratorAndGetSources(derived, abstractions, reference));
        Ensure(generated.Contains($"IRpcGeneratedUnaryClientRequest<global::Occupied.{selected}>", StringComparison.Ordinal),
            "an external derived contract resolves the exact fallback wrapper, not the occupied short name");
        return Task.CompletedTask;
    }

    [Test]
    public Task GeneratedRequestMembersDoNotHideInheritedMethodsUnderWarningsAsErrors()
    {
        const string source = """
using SharpLink.Sdk;
using System.Threading;
using System.Threading.Tasks;
namespace Naming;
[RpcContract]
public interface IPairs : IService
{
    ValueTask<int> ApplyAsync(int getType, int _GetType, int offset, CancellationToken ct);
    ValueTask<int> OtherAsync(int toString, int equals, int getHashCode, int finalize, int memberwiseClone,
        int referenceEquals, CancellationToken ct);
}
""";
        var abstractions = RealAbstractionsCompilationReference.Create();
        static Compilation GenerateWithMemberHidingAsError(string assembly, string code, MetadataReference[] references)
        {
            var compilation = GeneratorTestHarness.CreateCompilation(assembly, code, references);
            compilation = compilation.WithOptions(compilation.Options.WithSpecificDiagnosticOptions(
                compilation.Options.SpecificDiagnosticOptions.SetItem("CS0108", ReportDiagnostic.Error)));
            CSharpGeneratorDriver.Create(new RpcGenerator()).RunGeneratorsAndUpdateCompilation(
                compilation, out var generated, out var diagnostics);
            var failures = diagnostics.Concat(generated.GetDiagnostics()).Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
            Ensure(failures.Length == 0, FormatDiagnostics(failures));
            return generated;
        }

        var output = GenerateWithMemberHidingAsError("Naming.Contract", source, [abstractions]);

        var request = output.GetTypeByMetadataName("Naming.IPairs_ApplyAsync_Int32_Int32_Int32")!;
        Ensure(request.GetMembers().OfType<IFieldSymbol>().Select(static f => f.Name)
                .SequenceEqual(["__GetType", "_GetType", "Offset"]),
            "reserve the inherited member, keep the unaffected names, and retry past an occupied prefix");
        var other = output.GetTypeByMetadataName("Naming.IPairs_OtherAsync_Int32_Int32_Int32_Int32_Int32_Int32")!;
        Ensure(other.GetMembers().OfType<IFieldSymbol>().Select(static f => f.Name)
                .SequenceEqual(["_ToString", "_Equals", "_GetHashCode", "_Finalize", "_MemberwiseClone", "_ReferenceEquals"]),
            "inherited instance and static members use the same stable naming rule");
        using var bytes = new MemoryStream();
        var emit = output.Emit(bytes);
        Ensure(emit.Success, FormatDiagnostics(emit.Diagnostics));
        var contract = MetadataReference.CreateFromImage(bytes.ToArray());
        _ = GenerateWithMemberHidingAsError("Naming.Consumer", """
using SharpLink.Sdk;
[RpcContract] public interface IDownstream : Naming.IPairs { }
internal static class UseRequest
{
    internal static int Read(Naming.IPairs_OtherAsync_Int32_Int32_Int32_Int32_Int32_Int32 request)
        => request._ReferenceEquals;
}
""", [abstractions, contract]);
        return Task.CompletedTask;
    }

    [Test]
    public Task NonPublicRpcContractsStillDiagnoseWithoutGeneratingPublicTypes()
    {
        var source = BuildSource("""
[SharpLink.Sdk.RpcContract]
internal interface IInternalContract : SharpLink.Sdk.IService
{
    ValueTask<int> AddAsync(int x, int y, CancellationToken ct);
}
public class Container
{
    [SharpLink.Sdk.RpcContract]
    private interface IPrivateContract : SharpLink.Sdk.IService
    {
        ValueTask<int> AddAsync(int x, int y, CancellationToken ct);
    }
}
""");
        EnsureRuleCount(source, "SHARPLINK055", 2);
        Ensure(!string.Join("\n", RunGeneratorAndGetSources(source)).Contains("public readonly struct", StringComparison.Ordinal),
            "unsupported non-public contracts must not publish request types");
        return Task.CompletedTask;
    }

    [Test]
    public Task ExplicitOperandsMapsConstructorAndMembersIndependentlyOfWireOrder()
    {
        var source = BuildSource("""
public readonly struct Operands
{
    public int X { get; }
    public int Y { get; }
    public Operands(int y, int x) => (X, Y) = (x, y);
}
[SharpLink.Sdk.RpcContract]
public interface ISharedMath : SharpLink.Sdk.IService
{
    [SharpLink.Sdk.RpcRequest(typeof(Operands))]
    ValueTask<int> AddAsync(int x, int y, CancellationToken ct);
    [SharpLink.Sdk.RpcRequest(typeof(Operands))]
    ValueTask<int> MultiplyAsync(int x, int y, CancellationToken ct);
    ValueTask<int> SubtractAsync(int x, int y, CancellationToken ct);
}
""");
        var all = string.Join("\n", RunGeneratorAndGetSources(source));
        Ensure(CountOccurrences(all, "new global::Operands(request.y, request.x)") == 2 &&
               CountOccurrences(all, "new global::Operands(arg_y, arg_x)") == 2,
            "both methods use the same value type with the declared constructor order");
        Ensure(CountOccurrences(all, "var __value_0 = __payload.X;") == 2 &&
               CountOccurrences(all, "var __value_1 = __payload.Y;") == 2 &&
               all.Contains("impl.AddAsync(__value_0, __value_1, __arg_ct)", StringComparison.Ordinal) &&
               all.Contains("impl.MultiplyAsync(__value_0, __value_1, __arg_ct)", StringComparison.Ordinal),
            "the terminal calls the existing typed signature in original parameter order");
        Ensure(!all.Contains("public readonly struct ISharedMath_AddAsync", StringComparison.Ordinal) &&
            all.Contains("public readonly struct ISharedMath_SubtractAsync_Int32_Int32", StringComparison.Ordinal),
            "sharing is explicit; the other same-shaped method still owns its own type");
        return Task.CompletedTask;
    }

    [Test]
    public Task BadExplicitMappingsAreGeneratorErrors()
    {
        foreach (var operands in new[]
        {
            "public readonly record struct Operands(long X, int Y);",
            "public readonly record struct Operands(int X, int Y, int Extra);",
            "public readonly record struct Operands(int X, int x);",
            "public readonly struct Operands { public int X { get; } public int Y { get; } private Operands(int x,int y) => (X,Y)=(x,y); }",
            "public readonly struct Operands { public int X { get; } public long Y { get; } public Operands(int x,long y) => (X,Y)=(x,y); }"
        })
        {
            var source = BuildSource($$"""
{{operands}}
[SharpLink.Sdk.RpcContract]
public interface ISharedMath : SharpLink.Sdk.IService
{
    [SharpLink.Sdk.RpcRequest(typeof(Operands))]
    ValueTask<int> AddAsync(int x, int y, CancellationToken ct);
}
""");
            Ensure(RunGenerator(source).Any(static d => d.Id == "SHARPLINK065"), $"invalid mapping must be reported: {operands}");
        }
        return Task.CompletedTask;
    }

    [Test]
    public Task CancellationOnlyOverloadsCannotShareOneWireRoute()
    {
        const string noToken = "[SharpLink.Sdk.NonCancellable] ValueTask<int> AddAsync(int x, int y);";
        const string withToken = "ValueTask<int> AddAsync(int x, int y, CancellationToken ct);";
        static string Contract(string first, string second) => BuildSource($$"""
[SharpLink.Sdk.RpcContract]
public interface IAmbiguousMath : SharpLink.Sdk.IService
{
    {{first}}
    {{second}}
}
""");
        var source = Contract(noToken, withToken);
        var a = RunGenerator(source).Single(static d => d.Id == "SHARPLINK066");
        var b = RunGenerator(Contract(withToken, noToken)).Single(static d => d.Id == "SHARPLINK066");
        Ensure(a.Severity == DiagnosticSeverity.Error && b.Severity == DiagnosticSeverity.Error &&
            a.GetMessage() == b.GetMessage() && a.GetMessage().Contains("same business parameter signature", StringComparison.Ordinal),
            "both input orders must explicitly diagnose the same ambiguous wire route");
        Ensure(!string.Join("\n", RunGeneratorAndGetSources(source)).Contains("struct IAmbiguousMath_AddAsync", StringComparison.Ordinal),
            "do not emit duplicate route owners as a workaround");
        return Task.CompletedTask;
    }
}
