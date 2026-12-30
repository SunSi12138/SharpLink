using System.Linq;
using Microsoft.CodeAnalysis;

namespace SharpLink.Generator.Tests;

public partial class RpcAnalyzerTests
{
    [Test]
    public void ReadinessTelemetryAndInterceptorsRemainUsableWithoutProviderImports()
    {
        var application = GeneratorTestHarness.CreateCompilation("Application", """
            using SharpLink.Abstractions;

            public static class Monitor
            {
                public static void Read(ISharpLinkClient client, ISharpLinkServer server, RpcHash128 hash)
                {
                    SharpLinkClientReadinessSnapshot snapshot = client.GetReadinessSnapshot();
                    _ = client.WaitForReadinessAsync(1);
                    _ = client.WaitForRemoteContractAsync(1, hash);
                    if (client is SharpLink.Abstractions.Capabilities.ISharpLinkTypedInterceptorRegistryProvider typed)
                        _ = typed.TypedInterceptors.GetSnapshot();
                    if (server is SharpLink.Abstractions.Capabilities.ISharpLinkInterceptorReplacementControl replacement)
                        _ = replacement.TryReplaceInterceptors([]);
                    if (client is SharpLink.Abstractions.Capabilities.ISharpLinkTelemetryDetailControl telemetry)
                        _ = telemetry.GetTelemetryDetailPolicySnapshot();
                    _ = server.UpdateTelemetryDetailPolicy(SharpLinkTelemetryDetailMode.Basic);
                }
            }
            """, [RealAbstractionsCompilationReference.Create()]);
        var errors = application.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Ensure(errors.Length == 0, FormatDiagnostics(errors));

        foreach (var name in new[] { "ISharpLinkClientTopologyReadiness", "ISharpLinkRemoteContractReadiness",
                     "ISharpLinkClientRequestTimeoutControl", "ISharpLinkServerCallCapacityControl",
                     "ISharpLinkTypedInterceptorRegistryProvider", "ISharpLinkInterceptorReplacementControl",
                     "ISharpLinkTelemetryDetailControl" })
            RequireOptIn("Capabilities", name);
        foreach (var name in new[] { "SharpLinkVersionInventory", "SharpLinkVersionCoordinationMode",
                     "SharpLinkVersionParticipant", "ISharpLinkGenerationRouter", "SharpLinkWeightedGenerationRouter" })
            RequireOptIn("Versioning", name);

        void RequireOptIn(string scope, string name)
        {
            Ensure(application.GetTypeByMetadataName("SharpLink.Abstractions." + name) is null &&
                   application.GetTypeByMetadataName($"SharpLink.Abstractions.{scope}.{name}")
                       is { DeclaredAccessibility: Accessibility.Public },
                $"{name} should be public only in SharpLink.Abstractions.{scope}.");
        }
    }

    [Test]
    public void ProvidersAndRolloutPoliciesRequireOnlyTheAbstractionsAssembly()
    {
        var implementation = GeneratorTestHarness.CreateCompilation("Deployment", """
            using SharpLink.Abstractions;
            using SharpLink.Abstractions.Capabilities;
            using SharpLink.Abstractions.Versioning;

            public sealed class Readiness(ISharpLinkClient client) : ISharpLinkClientTopologyReadiness
            {
                public SharpLinkClientReadinessSnapshot GetReadinessSnapshot() => client.GetReadinessSnapshot();

                public System.Threading.Tasks.ValueTask<SharpLinkClientReadinessSnapshot> WaitForReadinessAsync(
                    int minimumReadyEndpoints, System.Threading.CancellationToken cancellationToken = default)
                    => client.WaitForReadinessAsync(minimumReadyEndpoints, cancellationToken);
            }

            public sealed class Router : ISharpLinkGenerationRouter
            {
                public bool UseCanary(in SharpLinkGenerationContext context) => context.MethodId == 42;

                public SharpLinkVersionParticipant Join(SharpLinkVersionSession session)
                    => new(session, SharpLinkVersionInitiator.Server);
            }
            """, [RealAbstractionsCompilationReference.Create()]);
        var errors = implementation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Ensure(errors.Length == 0, FormatDiagnostics(errors));
    }
}
