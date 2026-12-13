using SharpLink.Client;
using SharpLink.UnitTests.Runtime;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleHeartbeatSupport;
using static SharpLink.UnitTests.Client.SharpLinkClientLifecycleSharedSupport;

namespace SharpLink.UnitTests.Client;

public sealed class SharpLinkClientRuntimeHeartbeatTests
{
    [Test]
    public async Task ShorterIntervalMustWakeAndRescheduleTheExistingHeartbeatLoop()
    {
        var provider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(provider);
            builder.UseHeartbeat(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        });
        await client.ConnectAsync();

        _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
        await YieldUntilAsync(
            () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(10).Ticks,
            "initial heartbeat schedule was not armed at ten seconds");

        provider.Advance(TimeSpan.FromSeconds(3));
        Ensure(client.TryUpdateHeartbeatInterval(TimeSpan.FromSeconds(4)).Succeeded,
            "the typed interval facade must reschedule this same heartbeat owner");
        var snapshot = client.GetHeartbeatConfigurationSnapshot();
        Ensure(snapshot.Generation == 1 &&
               snapshot.Interval == TimeSpan.FromSeconds(4) &&
               snapshot.Timeout == TimeSpan.FromSeconds(30),
            "interval replacement must publish one complete heartbeat generation");
        await YieldUntilAsync(
            () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(4).Ticks,
            "shortening the interval must cancel the old wait and rearm from the last Ping anchor");

