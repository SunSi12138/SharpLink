namespace SharpLink.IntegrationTests;

public sealed partial class ServiceLifetimeIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CallLifetimeAcknowledgementShouldWaitForAsynchronousCleanup(bool disposalFault)
    {
        CallLifetimeProbe.Reset();
        var tail = CallLifetimeProbe.ArmTail(handlerFault: false, serviceFault: disposalFault, synchronousHandler: false,
            suppressDisposalFlow: false, markProvider: false);
        var mapper = new LeaseTailExceptionMapper();
        using var log = new LeaseTailScopeLogger();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseExceptionMapper(mapper)
            .UseLoggerFactory(log)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var acknowledgement = service.AcknowledgeAsync(default).AsTask();
        SharpLinkCallContextSnapshot handler;
        long requestId;
        try
        {
            handler = await tail.HandlerEntered.Task.WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var owner) &&
                owner.HasReadyServiceScopeForDiagnostics);
            Ensure(!acknowledgement.IsCompleted && !tail.DisposalEntered.Task.IsCompleted,
                "the two-way acknowledgement and disposal both wait for the handler");
            tail.ReleaseHandler.TrySetResult();
            Ensure(ReferenceEquals(handler, await tail.DisposalEntered.Task.WaitAsync(guard.Token)),
                "disposal sees the same call context as the handler");
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var owner) &&
                owner.HasReadyOwnedDisposalForDiagnostics);
            Ensure(!acknowledgement.IsCompleted && connection.ActiveCalls == 1 &&
                connection.NStudyBindings.Snapshot().Users == 1 && !log.ScopeExited(requestId).IsCompleted,
                "an empty successful response cannot retire the scope or its request ownership early");
        }
        finally
        {
            tail.ReleaseHandler.TrySetResult();
            tail.ReleaseDisposal.TrySetResult();
        }
        try
        {
            await acknowledgement.WaitAsync(guard.Token);
            Ensure(!disposalFault, "a failed disposal cannot produce a successful acknowledgement");
        }
        catch (SharpLinkException exception) when (disposalFault)
        {
            Ensure(exception.Code == SharpLinkErrorCode.FailedPrecondition, "the cleanup fault replaces the acknowledgement");
            var mapped = await mapper.Observed.Task.WaitAsync(guard.Token);
            Ensure(ReferenceEquals(mapped.Ambient, handler) && mapped.Marker == 0 &&
                mapped.Error is InvalidOperationException { Message: "gated disposal failed" },
                "cleanup failure is mapped once in the original response context");
        }
        Ensure(await log.ScopeExited(requestId).WaitAsync(guard.Token) is { Ambient: null, Marker: 0 },
            "the log scope is released outside the response context");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && connection.NStudyBindings.Snapshot().Users == 0 &&
            !connection.CallCancellations.TryGetValue(requestId, out _));
        Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 2 && CallLifetimeProbe.Disposed == 2,
            "both calls dispose once and the connection stays usable");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task CallLifetimeShouldKeepReadyScopeOwnedAfterRemoteCancellation(bool cancelDuringDisposal, bool acknowledgement)
    {
        CallLifetimeProbe.Reset();
        var tail = CallLifetimeProbe.ArmTail(handlerFault: false, serviceFault: false, synchronousHandler: false,
            suppressDisposalFlow: false, markProvider: false);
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
        Task invocation = acknowledgement
            ? service.AcknowledgeAsync(caller.Token).AsTask()
            : service.GetCooperativeGatedInstanceIdAsync(caller.Token).AsTask();
        long requestId;
        try
        {
            var handler = await tail.HandlerEntered.Task.WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var owner) &&
                owner.HasReadyServiceScopeForDiagnostics && owner.InvocationToken == tail.HandlerToken &&
                owner.InvocationToken.CanBeCanceled);
            if (!cancelDuringDisposal)
                await CancelRemotelyAsync(requestId);

            tail.ReleaseHandler.TrySetResult();
            Ensure(ReferenceEquals(handler, await tail.DisposalEntered.Task.WaitAsync(guard.Token)),
                "the canceled call releases its service in the original context");
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var owner) &&
                owner.HasReadyOwnedDisposalForDiagnostics);
            if (cancelDuringDisposal)
                await CancelRemotelyAsync(requestId);

            Ensure(connection.ActiveCalls == 1 && connection.NStudyBindings.Snapshot().Users == 1 &&
                CallLifetimeProbe.Disposed == 0 && !log.ScopeExited(requestId).IsCompleted,
                "client cancellation cannot retire the physical call, binding or log scope before asynchronous disposal");
        }
        finally
        {
            tail.ReleaseHandler.TrySetResult();
            tail.ReleaseDisposal.TrySetResult();
        }

        Ensure(await log.ScopeExited(requestId).WaitAsync(guard.Token) is { Ambient: null, Marker: 0 },
            "the detached log scope is not released inside the call context");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && connection.NStudyBindings.Snapshot().Users == 0 &&
            !connection.CallCancellations.TryGetValue(requestId, out _));
        Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 2 &&
            CallLifetimeProbe.Disposed == 2, "both calls dispose exactly once and the session remains usable");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);

        async Task CancelRemotelyAsync(long id)
        {
            await caller.CancelAsync();
            try
            {
                await invocation.WaitAsync(guard.Token);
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
