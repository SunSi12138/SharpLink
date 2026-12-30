using System.Collections;
using System.Reflection;

namespace SharpLink.UnitTests.Runtime;

public partial class SharpLinkRuntimeContextTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void SharedRuntimeFinalDisposalAlsoClearsOrphanedReservations(bool published)
    {
        var counters = new AdapterCounters();
        using var context = CreateRuntimeBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var manifest = new TestManifest("shared-disposal", new AdapterFactory<AdapterValue>(counters));
        var reservation = context.PrepareEndpointManifest(manifest);
        if (published)
            Ensure(context.TryPublishEndpointCodecs(reservation.Codecs, pending: reservation), "publish reservation");

        // Simulate a failed registry cleanup. A final owner may still be reachable
        // from the application and must not keep an entire collectible graph alive.
        context.Dispose();
        context.ReleaseEndpointManifest(reservation);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var owner = typeof(SharpLinkRuntimeContext).GetField("_sharing", flags)!.GetValue(context)!;
        var registrations = (IDictionary)owner.GetType().GetField("Dynamic", flags)!.GetValue(owner)!;
        Ensure(registrations.Count == 0 && counters.ScopeDisposeCount == 1,
            "The context must discard every shared reservation and dispose each adapter scope exactly once.");
    }
}
