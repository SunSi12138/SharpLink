using SharpLink.Abstractions;

namespace SharpLink.Testing;

/// <summary>For narrow test doubles that do not simulate a client runtime.</summary>
/// <remarks>Fail fast if a test accidentally starts observing or driving lifecycle through this double.</remarks>
public abstract class UnobservedClientLifecycle
{
    public SharpLinkClientLifecycleState LifecycleState => throw Unobserved();
    public SharpLinkReadinessState Readiness => throw Unobserved();
    public virtual SharpLinkClusterState ClusterState => throw Unobserved();
    public ValueTask StartAsync(CancellationToken cancellationToken = default) => throw Unobserved();
    public ValueTask WaitForReadyAsync(CancellationToken cancellationToken = default) => throw Unobserved();
    public Task WaitForShutdownAsync(CancellationToken cancellationToken = default) => throw Unobserved();

    private static InvalidOperationException Unobserved()
        => new("This test double does not model client lifecycle.");
}
