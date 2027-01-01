using System;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public void ImportedSharpPackableMembersShouldShareTheHostCollectionBudget()
    {
        // Simulate the metadata exposed by a referenced SharpPack-generated assembly.
        var vendor = CreateSharpPackVendorReference("""
#nullable enable
using System.Collections.Generic;
using SharpPack;

namespace Vendor;

[SharpPackable]
public sealed class Box<T> : ISharpPackFormatterFactory<Box<T>>
{
    public List<T>? Items { get; set; }
    public Box<T>? Next { get; set; }
    public byte[]? Data { get; set; }
    [SharpPackIgnore] public long[]? Ignored { get; set; }
    public static SharpPackFormatter<Box<T>> CreateFormatter() => throw new System.NotSupportedException();
}
""");
        var source = BuildSharpPackContractSource(
            """
    global::System.Threading.Tasks.Task<LocalRoot> EchoAsync(
        LocalRoot request,
        global::System.Threading.CancellationToken cancellationToken);
""",
            """
[global::SharpPack.SharpPackable]
public partial class LocalRoot
{
    public global::Vendor.Box<int[]>? First { get; set; }
    public global::Vendor.Box<string[]>? Second { get; set; }
}
""");

        var result = RunSharpPackAndCompile("SharpPackImportedCollections", source, [vendor]);
        EnsureNoSharpPackErrors(result);
        var generated = GetSharpPackGeneratedSource(result.DriverRunResult);
        foreach (var type in new[] { "int[]", "string[]" })
        {
            Ensure(generated.Contains($"builder.Register<{type}>", StringComparison.Ordinal),
                "the imported element array participates in the host budget");
            Ensure(generated.Contains($"builder.Register<global::System.Collections.Generic.List<{type}>>",
                    StringComparison.Ordinal),
                "each distinct constructed list participates in the host budget");
        }
        Ensure(!generated.Contains("builder.Register<global::Vendor.Box", StringComparison.Ordinal),
            "the referenced formatter remains authoritative");
        Ensure(!generated.Contains("builder.Register<byte[]>", StringComparison.Ordinal) &&
               !generated.Contains("builder.Register<long[]>", StringComparison.Ordinal),
            "byte strings and ignored members consume no entries");
    }

    [Test]
    public void CurrentSharpPackableContextDependenciesShouldGenerateExternalSidecar()
    {
        var vendor = CreateSharpPackVendorReference("""
namespace Vendor;

public sealed class ExternalChild
{
    public int Id { get; set; }
    public string? Name { get; set; }
}
""");
        var source = BuildSharpPackContractSource(
            """
    global::System.Threading.Tasks.Task<SourceSharpPackRoot> EchoAsync(
        SourceSharpPackRoot request,
        global::System.Threading.CancellationToken cancellationToken);
""",
            """
[global::SharpPack.SharpPackable]
public partial class SourceSharpPackRoot
{
    [global::SharpPack.SharpPackAllowSerialize]
    public global::Vendor.ExternalChild? Child { get; set; }

    public global::System.Collections.Generic.List<global::Vendor.ExternalChild>? Children { get; set; }
}
""");

        var result = RunSharpPackAndCompile(
            "SharpPackCurrentGeneratedDependency",
            source,
            [vendor]);
        EnsureNoSharpPackErrors(result);
        var generated = GetSharpPackGeneratedSource(result.DriverRunResult);

        Ensure(generated.Contains(
                "SharpPackFormatter<global::Vendor.ExternalChild>",
                StringComparison.Ordinal),
            "context-resolved external child receives a generated sidecar");
        Ensure(generated.Contains(
                "builder.Register<global::Vendor.ExternalChild>",
                StringComparison.Ordinal),
            "external child sidecar is registered into the generated SharpPack scope");
        Ensure(!generated.Contains(
                "SharpPackFormatter<global::SourceSharpPackRoot>",
                StringComparison.Ordinal),
            "the current-compilation SharpPack-generated root remains owned by SharpPack");
    }

    [Test]
    public void SharpPackGeneratedCollectionShouldIgnoreUnrelatedGenericInterfaces()
    {
        var source = BuildSharpPackContractSource(
            """
    global::System.Threading.Tasks.Task<SourceSharpPackCollection> EchoAsync(
        SourceSharpPackCollection request,
        global::System.Threading.CancellationToken cancellationToken);
""",
            """
[global::SharpPack.SharpPackable(global::SharpPack.GenerateType.Collection)]
public partial class SourceSharpPackCollection :
    global::System.Collections.Generic.ICollection<int>,
    global::System.IEquatable<object>
{
    private readonly global::System.Collections.Generic.List<int> _items = new();

    public int Count => _items.Count;
    public bool IsReadOnly => false;

    public void Add(int item) => _items.Add(item);
    public void Clear() => _items.Clear();
    public bool Contains(int item) => _items.Contains(item);
    public void CopyTo(int[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);
    public bool Remove(int item) => _items.Remove(item);
    public global::System.Collections.Generic.IEnumerator<int> GetEnumerator() => _items.GetEnumerator();
    global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Equals(object? other) => global::System.Object.ReferenceEquals(this, other);
}
""");

        var result = RunSharpPackAndCompile(
            "SharpPackCollectionDependencySelection",
            source,
            []);
        EnsureNoSharpPackErrors(result);
        var generated = GetSharpPackGeneratedSource(result.DriverRunResult);

        Ensure(!generated.Contains(
                "builder.Register<object>",
                StringComparison.Ordinal),
            "unrelated IEquatable<object> must not become a SharpPack collection dependency");
        Ensure(!generated.Contains(
                "SharpPackFormatter<object>",
                StringComparison.Ordinal),
            "unrelated generic-interface arguments must not receive sidecars");
    }

    [Test]
    public void SharpPackExternalUnionFormatterShouldOwnNoGenerateTargetAndAnalyzeTags()
    {
        var vendor = CreateSharpPackVendorReference("""
namespace Vendor;

public sealed class ExternalChild
{
    public int Id { get; set; }
    public string? Name { get; set; }
}
""");
        var source = BuildSharpPackContractSource(
            """
    global::System.Threading.Tasks.Task<ISourceExternalUnion> EchoAsync(
        ISourceExternalUnion request,
        global::System.Threading.CancellationToken cancellationToken);
""",
            """
[global::SharpPack.SharpPackable(global::SharpPack.GenerateType.NoGenerate)]
public partial interface ISourceExternalUnion
{
}

[global::SharpPack.SharpPackable]
public partial class SourceExternalUnionValue : ISourceExternalUnion
{
    [global::SharpPack.SharpPackAllowSerialize]
    public global::Vendor.ExternalChild? Child { get; set; }
}

[global::SharpPack.SharpPackUnionFormatter(typeof(ISourceExternalUnion))]
[global::SharpPack.SharpPackUnion(7, typeof(SourceExternalUnionValue))]
public partial class SourceExternalUnionFormatter
{
}
""");

        var result = RunSharpPackAndCompile(
            "SharpPackExternalUnionGeneratedDependency",
            source,
            [vendor]);
        EnsureNoSharpPackErrors(result);
        var generated = GetSharpPackGeneratedSource(result.DriverRunResult);

        Ensure(!generated.Contains(
                "SharpPackFormatter<global::ISourceExternalUnion>",
                StringComparison.Ordinal),
            "NoGenerate external-union target remains owned by SharpPack's generated factory");
        Ensure(generated.Contains(
                "SharpPackFormatter<global::Vendor.ExternalChild>",
                StringComparison.Ordinal),
            "external-union tag graph must continue into context-resolved external children");
        Ensure(generated.Contains(
                "builder.Register<global::Vendor.ExternalChild>",
                StringComparison.Ordinal),
            "external-union nested external child sidecar is registered into the generated scope");
    }

    [Test]
    public void SharpPackOpenGenericExternalUnionShouldResolveTagDependencies()
    {
        var vendor = CreateSharpPackVendorReference("""
namespace Vendor;

public sealed class ExternalChild
{
    public int Id { get; set; }
}
""");
        var source = BuildSharpPackContractSource(
            """
    global::System.Threading.Tasks.Task<ISourceGenericExternalUnion<string>> EchoAsync(
        ISourceGenericExternalUnion<string> request,
        global::System.Threading.CancellationToken cancellationToken);
""",
            """
[global::SharpPack.SharpPackable(global::SharpPack.GenerateType.NoGenerate)]
public partial interface ISourceGenericExternalUnion<T>
{
}

[global::SharpPack.SharpPackable]
public partial class SourceGenericExternalUnionValue<T> : ISourceGenericExternalUnion<T>
{
    [global::SharpPack.SharpPackAllowSerialize]
    public global::Vendor.ExternalChild? Child { get; set; }
}

[global::SharpPack.SharpPackUnionFormatter(typeof(ISourceGenericExternalUnion<>))]
[global::SharpPack.SharpPackUnion(9, typeof(SourceGenericExternalUnionValue<>))]
public partial class SourceGenericExternalUnionFormatter<T>
{
}
""");

        var result = RunSharpPackAndCompile(
            "SharpPackOpenGenericExternalUnionDependency",
            source,
            [vendor]);
        EnsureNoSharpPackErrors(result);
        var generated = GetSharpPackGeneratedSource(result.DriverRunResult);

        Ensure(!generated.Contains(
                "SharpPackFormatter<global::ISourceGenericExternalUnion<string>>",
                StringComparison.Ordinal),
            "open generic external-union target remains owned by SharpPack's generated factory");
        Ensure(generated.Contains(
                "SharpPackFormatter<global::Vendor.ExternalChild>",
                StringComparison.Ordinal),
            "open generic union tags are closed over the routed target arguments before dependency analysis");
        Ensure(generated.Contains(
                "builder.Register<global::Vendor.ExternalChild>",
                StringComparison.Ordinal),
            "generic external-union nested external child sidecar is registered");
    }
}
