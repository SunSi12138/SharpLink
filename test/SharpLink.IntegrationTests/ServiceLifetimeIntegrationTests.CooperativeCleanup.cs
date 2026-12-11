namespace SharpLink.IntegrationTests;

public sealed partial class ServiceLifetimeIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CooperativeCallLifetimeKeepsReadyScopeOwnedAfterRemoteCancellation(bool cancelDuringDisposal)
    {
        CallLifetimeProbe.Reset();
        var tail = CallLifetimeProbe.ArmTail(fault: false);
        using var log = new LeaseTailScopeLogger();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var serverCancellation = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseLoggerFactory(log)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var invocation = service.GetCooperativeGatedInstanceIdAsync(caller.Token).AsTask();
        long requestId;
        try
        {
            var handler = await tail.HandlerEntered.Task.WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var owner) &&
                owner.HasReadyInvocationForDiagnostics && owner.HasDeferredServiceScope && owner.InvocationToken == tail.HandlerToken &&
                owner.InvocationToken.CanBeCanceled);
            if (!cancelDuringDisposal)
                await CancelRemotelyAsync(requestId);

            tail.ReleaseHandler.TrySetResult();
            Ensure(ReferenceEquals(handler, await tail.DisposalEntered.Task.WaitAsync(guard.Token)),
                "the canceled call releases its service in the original context");
            if (cancelDuringDisposal)
                await CancelRemotelyAsync(requestId);

            Ensure(connection.ActiveCalls == 1 && connection.PreparedBindings.Snapshot().Users == 1 &&
                CallLifetimeProbe.Disposed == 0 && !log.ScopeExited(requestId).IsCompleted,
                "client cancellation cannot retire the physical call, binding or log scope before asynchronous disposal");
        }
        finally
        {
            tail.ReleaseHandler.TrySetResult();
            tail.ReleaseDisposal.TrySetResult();
        }

        Ensure(await log.ScopeExited(requestId).WaitAsync(guard.Token) is null,
            "the detached log scope is not released inside the call context");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && connection.PreparedBindings.Snapshot().Users == 0 &&
            !connection.CallCancellations.TryGetValue(requestId, out _));
        Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 2 &&
            CallLifetimeProbe.Disposed == 2 && !invocation.IsCompletedSuccessfully,
            "the same session recovers after one cleanup and no late success");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);

        async Task CancelRemotelyAsync(long id)
        {
            await caller.CancelAsync();
            try
            {
                _ = await invocation.WaitAsync(guard.Token);
                Ensure(false, "the canceled client must not observe a successful response");
            }
            catch (OperationCanceledException exception) when (exception.CancellationToken == caller.Token)
            {
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(id, out var owner) &&
                    owner.Reason == ServerCallCancellationReason.RemoteCancel && tail.HandlerToken.IsCancellationRequested);
            }
        }
    }
}
