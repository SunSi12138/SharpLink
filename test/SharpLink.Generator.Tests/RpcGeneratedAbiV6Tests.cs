using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public void OrdinaryContractsNeedNoGeneratedImportsAndBridgeNamesDoNotLeak()
    {
        var reference = RealAbstractionsCompilationReference.Create();
        var compilation = GeneratorTestHarness.CreateCompilation("Application", """
            using System.Threading;
            using System.Threading.Tasks;
            using SharpLink.Sdk;
            using SharpLink.Abstractions;

            [RpcContract, SharpLinkDiscoverable]
            public interface ILookup : IService
            {
                ValueTask<int> Get(int id, CancellationToken cancellationToken);
            }

            public static class Schema
            {
                public static byte[] Read() => SharpLinkGeneratedSchemas.Get<ILookup>().ToArray();
            }
            """, [reference]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new RpcGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        var errors = diagnostics.Concat(output.GetDiagnostics())
            .Where(static d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785").ToArray();
        Ensure(errors.Length == 0, FormatDiagnostics(errors));
        foreach (var name in new[] { "IRpcRuntimeContext", "IRpcStub", "IRpcGeneratedServerBridge", "IRpcContractChannel",
                     "RpcGeneratedCodecWire", "SharpLinkGeneratedAssemblyManifestAttribute",
                     "ISharpLinkGeneratedAssemblyManifest", "ISharpLinkGeneratedSchemaManifest",
                     "ISharpLinkLocalContractBinding", "SharpLinkClientBindingExtensions" })
        {
            Ensure(output.GetTypeByMetadataName("SharpLink.Abstractions." + name) is null &&
                   output.GetTypeByMetadataName("SharpLink.Abstractions.Generated." + name) is not null,
                $"Bridge '{name}' must only exist in the generated namespace.");
        }
        Ensure(driver.GetRunResult().GeneratedTrees.All(tree =>
                !tree.ToString().Contains("global using SharpLink.Abstractions.Generated", StringComparison.Ordinal)),
            "Generated imports must remain local to the generated file.");
    }

    [Test]
    public void ManualChannelAccessRequiresTheGeneratedNamespace()
    {
        var reference = RealAbstractionsCompilationReference.Create();
        const string source = """
            using SharpLink.Abstractions;
            using SharpLink.Sdk;

            public static class Caller
            {
                public static void Access<T>(ISharpLinkClient client, System.Reflection.Assembly owner, long id)
                    where T : IService
                {
                    _ = client.GetProxy<T>();
                    _ = client.CreateProxy<T>();
                    _ = client.RuntimeContext;
                    var local = client.GetLocalContract<T>();
                    _ = client.GetLocalContract(owner, id);
                    _ = client.CreateContractChannel(local);
                }
            }
            """;
        var ordinary = GeneratorTestHarness.CreateCompilation("Ordinary", source, [reference]);
        var errors = ordinary.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Ensure(errors.Length == 4 && errors.All(static d => d.Id == "CS1061"), FormatDiagnostics(errors));

        var advanced = GeneratorTestHarness.CreateCompilation("Advanced",
            "using SharpLink.Abstractions.Generated;\n" + source, [reference]);
        errors = advanced.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Ensure(errors.Length == 0, FormatDiagnostics(errors));
    }

    [Test]
    public void Api6ProducerMustNotRegisterWithApi7()
    {
        var previous = CreateMetadataReference("Api6Plugin", """
            using System;
            [assembly: SharpLink.Abstractions.Generated.SharpLinkGeneratedAssemblyManifest(
                typeof(Producer), 6, 3, "4.1.0", "sharplink-4.0-api6-route64-schema-v1")]
            namespace SharpLink.Abstractions.Generated
            {
                [AttributeUsage(AttributeTargets.Assembly)]
                public sealed class SharpLinkGeneratedAssemblyManifestAttribute : Attribute
                {
                    public SharpLinkGeneratedAssemblyManifestAttribute(
                        Type owner, int api, int protocol, string generator, string abi) { }
                }
            }
            public static class Producer { public static void Register() { } }
            """);
        var result = GeneratorTestHarness.Run("Application", "public sealed class Marker { }", [previous]);
        Ensure(result.Diagnostics.Length == 1 && result.Diagnostics.Any(d => d.Id == "SHARPLINK068" && d.Severity == DiagnosticSeverity.Error &&
                   d.GetMessage().Contains("Api6Plugin", StringComparison.Ordinal) &&
                   d.GetMessage().Contains("API 7, Protocol 4", StringComparison.Ordinal)),
            FormatDiagnostics(result.Diagnostics));
        Ensure(!result.GeneratedTrees.Any(tree => tree.ToString().Contains("Producer.Register()", StringComparison.Ordinal)),
            "An API 6 producer must be rejected before registration.");
    }

    [Test]
    public void Api6PluginRetargetedToCurrentAbstractionsMustReportIncompatibleAbi()
    {
        // A 4.1 plug-in references the five-argument constructor in a separate
        // Abstractions assembly. Only 5.0 Abstractions is present at consumption.
        var previousSdk = CreateMetadataReference("SharpLink.Abstractions", """
            using System;
            [assembly: System.Reflection.AssemblyVersion("4.1.0.0")]
            namespace SharpLink.Abstractions.Generated
            {
                [AttributeUsage(AttributeTargets.Assembly)]
                public sealed class SharpLinkGeneratedAssemblyManifestAttribute : Attribute
                {
                    public SharpLinkGeneratedAssemblyManifestAttribute(
                        Type owner, int api, int protocol, string generator, string abi) { }
                }
            }
            """);
        var previous = CreateMetadataReference("Api6Plugin", """
            [assembly: SharpLink.Abstractions.Generated.SharpLinkGeneratedAssemblyManifest(
                typeof(Producer), 6, 3, "4.1.0", "sharplink-4.0-api6-route64-schema-v1")]
            public static class Producer { public static void Register() { } }
            """, previousSdk);
        var result = GeneratorTestHarness.Run("Application", "public sealed class Marker { }",
            [RealAbstractionsCompilationReference.Create(), previous]);
        Ensure(result.Diagnostics.Length == 1 && result.Diagnostics.Any(d => d.Id == "SHARPLINK068" && d.Severity == DiagnosticSeverity.Error &&
                   d.GetMessage().Contains("Api6Plugin", StringComparison.Ordinal) &&
                   d.GetMessage().Contains("API 7, Protocol 4", StringComparison.Ordinal)),
            FormatDiagnostics(result.Diagnostics));
        Ensure(!result.GeneratedTrees.Any(tree => tree.ToString().Contains("Producer.Register()", StringComparison.Ordinal)),
            "An API 6 producer must be rejected before registration.");
    }

    [Test]
    public void LegacyLocatorShouldFailWithRebuildAdviceAndNeverProduceABootstrap()
    {
        var previous = CreateMetadataReference("Api5Plugin", """
            using System;
            [assembly: SharpLink.Abstractions.SharpLinkGeneratedAssemblyManifest(
                typeof(Producer), 5, 2, "3.3.0", "sharplink-3.0-api5-prepared-contract-v1")]
            namespace SharpLink.Abstractions
            {
                [AttributeUsage(AttributeTargets.Assembly)]
                public sealed class SharpLinkGeneratedAssemblyManifestAttribute : Attribute
                {
                    public SharpLinkGeneratedAssemblyManifestAttribute(
                        Type owner, int api, int protocol, string generator, string abi) { }
                }
            }
            public static class Producer { public static void Register() { } }
            """);
        var result = GeneratorTestHarness.Run("Application", "public sealed class Marker { }", [previous]);
        Ensure(result.Diagnostics.Any(d => d.Id == "SHARPLINK068" && d.Severity == DiagnosticSeverity.Error &&
                   d.GetMessage().Contains("Api5Plugin", StringComparison.Ordinal) &&
                   d.GetMessage().Contains("Rebuild/regenerate", StringComparison.Ordinal)),
            FormatDiagnostics(result.Diagnostics));
        Ensure(!result.GeneratedTrees.Any(tree => tree.ToString().Contains("Producer.Register()", StringComparison.Ordinal)),
            "The v7 bootstrap must not register an older producer.");
    }
}
