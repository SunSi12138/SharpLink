using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.Hosting;
using SharpLink.Server;

namespace SharpLink.UnitTests.Builder;

public partial class BuilderOwnershipRollbackTests
{
    [Test]
    [Arguments("Add", false)]
    [Arguments("Add", true)]
    [Arguments("Instance", false)]
    [Arguments("Instance", true)]
    [Arguments("Factory", false)]
    [Arguments("Factory", true)]
    public void ServerShouldRejectExcludedExplicitServiceBeforeMaterialization(string registration, bool excludeFirst)
    {
        var services = new ServiceCollection();
        var listener = new TrackingServerTransport(bindingFailure: "unexpected listener materialization");
        var instance = new TrackingRegistrationServiceOne([]);
        var other = new TrackingRegistrationServiceTwo([]);
        var activations = 0;
        using var builder = services.AddSharpLinkServer(server => server
            .UseGeneratedManifestSource(new FixedGeneratedManifestSource([new RegistrationRollbackManifest()]))
            .UseTransport(listener)
            .ReplaceService<IRegistrationServiceTwo>(other));

        if (excludeFirst)
            services.AddSharpLinkServer(server => server.ExcludeService<IRegistrationServiceOne>());

        services.AddSharpLinkServer(server =>
        {
            switch (registration)
            {
                case "Add":
                    server.AddService<IRegistrationServiceOne>(instance);
                    break;
                case "Instance":
                    server.ReplaceService<IRegistrationServiceOne>(instance);
                    break;
                case "Factory":
                    server.ReplaceService<IRegistrationServiceOne>(_ =>
                    {
                        activations++;
                        return new TrackingRegistrationServiceOne([]);
                    });
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(registration));
            }
        });

        if (!excludeFirst)
            services.AddSharpLinkServer(server => server.ExcludeService<IRegistrationServiceOne>());

        var failure = Capture(() => builder.Build());
        Ensure(failure is InvalidOperationException && Contains(failure, nameof(IRegistrationServiceOne)) &&
               Contains(failure, "ExcludeService") && Contains(failure, "EnableService"),
            $"conflicting service declarations must identify the contract and recovery action, got {failure}");
        Ensure(activations == 0 && instance.DisposeCount == 0 && other.DisposeCount == 0,
            "plan validation must not run factories or release caller-owned services");
        Ensure(listener.DisposeCount == 1, "a rejected plan must release the accepted listener exactly once");
    }

    [Test]
    public async Task ServerEnableShouldClearOnlyThatExclusionAndKeepTheLastReplacement()
    {
        var first = new TrackingRegistrationServiceOne([]);
        var last = new TrackingRegistrationServiceOne([]);
        var other = new TrackingRegistrationServiceTwo([]);
        var listener = new TrackingServerTransport();
        using var builder = CreateServerBuilder(new RegistrationRollbackManifest())
            .UseTransport(listener)
            .ExcludeService<IRegistrationBuildFailure>()
            .AddService<IRegistrationServiceOne>(first)
            .ExcludeService<IRegistrationServiceOne>()
            .ReplaceService<IRegistrationServiceTwo>(other)
            .ReplaceService<IRegistrationServiceOne>(last)
            .EnableService<IRegistrationServiceOne>();

        await using (var server = builder.Build())
        {
            var registry = (ServerServiceModuleRegistry)typeof(SharpLinkServer)
                .GetField("_serviceModuleRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(server)!;
            var registrations = registry.ServicesStorage;
            Ensure(registrations.Count == 2 &&
                   registrations[91_001].TryGetStaticSingleton(out var restored) && ReferenceEquals(restored, last) &&
                   registrations[91_002].TryGetStaticSingleton(out var unaffected) && ReferenceEquals(unaffected, other),
                "re-enabling a contract must keep its last replacement and the unrelated singleton");
        }
        Ensure(first.DisposeCount == 0 && last.DisposeCount == 0 && other.DisposeCount == 0,
            "superseded and active instances remain caller-owned");
        Ensure(listener.DisposeCount == 1, "the successfully built server must release its listener once");
    }
}
