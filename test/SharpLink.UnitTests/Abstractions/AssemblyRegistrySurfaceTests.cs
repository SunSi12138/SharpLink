using System.Linq;
using System.Reflection;

namespace SharpLink.UnitTests.Abstractions;

public class AssemblyRegistrySurfaceTests
{
    private static readonly string[] RegistryOperationNames =
    [
        nameof(ISharpLinkAssemblyRegistry.RegisterAssembly),
        nameof(ISharpLinkAssemblyRegistry.ReplaceAssemblyAsync),
        nameof(ISharpLinkAssemblyRegistry.UnregisterAssemblyAsync)
    ];

    [Test]
    public async Task AssemblyRegistryIsOptionalOnEndpointsAndImplementedByBuiltInClientAndServer()
    {
        var registry = typeof(ISharpLinkAssemblyRegistry);

        await Assert.That(registry.IsAssignableFrom(typeof(ISharpLinkClient))).IsFalse();
        await Assert.That(registry.IsAssignableFrom(typeof(ISharpLinkServer))).IsFalse();
        await Assert.That(registry.IsAssignableFrom(typeof(SharpLink.Client.SharpLinkClient))).IsTrue();
        await Assert.That(registry.IsAssignableFrom(typeof(SharpLink.Server.SharpLinkServer))).IsTrue();

        var declaredRegistryOperations = registry
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(static method => method.Name)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
        await Assert.That(declaredRegistryOperations).IsEquivalentTo(RegistryOperationNames);

        foreach (var rootInterface in new[] { typeof(ISharpLinkClient), typeof(ISharpLinkServer) })
        {
            var duplicatedOperations = rootInterface
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => RegistryOperationNames.Contains(method.Name, StringComparer.Ordinal))
                .ToArray();
            await Assert.That(duplicatedOperations.Length).IsEqualTo(0);
        }

        await VerifyV4RouteIdAndTransportCapabilitiesAsync();
    }

    private static async Task VerifyV4RouteIdAndTransportCapabilitiesAsync()
    {
        await Assert.That(RpcRouteId.Invalid.IsValid).IsFalse();
        await Assert.That(RpcRouteId.Invalid.RawValue).IsEqualTo(0UL);

        var packed = RpcRouteId.Pack(10U, 2UL);
        await Assert.That(packed.IsValid).IsTrue();
        await Assert.That(packed.SlotIndex).IsEqualTo(10U);
        await Assert.That(packed.Generation).IsEqualTo(2UL);
        await Assert.That(RpcRouteId.FromRaw(packed.RawValue)).IsEqualTo(packed);

        var maxPacked = RpcRouteId.Pack(RpcRouteId.MaxSlotIndex, RpcRouteId.MaxGeneration);
        await Assert.That(maxPacked.IsValid).IsTrue();
        await Assert.That(maxPacked.SlotIndex).IsEqualTo(RpcRouteId.MaxSlotIndex);
        await Assert.That(maxPacked.Generation).IsEqualTo(RpcRouteId.MaxGeneration);

        // ABA safety: reusing the exact same slot with an incremented generation yields a distinct handle.
        var reusedSlot = RpcRouteId.Pack(10U, 3UL);
        await Assert.That(reusedSlot.SlotIndex).IsEqualTo(packed.SlotIndex);
        await Assert.That(reusedSlot).IsNotEqualTo(packed);

        await Assert.That(RpcRouteId.TryPack(0U, 1UL, out _)).IsFalse();
        await Assert.That(RpcRouteId.TryPack(1U, 0UL, out _)).IsFalse();
        await Assert.That(RpcRouteId.TryPack(RpcRouteId.MaxSlotIndex + 1U, 1UL, out _)).IsFalse();
        await Assert.That(RpcRouteId.TryPack(1U, RpcRouteId.MaxGeneration + 1UL, out _)).IsFalse();

        var priorities = Enum.GetValues<RpcFramePriority>().Select(static p => (byte)p).ToArray();
        await Assert.That(priorities).IsEquivalentTo([(byte)0, (byte)1, (byte)2, (byte)3]);
        await Assert.That(typeof(IVectoredWriteTransport).GetMethod(nameof(IVectoredWriteTransport.WriteVectoredAsync))).IsNotNull();
        await Assert.That(typeof(IMultiLaneTransport).GetMethod(nameof(IMultiLaneTransport.WriteLaneAsync))).IsNotNull();
        await Assert.That(typeof(IMultiLaneTransport).GetMethod(nameof(IMultiLaneTransport.WriteLaneVectoredAsync))).IsNotNull();
    }
}
