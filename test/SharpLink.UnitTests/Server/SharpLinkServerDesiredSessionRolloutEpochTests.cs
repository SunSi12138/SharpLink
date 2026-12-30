using System.Net;
using SharpLink.Sdk;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public sealed class SharpLinkServerDesiredSessionRolloutEpochTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RollingPublicationShouldReturnNewerDesiredSnapshotAfterItsWait(bool throughExtension)
    {
        await using var server = CreateServer();
        var control = (ISharpLinkServerDesiredSessionControl)server;
        var initial = control.DesiredSession;
        var firstConfiguration = new SharpLinkServerDesiredSessionConfiguration
        {
            MaxFramePayloadBytes = initial.Configuration.MaxFramePayloadBytes / 2
        };
        var scanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server._desiredSessionRolloutTestHook = async (_, token) =>
        {
            scanEntered.TrySetResult();
            await releaseScan.Task.WaitAsync(token).ConfigureAwait(false);
        };

        async Task<SharpLinkServerDesiredSessionSnapshot> PublishFirstAsync()
        {
            var result = throughExtension
                ? await server.TryPublishDesiredSessionAsync(firstConfiguration, SharpLinkSessionRolloutMode.RollingRefresh)
                : await control.TryPublishDesiredSessionAsync(firstConfiguration, SharpLinkSessionRolloutMode.RollingRefresh);
            return result.RequirePublished();
        }

        var first = PublishFirstAsync();
        try
        {
            await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var newer = (await server.TryPublishDesiredSessionAsync(new SharpLinkServerDesiredSessionConfiguration
            {
                MaxFramePayloadBytes = firstConfiguration.MaxFramePayloadBytes / 2
            })).RequirePublished();
            Ensure(!first.IsCompleted && newer.Generation == initial.Generation + 2,
                "a newer FutureOnly generation becomes current while the earlier RollingRefresh still waits");

            releaseScan.TrySetResult();
            var returned = await first.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(returned == newer && returned == control.DesiredSession,
                "the control and extension return the snapshot current after their rollout wait");
        }
        finally
        {
            releaseScan.TrySetResult();
            server._desiredSessionRolloutTestHook = null;
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task SameGenerationRollingRequestDuringActiveScanShouldForceAnotherScan()
    {
        await using var server = CreateServer();
        var current = ((ISharpLinkServerDesiredSessionControl)server).DesiredSession;
        var configuration = new SharpLinkServerDesiredSessionConfiguration
        {
            MaxFramePayloadBytes = Math.Max(
                SharpLinkProtocolOptions.MinMaxFramePayloadBytes,
                current.Configuration.MaxFramePayloadBytes / 2)
        };
        (await server.TryPublishDesiredSessionAsync(configuration, SharpLinkSessionRolloutMode.FutureOnly)).RequirePublished();

        var firstScanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        server._desiredSessionRolloutTestHook = async (_, token) =>
        {
            if (Interlocked.Increment(ref scans) != 1)
                return;
            firstScanEntered.TrySetResult();
            await releaseFirstScan.Task.WaitAsync(token).ConfigureAwait(false);
        };

        try
        {
            var first = server.TryPublishDesiredSessionAsync(
                configuration,
                SharpLinkSessionRolloutMode.RollingRefresh).AsTask();
            await firstScanEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var second = server.TryPublishDesiredSessionAsync(
                configuration,
                SharpLinkSessionRolloutMode.RollingRefresh).AsTask();
            await Task.Yield();

            releaseFirstScan.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));

            Ensure(results[0].Succeeded && results[1].Succeeded,
                "both same-generation RollingRefresh requests should succeed");
            Ensure(scans >= 2,
                "a same-generation RollingRefresh requested during an active scan must force a subsequent stale-session scan");
        }
        finally
        {
            releaseFirstScan.TrySetResult();
            server._desiredSessionRolloutTestHook = null;
        }
    }

    private static SharpLinkServer CreateServer()
        => (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .UseTransport(new NoopListener())
            .Build();

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class NoopListener : IServerTransportListener
    {
        public EndPoint? LocalEndPoint => null;
        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ITransportConnection>(new NotSupportedException());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
