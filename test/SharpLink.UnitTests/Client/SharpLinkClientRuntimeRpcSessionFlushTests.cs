using SharpLink.Client;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientRuntimeRpcSessionFlushTests
{
    [Test]
    public async Task InvalidNoOpAndStoppedUpdatesShouldPreserveGeneration()
    {
        var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        try
        {
            var flush = (ISharpLinkRpcSessionFlushControl)client;
            var initial = flush.GetRpcSessionFlushPolicySnapshot();
            Ensure(initial.Generation == 0, "initial flush generation");

            EnsureThrows<ArgumentOutOfRangeException>(() =>
                client.UpdateRpcSessionFlushPolicy(0, TimeSpan.FromMilliseconds(1)).RequirePublished());
            EnsureThrows<ArgumentOutOfRangeException>(() =>
                client.UpdateRpcSessionFlushPolicy(1024, TimeSpan.Zero).RequirePublished());
            Ensure(flush.GetRpcSessionFlushPolicySnapshot() == initial,
                "invalid flush candidates must not publish");

            client.UpdateRpcSessionFlushPolicy(4096, TimeSpan.FromMilliseconds(5)).RequirePublished();
            var published = flush.GetRpcSessionFlushPolicySnapshot();
            Ensure(published.Generation == 1 &&
                   published.FlushSizeThreshold == 4096 &&
                   published.MaxLatency == TimeSpan.FromMilliseconds(5),
                "valid flush publication snapshot");

            client.UpdateRpcSessionFlushPolicy(4096, TimeSpan.FromMilliseconds(5)).RequirePublished();
            Ensure(flush.GetRpcSessionFlushPolicySnapshot() == published,
                "same flush pair must be a generation no-op");

            await client.StopAsync();
            Ensure(client.UpdateRpcSessionFlushPolicy(2048, TimeSpan.FromMilliseconds(2)).FailureCode ==
                SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
                "the runtime must reject publication without changing the current policy");
            Ensure(flush.GetRpcSessionFlushPolicySnapshot() == published,
                "Stop-rejected flush update must preserve the last generation");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Test]
    public async Task UpdateShouldPublishOrReturnLifecycleClosedWithoutPartialMutation()
    {
        await using var client = ClientBuilderTestHelper.Build(new TestClientTransportFactory());
        var flush = (ISharpLinkRpcSessionFlushControl)client;
        var initial = flush.GetRpcSessionFlushPolicySnapshot();

        EnsureThrows<ArgumentOutOfRangeException>(() =>
            client.UpdateRpcSessionFlushPolicy(0, TimeSpan.FromMilliseconds(1)));
        Ensure(flush.GetRpcSessionFlushPolicySnapshot() == initial,
            "invalid structured flush candidate must not publish");

        var publishedResult = client.UpdateRpcSessionFlushPolicy(
            4096,
            TimeSpan.FromMilliseconds(5));
        Ensure(publishedResult.Succeeded &&
               publishedResult.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.None,
            "valid structured flush update should succeed");
        var published = flush.GetRpcSessionFlushPolicySnapshot();
        Ensure(published.Generation == initial.Generation + 1 &&
               published.FlushSizeThreshold == 4096 &&
               published.MaxLatency == TimeSpan.FromMilliseconds(5),
            "structured flush update should atomically publish one generation");

        await client.StopAsync();
        var rejected = client.UpdateRpcSessionFlushPolicy(
            2048,
            TimeSpan.FromMilliseconds(2));
        Ensure(!rejected.Succeeded &&
               rejected.FailureCode == SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            "post-Stop structured flush update should return LifecycleClosed");
        Ensure(flush.GetRpcSessionFlushPolicySnapshot() == published,
            "structured lifecycle rejection must preserve the published flush generation");
    }

    private static void EnsureThrows<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
            throw new Exception($"expected {typeof(TException).Name}");
        }
        catch (TException)
        {
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
