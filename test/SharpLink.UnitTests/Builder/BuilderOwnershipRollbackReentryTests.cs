namespace SharpLink.UnitTests.Builder;

public partial class BuilderOwnershipRollbackTests
{
    [Test]
    public void ClientConfigurationCannotTransferOrReleaseItsOwnTransport()
    {
        var transport = new TrackingClientTransport(null, null);
        using var builder = CreateClientBuilder().UseTransport(transport);
        builder.UseRuntime(_ =>
        {
            AssertConfigurationStillOwnsResources(builder.Dispose);
            AssertConfigurationStillOwnsResources(() => builder.Build());
        });
        Ensure(transport.DisposeCount == 0, "nested cleanup cannot run under the configuration lock");
        builder.Dispose();
        Ensure(transport.DisposeCount == 1, "the outer scope still owns cleanup");
    }

    [Test]
    public void ServerConfigurationCannotTransferOrReleaseItsOwnListener()
    {
        var listener = new TrackingServerTransport();
        using var builder = CreateServerBuilder().UseTransport(listener);
        builder.UseRuntime(_ =>
        {
            AssertConfigurationStillOwnsResources(builder.Dispose);
            AssertConfigurationStillOwnsResources(() => builder.Build());
        });
        Ensure(listener.DisposeCount == 0, "nested cleanup cannot run under the configuration lock");
        builder.Dispose();
        Ensure(listener.DisposeCount == 1, "the outer scope still owns cleanup");
    }

    private static void AssertConfigurationStillOwnsResources(Action action)
    {
        var rejected = Capture(action);
        Ensure(rejected is InvalidOperationException && Contains(rejected, "configuration callback"),
            "a configuration callback must not transfer or dispose this builder's resources");
    }
}
