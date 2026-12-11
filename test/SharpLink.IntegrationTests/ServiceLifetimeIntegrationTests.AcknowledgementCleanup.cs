using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class ServiceLifetimeIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("success")]
    [Arguments("dispose-fault")]
    [Arguments("cancel-handler")]
    [Arguments("cancel-disposal")]
    [Arguments("deadline-ready")]
    [Arguments("deadline-dispose-only")]
    public async Task AcknowledgementCallScopeMustDrainBeforeAnySuccess(string scenario)
    {
        CallLifetimeProbe.Reset();
        var synchronousHandler = scenario == "deadline-dispose-only";
        var timed = scenario.StartsWith("deadline", StringComparison.Ordinal);
        var remotelyCancelled = scenario.StartsWith("cancel", StringComparison.Ordinal);
        var disposalFault = scenario == "dispose-fault";
        var tail = CallLifetimeProbe.ArmTail(disposalFault, synchronousHandler);
        var timeout = TimeSpan.FromSeconds(2);
        var serverClock = new ManualTimeProvider();
        var clientClock = new ManualTimeProvider();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var shutdown = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var log = new LeaseTailScopeLogger();
        var mapper = new LeaseTailExceptionMapper();
        var builder = SharpLinkServerBuilder.Create()
            .UseTimeProvider(serverClock)
            .UseExceptionMapper(mapper)
            .UseLoggerFactory(log)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(shutdown.Token).AsTask();
        var clientBuilder = SharpClientBuilder.Create()
            .UseTimeProvider(clientClock)
            .UseTcp(IPAddress.Loopback.ToString(), port);
        if (timed)
            clientBuilder.UseRequestTimeout(timeout);
        else
            clientBuilder.DisableRequestTimeout();
        await using var client = clientBuilder.Build();
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var acknowledgement = service.AcknowledgeAsync(remotelyCancelled ? caller.Token : default).AsTask();
        var handler = await tail.HandlerEntered.Task.WaitAsync(guard.Token);
        var requestId = connection.LastAcceptedRequestId;
        try
        {
            if (!synchronousHandler)
            {
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                    pending.HasReadyInvocationForDiagnostics && pending.HasDeferredServiceScope);
            }
            Ensure(!acknowledgement.IsCompleted && (synchronousHandler || !tail.DisposalEntered.Task.IsCompleted),
                "the physical ACK cannot precede its handler and cleanup");
            if (scenario == "cancel-handler")
                await CancelRemotelyAsync();

            if (!synchronousHandler)
                tail.ReleaseHandler.TrySetResult();
            var disposal = await tail.DisposalEntered.Task.WaitAsync(guard.Token);
            Ensure(ReferenceEquals(handler, disposal), "DisposeAsync observes the handler's original call context");

            if (scenario == "cancel-disposal")
                await CancelRemotelyAsync();
            if (timed)
            {
                serverClock.Advance(timeout);
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                    pending.Reason == ServerCallCancellationReason.DeadlineExceeded);
            }
            Ensure(!acknowledgement.IsCompletedSuccessfully && !log.ScopeExited(requestId).IsCompleted &&
                CallLifetimeProbe.Disposed == 0 && connection.ActiveCalls == 1 &&
                server.ActiveCallCountForDiagnostics == 1 && connection.PreparedBindings.Snapshot().Users == 1,
                "an ACK cannot succeed or retire the log, permit, binding or DI service while cleanup is pending");
        }
        finally
        {
            tail.ReleaseHandler.TrySetResult();
            tail.ReleaseDisposal.TrySetResult();
        }

        if (!timed && !remotelyCancelled)
        {
            try
            {
                await acknowledgement.WaitAsync(guard.Token);
                Ensure(!disposalFault, "disposal failure cannot publish a successful ACK");
            }
            catch (SharpLinkException exception) when (disposalFault)
            {
                Ensure(exception.Code == SharpLinkErrorCode.FailedPrecondition,
                    "the cleanup fault replaces the ACK");
                var mapped = await mapper.Observed.Task.WaitAsync(guard.Token);
                Ensure(ReferenceEquals(mapped.Ambient, handler) &&
                    mapped.Error is InvalidOperationException { Message: "gated disposal failed" },
                    "cleanup failure is mapped in the original response context");
            }
        }
        Ensure(await log.ScopeExited(requestId).WaitAsync(guard.Token) is null,
            "the log scope is disposed outside the response context");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && server.ActiveCallCountForDiagnostics == 0 &&
            connection.PreparedBindings.Snapshot().Users == 0 &&
            !connection.CallCancellations.TryGetValue(requestId, out _));
        Ensure(CallLifetimeProbe.Disposed == 1, "the ACK scope is disposed exactly once");
        Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 2 &&
            CallLifetimeProbe.Disposed == 2 && (!(timed || remotelyCancelled) || !acknowledgement.IsCompletedSuccessfully),
            "the same ordered session recovers without late success");
        if (timed)
        {
            clientClock.Advance(timeout);
            try
            {
                await acknowledgement.WaitAsync(guard.Token);
                Ensure(false, "an expired invocation cannot later succeed");
            }
            catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.DeadlineExceeded)
            {
            }
        }
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await shutdown.CancelAsync();
        await IgnoreStopAsync(serverTask);

        async Task CancelRemotelyAsync()
        {
            await caller.CancelAsync();
            try
            {
                await acknowledgement.WaitAsync(guard.Token);
                Ensure(false, "the canceled caller cannot observe an ACK");
            }
            catch (OperationCanceledException exception) when (exception.CancellationToken == caller.Token)
            {
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                    pending.Reason == ServerCallCancellationReason.RemoteCancel &&
                    pending.InvocationToken.CanBeCanceled && pending.InvocationToken.IsCancellationRequested &&
                    pending.InvocationToken == tail.HandlerToken);
            }
        }
    }
}
