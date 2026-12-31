using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task StandaloneEnumMemberShouldTrackDeclarationChanges(bool nullable)
    {
        var source = BuildSource($$"""
[SharpLink.Sdk.RpcSerializable]
public sealed class Envelope
{
    [SharpLink.Sdk.RpcMember(1)] public Status{{(nullable ? "?" : "")}} Value { get; set; }
}
""");
        const string declaration = "public enum Status : short { Accepted = 301 }";
        const string changed = "public enum Status : short { Accepted = 302 }";
        var enumTree = CSharpSyntaxTree.ParseText(declaration);
        var compilation = GeneratorTestHarness.CreateCompilation("ContractManifestTestAssembly", source)
            .AddSyntaxTrees(enumTree);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RpcGenerator());
        driver = driver.RunGenerators(compilation);
        var baseline = ReadContractGeneratorResult(driver.GetRunResult());
        var root = JsonNode.Parse(baseline.Json)!;
        Ensure(root["contracts"]!.AsArray().Count == 0, "standalone DTO needs no RPC contract");
        var status = root["enums"]!.AsArray().Single()!;
        var hash = status["codecHash"]!.GetValue<string>();
        Ensure(status["name"]!.GetValue<string>() == "Status" &&
            status["underlyingType"]!.GetValue<string>() == "short" && IsValidCodecHashText(hash),
            "standalone enum must preserve its underlying type and final identity");
        var codecs = root["codecs"]!.AsArray();
        var enumCodec = codecs.Single(item => item!["type"]!.GetValue<string>() == "Status")!;
        Ensure(codecs.Count == 2 && enumCodec["codecHash"]!.GetValue<string>() == hash,
            "only the DTO and its enum should appear in the Codec inventory");

        compilation = compilation.ReplaceSyntaxTree(enumTree, CSharpSyntaxTree.ParseText(changed));
        driver = driver.RunGenerators(compilation);
        var updated = ReadContractGeneratorResult(driver.GetRunResult());
        var comparison = RunContractGenerator(source + "\n" + changed, baseline.Json);
        Ensure(updated.Json == comparison.Json &&
            JsonNode.Parse(updated.Json)!["enums"]![0]!["codecHash"]!.GetValue<string>() != hash,
            "incremental and fresh manifests must agree after a same-width enum mapping change");
        Ensure(comparison.Diagnostics.Any(static diagnostic => diagnostic.Id == "SHARPLINK030"),
            "baseline comparison must report a changed enum mapping");
        return Task.CompletedTask;
    }

    [Test]
    public Task StandaloneEnumUsedOnlyAsGenericArgumentShouldKeepItsDeclarationIdentity()
    {
        var source = BuildSource("""
public sealed class Box<T>
{
    public int N { get; set; }
}

[SharpLink.Sdk.RpcSerializable]
public sealed class D
{
    public Box<E> X { get; set; } = new();
}
""");
        var enumTree = CSharpSyntaxTree.ParseText("public enum E { A }");
        var compilation = GeneratorTestHarness.CreateCompilation("GenericArgumentAssembly", source)
            .AddSyntaxTrees(enumTree);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RpcGenerator());
        driver = driver.RunGenerators(compilation);
        var before = JsonNode.Parse(ReadContractGeneratorResult(driver.GetRunResult()).Json)!;
        var original = before["enums"]!.AsArray().Single()!;
        Ensure(original["name"]!.GetValue<string>() == "E" &&
            IsValidCodecHashText(original["codecHash"]!.GetValue<string>()),
            "an enum used only as a closed DTO type argument must have a manifest identity");

        compilation = compilation.ReplaceSyntaxTree(enumTree, CSharpSyntaxTree.ParseText("public enum E { A = 1 }"));
        driver = driver.RunGenerators(compilation);
        var after = JsonNode.Parse(ReadContractGeneratorResult(driver.GetRunResult()).Json)!;
        Ensure(!JsonNode.DeepEquals(before["enums"], after["enums"]),
            "a declaration change must invalidate the cached enum even when the DTO wire shape is unchanged");
        Ensure(JsonNode.DeepEquals(before["dtos"], after["dtos"]) &&
            DtoHashes(before).SequenceEqual(DtoHashes(after)),
            "an unused type parameter must not introduce a new wire dependency for Box or D");
        return Task.CompletedTask;

        static string[] DtoHashes(JsonNode root) => root["codecs"]!.AsArray()
            .Where(item => item!["kind"]!.GetValue<string>() == "Dto")
            .Select(item => item!["codecHash"]!.GetValue<string>())
            .ToArray();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task StandaloneEnumGenericArgumentShouldIgnoreRuntimeBindings(bool referenced)
    {
        var abstractions = RealAbstractionsCompilationReference.Create();
        const string declaration = "namespace Vendor { [System.Flags] public enum E : short { A = 1 } }";
        const string consumer = """
public sealed class Box<T> { public int N { get; set; } }
[SharpLink.Sdk.RpcSerializable]
public sealed class D { public Box<Vendor.E> X { get; set; } = new(); }
""";
        var expected = RunContractGenerator(consumer + "\n" + declaration, additionalReferences: [abstractions]);
        string source;
        MetadataReference[] references;
        if (referenced)
        {
            var vendor = CreateMetadataReference("Vendor", """
[assembly: SharpLink.Abstractions.Generated.SharpLinkGeneratedCodecIdentity(typeof(Vendor.E), 11UL, 12UL)]
[assembly: SharpLink.Abstractions.Generated.SharpLinkGeneratedAssemblyManifest(
    typeof(Manifest), 7, 4, "5.0.0-test", "sharplink-5.0-api7-protocol4-schema-v1", 1)]
public sealed class Manifest { }
""" + "\n" + declaration, abstractions);
            source = consumer;
            references = [abstractions, vendor];
        }
        else
        {
            source = FlagsAdapterRegistration + "\n" + declaration + "\n" + consumer;
            references = [abstractions];
        }

        var result = GeneratorTestHarness.Run("ContractManifestTestAssembly", source, references);
        var actual = ReadContractGeneratorResult(result);
        var manifest = result.GeneratedTrees.Select(tree => tree.GetText().ToString())
            .Single(text => text.Contains("ISharpLinkGeneratedAssemblyManifest", StringComparison.Ordinal));
        Ensure(!manifest.Contains("new SharpLinkReferencedCodecDependency(", StringComparison.Ordinal) &&
            !manifest.Contains("SharpLinkGeneratedCodecIdentityAttribute(typeof(global::Vendor.E)", StringComparison.Ordinal),
            "an unused enum argument must not require or publish a runtime Codec");
        Ensure(JsonNode.DeepEquals(JsonNode.Parse(expected.Json)!["enums"], JsonNode.Parse(actual.Json)!["enums"]),
            "an unused enum argument must retain its declaration identity regardless of runtime bindings");
        return Task.CompletedTask;
    }

    private const string FlagsAdapterRegistration = """
[assembly: SharpLink.Sdk.RpcCodecAdapterRegistration(
    typeof(Adapter), "a/v1", SelectorAttributeType = typeof(System.FlagsAttribute))]
[SharpLink.Sdk.RpcCodecSemanticIdentity(11UL, 12UL)]
public sealed class Adapter : SharpLink.Abstractions.IRpcCodecAdapter
{
    public string AdapterId => "a/v1";
    public SharpLink.Abstractions.IRpcCodecAdapterScope CreateScope() => throw new System.NotImplementedException();
}
""";

    [Test]
    public Task StandaloneEnumWithAdapterShouldHaveOnlyTheAdapterIdentity()
    {
        var result = RunContractGenerator(FlagsAdapterRegistration + "\n" + """
[System.Flags] public enum Permissions { Read = 1, Write = 2 }
[SharpLink.Sdk.RpcSerializable]
public sealed class Envelope { public Permissions Value { get; set; } }
""", additionalReferences: [RealAbstractionsCompilationReference.Create()]);
        var json = JsonNode.Parse(result.Json)!;
        Ensure(json["enums"]!.AsArray().Count == 0, "the adapter owns Permissions on the wire");
        var codec = json["codecs"]!.AsArray().Single(x => x!["type"]!.GetValue<string>() == "Permissions")!;
        Ensure(codec["kind"]!.GetValue<string>() == "Adapter" &&
            IsValidCodecHashText(codec["codecHash"]!.GetValue<string>()),
            "the selected adapter must remain the only codec for this standalone enum");
        return Task.CompletedTask;
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task StandaloneEnumNullableMemberShouldTrackDeclarationAlongsideAdapter(bool mixed)
    {
        const string declaration = "[System.Flags] public enum Permissions { Read = 1, Write = 2 }";
        const string changed = "[System.Flags] public enum Permissions { Read = 4, Write = 2 }";
        var direct = mixed ? "[SharpLink.Sdk.RpcMember(2)] public Permissions Direct { get; set; }" : "";
        var dto = $$"""
[SharpLink.Sdk.RpcSerializable]
public sealed class Envelope
{
    [SharpLink.Sdk.RpcMember(1)] public Permissions? Optional { get; set; }
    {{direct}}
}
""";
        var abstractions = RealAbstractionsCompilationReference.Create();
        var plain = RunContractGenerator(dto + "\n" + declaration, additionalReferences: [abstractions]);
        var source = FlagsAdapterRegistration + "\n" + dto;
        var enumTree = CSharpSyntaxTree.ParseText(declaration);
        var compilation = GeneratorTestHarness.CreateCompilation("ContractManifestTestAssembly", source, [abstractions])
            .AddSyntaxTrees(enumTree);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RpcGenerator());
        driver = driver.RunGenerators(compilation);
        var baseline = ReadContractGeneratorResult(driver.GetRunResult());
        var before = JsonNode.Parse(baseline.Json)!;
        var manifest = driver.GetRunResult().GeneratedTrees.Select(tree => tree.GetText().ToString())
            .Single(text => text.Contains("ISharpLinkGeneratedAssemblyManifest", StringComparison.Ordinal));
        Ensure(CountOccurrences(manifest, "SharpLinkGeneratedCodecIdentityAttribute(typeof(global::Permissions)") ==
            (mixed ? 1 : 0), "only a direct field should publish the runtime adapter");
        Ensure(JsonNode.DeepEquals(before["enums"], JsonNode.Parse(plain.Json)!["enums"]),
            "the inline nullable field must keep the ordinary enum declaration identity");
        var codec = PermissionsCodec(before);
        var identity = codec["codecHash"]!.GetValue<string>();
        Ensure(codec["kind"]!.GetValue<string>() == (mixed ? "Adapter" : "Final") &&
            IsValidCodecHashText(identity), "only direct adapter use should bind a runtime Codec");
        var members = before["dtos"]!.AsArray().Single()!["members"]!.AsArray();
        Ensure(members[0]!["wireType"]!.GetValue<string>() == "Fixed4", "the nullable field must stay inline");
        if (mixed)
        {
            Ensure(members[1]!["codecHash"]!.GetValue<string>() == identity &&
                before["enums"]![0]!["codecHash"]!.GetValue<string>() != identity,
                "the direct field must retain its distinct adapter identity");
        }
        else
        {
            Ensure(baseline.Json == plain.Json, "an unused adapter must leave the standalone manifest unchanged");
        }

        compilation = compilation.ReplaceSyntaxTree(enumTree, CSharpSyntaxTree.ParseText(changed));
        driver = driver.RunGenerators(compilation);
        var updated = ReadContractGeneratorResult(driver.GetRunResult());
        var after = JsonNode.Parse(updated.Json)!;
        var comparison = RunContractGenerator(source + "\n" + changed, baseline.Json, additionalReferences: [abstractions]);
        Ensure(updated.Json == comparison.Json && !JsonNode.DeepEquals(before["enums"], after["enums"]),
            "incremental generation must observe the changed inline enum declaration");
        Ensure(comparison.Diagnostics.Any(static diagnostic => diagnostic.Id == "SHARPLINK030"),
            "baseline comparison must report a changed inline enum mapping");
        if (mixed)
            Ensure(JsonNode.DeepEquals(codec, PermissionsCodec(after)), "the adapter identity must remain stable");
        return Task.CompletedTask;

        static JsonNode PermissionsCodec(JsonNode root) => root["codecs"]!.AsArray()
            .Single(item => item!["type"]!.GetValue<string>() == "Permissions")!;
    }

    [Test]
    public Task StandaloneEnumMetadataShouldPreserveContractIdentity()
    {
        var contract = BuildSource("""
public enum Status : short { Accepted = 301 }

[SharpLink.Sdk.RpcContract]
public interface IStatusService : SharpLink.Sdk.IService
{
    ValueTask<Status> Echo(Status value, CancellationToken cancellationToken);
}
""");
        var combined = contract + """

public enum LocalCode : byte { Pending }

[SharpLink.Sdk.RpcSerializable]
public sealed class Envelope
{
    public Status Shared { get; set; }
    public LocalCode? Local { get; set; }
}
""";
        var before = JsonNode.Parse(RunContractGenerator(contract).Json)!;
        var after = JsonNode.Parse(RunContractGenerator(combined).Json)!;
        Ensure(JsonNode.DeepEquals(before["contracts"], after["contracts"]),
            "adding a standalone enum must preserve contract methods and payload identities");
        Ensure(JsonNode.DeepEquals(before["enums"]![0], after["enums"]!.AsArray()
                .Single(item => item!["name"]!.GetValue<string>() == "Status")),
            "a shared enum must keep its contract identity");
        Ensure(GetRpcAssemblyHash(contract) == GetRpcAssemblyHash(combined),
            "standalone enum metadata must leave RpcAssemblyHash unchanged");
        return Task.CompletedTask;
    }
}