        provider.Advance(TimeSpan.FromSeconds(1));
        _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
        await YieldUntilAsync(
            () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(8).Ticks,
            "the same heartbeat loop must continue from the new four-second interval");
    }

    [Test]
    public async Task LongerIntervalMustNotAllowTheOldTimerToSendAnEarlyPing()
    {
        var provider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        await using var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(provider);
            builder.UseHeartbeat(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
        });
        await client.ConnectAsync();

        _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
        await YieldUntilAsync(
            () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(5).Ticks,
            "initial five-second heartbeat schedule");

        provider.Advance(TimeSpan.FromSeconds(2));
        client.TryUpdateHeartbeatInterval(TimeSpan.FromSeconds(10)).RequirePublished();
        await YieldUntilAsync(
            () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(10).Ticks,
            "lengthening the interval must replace rather than retain the five-second schedule");

        provider.Advance(TimeSpan.FromSeconds(3));
        Ensure(!await transport.Connection.TryWaitForSentPacket(
                ProtocolV2FrameType.Ping,
                TimeSpan.FromMilliseconds(100)),
            "the cancelled five-second schedule must not emit a stale Ping");

        provider.Advance(TimeSpan.FromSeconds(5));
        _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
    }

    [Test]
    public async Task ShorterTimeoutMustUseExistingActivityAgeAndExpirePromptly()
    {
        var provider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(provider);
            builder.UseHeartbeat(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
        });
        try
        {
            await client.ConnectAsync();
            var connection = GetOnlyReadyConnection(client);
            _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
            await YieldUntilAsync(
                () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(5).Ticks,
                "initial heartbeat timer");

            provider.Advance(TimeSpan.FromSeconds(5));
            _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
            await YieldUntilAsync(
                () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(10).Ticks,
                "second heartbeat timer");
            provider.Advance(TimeSpan.FromSeconds(3));

            var sessionStopped = GetSessionStoppedTask(connection.Session);
            client.TryUpdateHeartbeatTimeout(TimeSpan.FromSeconds(7)).RequirePublished();
            await sessionStopped.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(
                () => connection.State == ClientConnectionState.Closed,
                () => "shortened heartbeat timeout did not finish supervised connection cleanup");
            Ensure(connection.State == ClientConnectionState.Closed,
                "shrinking timeout below retained peer inactivity must close without waiting for the old interval");
        }
        finally
        {
            await client.StopAsync();
        }
    }

    [Test]
    public async Task LongerTimeoutMustExtendFromExistingActivityWithoutResettingIt()
    {
        var provider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(provider);
            builder.UseHeartbeat(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        });
        try
        {
            await client.ConnectAsync();
            var connection = GetOnlyReadyConnection(client);
            _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
            await YieldUntilAsync(
                () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(5).Ticks,
                "initial heartbeat timer");

            provider.Advance(TimeSpan.FromSeconds(5));
            _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
            await YieldUntilAsync(
                () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(10).Ticks,
                "ten-second heartbeat timer");
            provider.Advance(TimeSpan.FromSeconds(3));
            var timerCountBeforeUpdate = provider.CreatedTimerCount;
            var owner = (ISharpLinkClientHeartbeatControl)client;
            Ensure(owner.TryUpdateHeartbeatTimeout(TimeSpan.FromSeconds(20)).Succeeded,
                "the direct typed capability must publish the longer timeout");

            // Updating the timeout replaces the timer even though its due time is unchanged.
            // Observe the replacement, not the old timer at the same timestamp.
            await YieldUntilAsync(
                () => provider.CreatedTimerCount > timerCountBeforeUpdate &&
                      provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(10).Ticks,
                "the updated generation must rearm the ten-second heartbeat timer");
            provider.Advance(TimeSpan.FromSeconds(2));
            await ExpectPingAndNextTimerAsync(15);
            provider.Advance(TimeSpan.FromSeconds(5));
            await ExpectPingAndNextTimerAsync(20);
            provider.Advance(TimeSpan.FromSeconds(5));
            await ExpectPingAndNextTimerAsync(25);
            Ensure(connection.State == ClientConnectionState.Ready,
                "elapsed activity equal to the increased timeout must remain healthy");

            var sessionStopped = GetSessionStoppedTask(connection.Session);
            provider.Advance(TimeSpan.FromSeconds(5));
            await sessionStopped.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(
                () => connection.State == ClientConnectionState.Closed,
                () => "extended heartbeat timeout did not finish supervised connection cleanup");
            Ensure(connection.State == ClientConnectionState.Closed,
                "the increased timeout must still be measured from the original peer activity, not reset by the update");
        }
        finally
        {
            await client.StopAsync();
        }

        async Task ExpectPingAndNextTimerAsync(int nextSeconds)
        {
            Ensure(await transport.Connection.TryWaitForSentPacket(
                    ProtocolV2FrameType.Ping, TimeSpan.FromSeconds(2)),
                $"a Ping must precede the heartbeat timer for t={nextSeconds}s");
            await YieldUntilAsync(
                () => provider.EarliestTimerTimestamp == TimeSpan.FromSeconds(nextSeconds).Ticks,
                $"heartbeat timer for t={nextSeconds}s must be armed before advancing the clock");
        }
    }

    [Test]
    public async Task InvalidOrStoppedUpdatesMustNotPublishOrLeaveTimersBehind()
    {
        var provider = new ManualTimeProvider();
        var transport = new TestClientTransportFactory();
        var client = ClientBuilderTestHelper.Build(transport, builder =>
        {
            builder.UseTimeProvider(provider);
            builder.UseHeartbeat(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        });
        var owner = (ISharpLinkClientHeartbeatControl)client;
        var initial = owner.GetHeartbeatConfigurationSnapshot();

        EnsureThrows<ArgumentOutOfRangeException>(() => client.TryUpdateHeartbeatInterval(TimeSpan.Zero));
        EnsureThrows<ArgumentException>(() => client.TryUpdateHeartbeatInterval(TimeSpan.FromSeconds(10)));
        EnsureThrows<ArgumentException>(() => client.TryUpdateHeartbeatTimeout(TimeSpan.FromSeconds(5)));
        EnsureThrows<ArgumentException>(() => client.TryUpdateHeartbeat(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(7)));
        Ensure(client.GetHeartbeatConfigurationSnapshot() == initial,
            "invalid candidates must not advance the heartbeat generation");

        Ensure(client.TryUpdateHeartbeat(initial.Interval, initial.Timeout).Succeeded &&
               owner.GetHeartbeatConfigurationSnapshot() == initial,
            "publishing the same complete pair is a no-op");

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var intervalUpdate = Task.Run(async () =>
        {
            await start.Task;
            return owner.TryUpdateHeartbeatInterval(TimeSpan.FromSeconds(6));
        });
        var timeoutUpdate = Task.Run(async () =>
        {
            await start.Task;
            return client.TryUpdateHeartbeatTimeout(TimeSpan.FromSeconds(12));
        });
        start.SetResult();
        var updates = await Task.WhenAll(intervalUpdate, timeoutUpdate).WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(updates[0].Succeeded && updates[1].Succeeded,
            "both independently valid partial updates should succeed in either order");
        var merged = owner.GetHeartbeatConfigurationSnapshot();
        Ensure(merged.Generation == initial.Generation + 2 &&
               merged.Interval == TimeSpan.FromSeconds(6) && merged.Timeout == TimeSpan.FromSeconds(12),
            "the two partial writers must not lose the other newly published value");
        Ensure(provider.ActiveTimerCount == 0, "updating an inactive client must not start heartbeat");

        await client.ConnectAsync();
        _ = await transport.Connection.WaitForSentPacket(ProtocolV2FrameType.Ping);
        client.TryUpdateHeartbeat(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(12)).RequirePublished();
        var published = client.GetHeartbeatConfigurationSnapshot();
        await client.StopAsync();

        Ensure(client.TryUpdateHeartbeatInterval(TimeSpan.FromSeconds(3)).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               client.TryUpdateHeartbeatTimeout(TimeSpan.FromSeconds(15)).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               client.TryUpdateHeartbeat(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(15)).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            "a stopped client rejects each valid heartbeat write");
        Ensure(owner.TryUpdateHeartbeatInterval(TimeSpan.FromSeconds(99)).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               owner.TryUpdateHeartbeatTimeout(TimeSpan.FromSeconds(1)).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed &&
               client.TryUpdateHeartbeat(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(15)).FailureCode ==
               SharpLinkRuntimeConfigurationUpdateFailureCode.LifecycleClosed,
            "Stop wins before resolving the other field for a positive partial candidate");
        EnsureThrows<ArgumentException>(() => client.TryUpdateHeartbeat(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(4)));
        Ensure(client.GetHeartbeatConfigurationSnapshot() == published,
            "Stop-rejected updates must leave the last heartbeat generation unchanged");
        Ensure(provider.ActiveTimerCount == 0,
            "configuration wakes and Stop must leave no heartbeat scheduling timer behind");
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
}
