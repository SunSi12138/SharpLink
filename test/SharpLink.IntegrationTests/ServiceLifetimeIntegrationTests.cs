using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Threading.Tasks.Sources;

namespace SharpLink.IntegrationTests;

public sealed class ServiceLifetimeIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task ServerStopShouldJoinConnectionServiceCleanup()
    {
        BlockingConnectionCleanupProbe.Reset();
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync();
        var service = await client.PrepareTestServiceAsync<IBlockingConnectionCleanupProbe>();
        _ = await service.ActivateAsync();

        var stop = server.StopAsync(TimeSpan.FromSeconds(2)).AsTask();
        await BlockingConnectionCleanupProbe.DisposeStarted.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await Task.Delay(50);
            Ensure(!stop.IsCompleted,
                "Server Stop must not complete while an owned connection service is still disposing");
        }
        finally
        {
            BlockingConnectionCleanupProbe.ReleaseDispose();
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
        Ensure(BlockingConnectionCleanupProbe.DisposeCount == 1,
            "connection service cleanup must complete exactly once before Stop returns");
    }

    [Test]
    public async Task ConnectionLifetimeShouldReusePerConnectionAndDisposeOnDisconnect()
    {
        ConnectionLifetimeProbe.Reset();
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var firstClient = CreateClient(port);
        await using var secondClient = CreateClient(port);
        await firstClient.ConnectAsync();
        await secondClient.ConnectAsync();

        var first = await firstClient.PrepareTestServiceAsync<IConnectionLifetimeProbe>();
        var second = await secondClient.PrepareTestServiceAsync<IConnectionLifetimeProbe>();
        Ensure(ConnectionLifetimeProbe.Created == 0, "preparing a contract must not activate a connection service");
        var firstId = await first.GetInstanceIdAsync();
        Ensure(await first.GetInstanceIdAsync() == firstId, "one instance is reused on a connection");
        var secondId = await second.GetInstanceIdAsync();
        Ensure(secondId != firstId, "different physical connections receive different instances");
        Ensure(ConnectionLifetimeProbe.Created == 2, "two connection instances created");

        await firstClient.StopAsync();
        await WaitUntilAsync(() => ConnectionLifetimeProbe.Disposed == 1);
        Ensure(await second.GetInstanceIdAsync() == secondId, "other connection remains usable");

        await secondClient.StopAsync();
        await WaitUntilAsync(() => ConnectionLifetimeProbe.Disposed == 2);
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    [Test]
    public async Task CallLifetimeShouldCreateOneInstancePerUnaryOrWholeStream()
    {
        CallLifetimeProbe.Reset();
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync();
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        Ensure(CallLifetimeProbe.Created == 0, "preparing a contract must not activate a call service");

        var first = await service.GetInstanceIdAsync();
        var second = await service.GetInstanceIdAsync();
        Ensure(first != second, "unary calls receive independent instances");
        Ensure(CallLifetimeProbe.Created == 2 && CallLifetimeProbe.Disposed == 2,
            "unary call scopes end with each invocation");

        var stream = service.StreamInstanceIdAsync().GetAsyncEnumerator();
        try
        {
            Ensure(await stream.MoveNextAsync(), "stream first item");
            var streamId = stream.Current;
            Ensure(CallLifetimeProbe.Created == 3 && CallLifetimeProbe.Disposed == 2,
                "stream instance remains alive while server enumeration is active");
            CallLifetimeProbe.ReleaseStream();
            Ensure(await stream.MoveNextAsync() && stream.Current == streamId,
                "whole stream uses one service instance");
            Ensure(!await stream.MoveNextAsync(), "stream completes");
        }
        finally
        {
            CallLifetimeProbe.ReleaseStream();
            await stream.DisposeAsync();
        }
        await WaitUntilAsync(() => CallLifetimeProbe.Disposed == 3);

        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    public enum LeaseTailCase
    {
        Complete,
        HandlerAndServiceFault,
        Disconnect,
        InlineHandler,
        ServiceFault,
        ServiceAndProviderFault,
        SuppressedServiceDisposalFlow,
        InlineHandlerServiceAndProviderFault,
        InlineHandlerWithSuppressedServiceDisposalFlow,
        ProviderFault,
        InlineHandlerProviderFault
    }

    [Test]
    [NotInParallel]
    [Arguments(LeaseTailCase.Complete)]
    [Arguments(LeaseTailCase.HandlerAndServiceFault)]
    [Arguments(LeaseTailCase.Disconnect)]
    [Arguments(LeaseTailCase.InlineHandler)]
    [Arguments(LeaseTailCase.ServiceFault)]
    [Arguments(LeaseTailCase.ServiceAndProviderFault)]
    [Arguments(LeaseTailCase.SuppressedServiceDisposalFlow)]
    [Arguments(LeaseTailCase.InlineHandlerServiceAndProviderFault)]
    [Arguments(LeaseTailCase.InlineHandlerWithSuppressedServiceDisposalFlow)]
    [Arguments(LeaseTailCase.ProviderFault)]
    [Arguments(LeaseTailCase.InlineHandlerProviderFault)]
    public async Task CallLifetimeShouldJoinPendingHandlerAndDisposalBeforeResponse(LeaseTailCase @case)
    {
        CallLifetimeProbe.Reset();
        var synchronousHandler = @case is LeaseTailCase.InlineHandler or LeaseTailCase.InlineHandlerProviderFault or
            LeaseTailCase.InlineHandlerServiceAndProviderFault or LeaseTailCase.InlineHandlerWithSuppressedServiceDisposalFlow;
        var disconnect = @case == LeaseTailCase.Disconnect;
        var handlerFault = @case == LeaseTailCase.HandlerAndServiceFault;
        var serviceFault = handlerFault || @case is LeaseTailCase.ServiceFault or LeaseTailCase.ServiceAndProviderFault or
            LeaseTailCase.InlineHandlerServiceAndProviderFault;
        var providerFault = @case is LeaseTailCase.ProviderFault or LeaseTailCase.InlineHandlerProviderFault or
            LeaseTailCase.ServiceAndProviderFault or LeaseTailCase.InlineHandlerServiceAndProviderFault;
        var fault = serviceFault || providerFault;
        var suppressFlow = @case is LeaseTailCase.SuppressedServiceDisposalFlow or
            LeaseTailCase.InlineHandlerWithSuppressedServiceDisposalFlow;
        var providerTail = providerFault ? new ProviderTail() : null;
        var tail = CallLifetimeProbe.ArmTail(handlerFault, serviceFault, synchronousHandler, suppressFlow,
            providerTail is not null);
        await using var rootProvider = providerTail is null ? null : new ServiceCollection()
            .AddScoped(_ => new ProviderTailLease(providerTail)).BuildServiceProvider();
        var mapper = new LeaseTailExceptionMapper();
        using var log = new LeaseTailScopeLogger();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseExceptionMapper(mapper)
            .UseLoggerFactory(log)
            .UseTcp(0, IPAddress.Loopback);
        if (rootProvider is not null)
        {
            builder.UseServiceProvider(rootProvider);
            builder.ReplaceService<ICallLifetimeProbe>(provider =>
            {
                _ = provider.GetRequiredService<ProviderTailLease>();
                return new CallLifetimeProbe();
            }, SharpLinkServiceLifetime.Call);
        }
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var invocation = service.GetGatedInstanceIdAsync().AsTask();
        long requestId;
        SharpLinkCallContextSnapshot handler;
        Task? close = null;
        try
        {
            handler = await tail.HandlerEntered.Task.WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var pending) &&
                pending.HasReadyInvocationForDiagnostics && pending.HasReadyServiceScopeForDiagnostics == !synchronousHandler);
            Ensure(!invocation.IsCompleted && (synchronousHandler || !tail.DisposalEntered.Task.IsCompleted),
                "the scope is not disposed while the handler is pending");

            if (disconnect)
            {
                close = connection.CloseAsync().AsTask();
                await WaitUntilAsync(() => connection.ConnectionToken.IsCancellationRequested);
            }
            tail.ReleaseHandler.TrySetResult();
            var disposal = await tail.DisposalEntered.Task.WaitAsync(guard.Token);
            Ensure(ReferenceEquals(handler, disposal), "cleanup runs in the original call context");
            var expectsOwnedHandoff = !handlerFault && !suppressFlow;
            await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var owner) &&
                !owner.HasReadyServiceScopeForDiagnostics &&
                owner.HasReadyOwnedDisposalForDiagnostics == expectsOwnedHandoff);
            Ensure(CallLifetimeProbe.Disposed == 0 && connection.ActiveCalls == 1 &&
                connection.NStudyBindings.Snapshot().Users == 1 &&
                connection.CallCancellations.TryGetValue(requestId, out var disposing) &&
                disposing.HasReadyInvocationForDiagnostics && !disposing.HasReadyServiceScopeForDiagnostics,
                "the original capacity and binding stay owned through asynchronous cleanup, even on disconnect");

            if (!disconnect)
            {
                Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 2 &&
                    CallLifetimeProbe.Disposed == 1 && !invocation.IsCompleted,
                    "a sibling on the same session has an independent service and scope");
            }
            if (providerTail is not null)
            {
                tail.ReleaseDisposal.TrySetResult();
                var providerCleanup = await providerTail.Entered.Task.WaitAsync(guard.Token);
                Ensure(ReferenceEquals(handler, providerCleanup.Context) &&
                       providerCleanup.Marker == CallLifetimeProbe.ProviderMarker,
                    "provider cleanup inherits the context captured when service disposal suspended");
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var providerOwner) &&
                    !providerOwner.HasReadyOwnedDisposalForDiagnostics &&
                    providerOwner.HasReadyProviderDisposalForDiagnostics == !serviceFault);
                Ensure(!invocation.IsCompleted && connection.ActiveCalls == 1 &&
                    connection.NStudyBindings.Snapshot().Users == 1,
                    "framework scope disposal keeps the original call and binding alive");
            }
        }
        finally
        {
            tail.ReleaseHandler.TrySetResult();
            tail.ReleaseDisposal.TrySetResult();
            providerTail?.Release.TrySetResult();
        }

        if (disconnect)
        {
            await close!.WaitAsync(guard.Token);
            try { _ = await invocation.WaitAsync(guard.Token); }
            catch (Exception) when (invocation.IsFaulted || invocation.IsCanceled) { }
            Ensure((invocation.IsFaulted || invocation.IsCanceled) && CallLifetimeProbe.Disposed == 1,
                "disconnect does not publish success or skip disposal");
        }
        else
        {
            try
            {
                Ensure(await invocation.WaitAsync(guard.Token) == 1 && !fault,
                    "the original result is published after cleanup");
            }
            catch (SharpLinkException exception) when (fault)
            {
                Ensure(exception.Code == SharpLinkErrorCode.FailedPrecondition, "the lease failure was mapped");
                var mapped = await mapper.Observed.Task.WaitAsync(guard.Token);
                Ensure(ReferenceEquals(handler, mapped.Ambient) && mapped.Marker == 0,
                    "failure mapping sees the original context, not the service or provider cleanup context");
                Ensure(@case switch
                {
                    LeaseTailCase.HandlerAndServiceFault => mapped.Error is AggregateException
                    {
                        InnerExceptions: [{ Message: "gated handler failed" }, { Message: "gated disposal failed" }]
                    },
                    LeaseTailCase.ServiceAndProviderFault or LeaseTailCase.InlineHandlerServiceAndProviderFault => mapped.Error is AggregateException
                    {
                        InnerExceptions: [{ Message: "gated disposal failed" }, { Message: "gated provider failed" }]
                    },
                    LeaseTailCase.ServiceFault => mapped.Error is InvalidOperationException
                    {
                        Message: "gated disposal failed"
                    },
                    LeaseTailCase.ProviderFault or LeaseTailCase.InlineHandlerProviderFault => mapped.Error is InvalidOperationException
                    {
                        Message: "gated provider failed"
                    },
                    _ => false
                }, "failures retain single-exception identity or service/provider order");
            }

            Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 3 &&
                CallLifetimeProbe.Created == 3 && CallLifetimeProbe.Disposed == 3,
                "each invocation disposes exactly once and the same session recovers");
        }

        Ensure(await log.ScopeExited(requestId).WaitAsync(guard.Token) is { Ambient: null, Marker: 0 },
            "the outer request log scope is released outside the response call context");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && connection.NStudyBindings.Snapshot().Users == 0 &&
            !connection.CallCancellations.TryGetValue(requestId, out _));
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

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

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CallLifetimeShouldHandleDisposalReenteringDuringRegistration(bool suspendHandler)
    {
        var owned = new InlineDisposeSource(nextMarker: 2);
        var provider = new InlineDisposeSource(nextMarker: 3);
        var entered = new TaskCompletionSource<SharpLinkCallContextSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var log = new LeaseTailScopeLogger();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseLoggerFactory(log)
            .UseServiceProvider(new InlineScopeProvider(provider))
            .ReplaceService<ICallLifetimeProbe>(_ => new InlineCleanupProbe(owned, entered, release, suspendHandler),
                SharpLinkServiceLifetime.Call)
            .UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync(guard.Token);
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        var connection = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        var invocation = service.GetGatedInstanceIdAsync().AsTask();
        SharpLinkCallContextSnapshot? context;
        long requestId;
        try
        {
            context = await entered.Task.WaitAsync(guard.Token);
            requestId = connection.LastAcceptedRequestId;
            if (suspendHandler)
            {
                await WaitUntilAsync(() => connection.CallCancellations.TryGetValue(requestId, out var owner) &&
                    owner.HasReadyServiceScopeForDiagnostics);
                Ensure(!invocation.IsCompleted && owned.Registrations == 0, "disposal starts after the pending handler");
            }
        }
        finally
        {
            release.TrySetResult(1);
        }
        Ensure(await invocation.WaitAsync(guard.Token) == 1, "the RPC result survives both inline continuations");
        Ensure(await log.ScopeExited(requestId).WaitAsync(guard.Token) is { Ambient: null, Marker: 0 },
            "the detached consumer releases the log scope outside the call context");
        Ensure(context is not null && owned.Observation == (context, 1, true) && provider.Observation == (context, 2, true) &&
            owned.Registrations == 1 && provider.Registrations == 1 && owned.Consumptions == 1 && provider.Consumptions == 1,
            "both sources are consumed once, on their registration stack, and provider cleanup inherits the service context");
        await WaitUntilAsync(() => connection.ActiveCalls == 0 && connection.NStudyBindings.Snapshot().Users == 0 &&
            !connection.CallCancellations.TryGetValue(requestId, out _));
        Ensure(await service.GetInstanceIdAsync().AsTask().WaitAsync(guard.Token) == 2,
            "a later call on the same session does not inherit the disposed call's state");
        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    private sealed class InlineCleanupProbe(
        InlineDisposeSource disposal, TaskCompletionSource<SharpLinkCallContextSnapshot?> entered,
        TaskCompletionSource<int> release, bool suspendHandler) : ICallLifetimeProbe, IAsyncDisposable
    {
        private bool _gated;

        public ValueTask<int> GetGatedInstanceIdAsync()
        {
            _gated = true;
            entered.SetResult(SharpLinkCallContext.Current);
            return suspendHandler ? new(release.Task) : ValueTask.FromResult(1);
        }

        public ValueTask<int> GetInstanceIdAsync()
            => CallLifetimeProbe.LeaseAmbient.Value == 0
                ? ValueTask.FromResult(2) : throw new InvalidOperationException("Leaked lease context.");

        public ValueTask<int> GetCooperativeGatedInstanceIdAsync(CancellationToken token)
            => throw new NotSupportedException();

        public ValueTask AcknowledgeAsync(CancellationToken token) => throw new NotSupportedException();

        public IAsyncEnumerable<int> StreamInstanceIdAsync() => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            if (!_gated)
                return default;
            CallLifetimeProbe.LeaseAmbient.Value = 1;
            return disposal.Pending;
        }
    }

    // An ordinary DI provider would wrap an async dependency's ValueTask. Instead,
    // expose the raw source as the first scope's own DisposeAsync result.
    private sealed class InlineScopeProvider(InlineDisposeSource disposal) : IServiceProvider, IServiceScopeFactory
    {
        private InlineDisposeSource? _firstDisposal = disposal;

        public object? GetService(Type serviceType) => serviceType == typeof(IServiceScopeFactory) ? this : null;
        public IServiceScope CreateScope() => new Scope(this, Interlocked.Exchange(ref _firstDisposal, null));

        private sealed class Scope(IServiceProvider services, InlineDisposeSource? disposal) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider => services;
            public void Dispose() => throw new NotSupportedException();
            public ValueTask DisposeAsync() => disposal?.Pending ?? default;
        }
    }

    private sealed class InlineDisposeSource(int nextMarker) : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source;
        private int _registeringThread;

        internal ValueTask Pending => new(this, _source.Version);
        internal int Registrations { get; private set; }
        internal int Consumptions { get; private set; }
        internal (SharpLinkCallContextSnapshot? Context, int Marker, bool Inline) Observation { get; private set; }

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Registrations++;
            _source.OnCompleted(continuation, state, token, flags);
            _registeringThread = Environment.CurrentManagedThreadId;
            try { _source.SetResult(true); }
            finally { _registeringThread = 0; }
        }

        public void GetResult(short token)
        {
            _source.GetResult(token);
            Consumptions++;
            Observation = (SharpLinkCallContext.Current, CallLifetimeProbe.LeaseAmbient.Value,
                _registeringThread == Environment.CurrentManagedThreadId);
            CallLifetimeProbe.LeaseAmbient.Value = nextMarker;
        }
    }

    private sealed class ProviderTail
    {
        internal TaskCompletionSource<(SharpLinkCallContextSnapshot? Context, int Marker)> Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ProviderTailLease(ProviderTail tail) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // Other calls use the same provider but carry no gated lease.
            var marker = CallLifetimeProbe.LeaseAmbient.Value;
            if (marker == 0)
                return;
            tail.Entered.TrySetResult((SharpLinkCallContext.Current, marker));
            await tail.Release.Task.ConfigureAwait(false);
            throw new InvalidOperationException("gated provider failed");
        }
    }

    private sealed class LeaseTailExceptionMapper : IRpcExceptionMapper
    {
        internal TaskCompletionSource<(Exception Error, SharpLinkCallContextSnapshot? Ambient, int Marker)> Observed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SharpLinkException Map(Exception error, SharpLinkServerInvocationContext context)
        {
            Observed.TrySetResult((error, SharpLinkCallContext.Current, CallLifetimeProbe.LeaseAmbient.Value));
            return new SharpLinkException(SharpLinkErrorCode.FailedPrecondition, "lease tail failed");
        }
    }

    private sealed class LeaseTailScopeLogger : ILoggerFactory, ILogger
    {
        private readonly ConcurrentDictionary<long, TaskCompletionSource<(SharpLinkCallContextSnapshot? Ambient, int Marker)>>
            _scopes = new();

        internal Task<(SharpLinkCallContextSnapshot? Ambient, int Marker)> ScopeExited(long requestId)
            => Signal(requestId).Task;

        private TaskCompletionSource<(SharpLinkCallContextSnapshot? Ambient, int Marker)> Signal(long requestId)
            => _scopes.GetOrAdd(requestId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Dispose() { }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
            {
                foreach (var value in values)
                    if (value is { Key: "RequestId", Value: long requestId })
                        return new RequestScope(Signal(requestId));
            }
            return null;
        }

        private sealed class RequestScope(
            TaskCompletionSource<(SharpLinkCallContextSnapshot? Ambient, int Marker)> signal) : IDisposable
        {
            public void Dispose() => signal.SetResult((SharpLinkCallContext.Current, CallLifetimeProbe.LeaseAmbient.Value));
        }
    }

    [Test]
    [NotInParallel]
    public async Task AdmissionRejectionShouldNotCreateCallLifetimeService()
    {
        CallLifetimeProbe.Reset();
        using var serverCancellation = new CancellationTokenSource();
        var builder = SharpLinkServerBuilder.Create()
            .UseAdmissionControl(options =>
                options.AddContract<ICallLifetimeProbe>(rule => rule.UseConcurrency(1)))
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        var serverTask = server.RunUntilStoppedAsync(serverCancellation.Token).AsTask();
        await using var client = CreateClient(port);
        await client.ConnectAsync();
        var service = await client.PrepareTestServiceAsync<ICallLifetimeProbe>();
        Ensure(CallLifetimeProbe.Created == 0, "preparing a contract must not activate a call service");
        var program = ((SharpLinkServer)server).CurrentAdmissionProgramForTests
            ?? throw new InvalidOperationException("the configured admission program must be active");

        await using var stream = service.StreamInstanceIdAsync().GetAsyncEnumerator();
        Ensure(await stream.MoveNextAsync(), "admitted call-lifetime stream");
        Ensure(CallLifetimeProbe.Created == 1 && CallLifetimeProbe.Disposed == 0,
            "one active call instance");
        try
        {
            _ = await service.GetInstanceIdAsync();
            throw new Exception("assert failed: call-lifetime overload should be rejected");
        }
        catch (SharpLinkException exception)
        {
            Ensure(exception.Code == SharpLinkErrorCode.ResourceExhausted,
                "call-lifetime overload status");
        }
        Ensure(CallLifetimeProbe.Created == 1,
            "rejected call must not construct a call-lifetime instance");

        CallLifetimeProbe.ReleaseStream();
        Ensure(await stream.MoveNextAsync(), "active stream resumes");
        Ensure(!await stream.MoveNextAsync(), "active stream completes");
        await WaitUntilAsync(() => CallLifetimeProbe.Disposed == 1 && program.ActiveUses == 0);
        _ = await service.GetInstanceIdAsync();
        Ensure(CallLifetimeProbe.Created == 2 && CallLifetimeProbe.Disposed == 2,
            "new call admitted and disposed after recovery");

        await client.StopAsync();
        await server.StopAsync(TimeSpan.FromSeconds(2));
        await serverCancellation.CancelAsync();
        await IgnoreStopAsync(serverTask);
    }

    [Test]
    public async Task BuilderFiltersShouldBeValidatedAndIsolatedPerServer()
    {
        using var firstCancellation = new CancellationTokenSource();
        var firstBuilder = SharpLinkServerBuilder.Create()
            .DisableAutomaticServiceRegistration()
            .EnableService<ICallLifetimeProbe>()
            .ExcludeService<IMissingLifetimeProbe>()
            .UseTcp(0, IPAddress.Loopback);
        var firstPort = ((IPEndPoint)firstBuilder.Transport!.LocalEndPoint!).Port;
        await using var firstServer = firstBuilder.Build();
        var firstServerTask = firstServer.RunUntilStoppedAsync(firstCancellation.Token).AsTask();
        await using var firstClient = CreateClient(firstPort);
        await firstClient.ConnectAsync();
        var enabled = await firstClient.PrepareTestServiceAsync<ICallLifetimeProbe>();
        _ = await enabled.GetInstanceIdAsync();
        var filtered = firstClient.CreateProxy<IConnectionLifetimeProbe>();
        try
        {
            await filtered.PrepareAsync(TimeSpan.FromSeconds(5));
            throw new Exception("assert failed: disabled automatic registration must hide non-enabled services");
        }
        catch (SharpLinkException exception)
        {
            Ensure(exception.Code == SharpLinkErrorCode.FailedPrecondition,
                "filtered service contract acquisition");
        }
        await firstClient.StopAsync();
        await firstServer.StopAsync(TimeSpan.FromSeconds(2));
        await firstCancellation.CancelAsync();
        await IgnoreStopAsync(firstServerTask);

        using var secondCancellation = new CancellationTokenSource();
        var secondBuilder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback);
        var secondPort = ((IPEndPoint)secondBuilder.Transport!.LocalEndPoint!).Port;
        await using var secondServer = secondBuilder.Build();
        var secondServerTask = secondServer.RunUntilStoppedAsync(secondCancellation.Token).AsTask();
        await using var secondClient = CreateClient(secondPort);
        await secondClient.ConnectAsync();
        var service = await secondClient.PrepareTestServiceAsync<IConnectionLifetimeProbe>();
        _ = await service.GetInstanceIdAsync();
        await secondClient.StopAsync();
        await secondServer.StopAsync(TimeSpan.FromSeconds(2));
        await secondCancellation.CancelAsync();
        await IgnoreStopAsync(secondServerTask);

        var missingBuilder = SharpLinkServerBuilder.Create()
            .DisableAutomaticServiceRegistration()
            .EnableService<IMissingLifetimeProbe>()
            .UseTcp(0, IPAddress.Loopback);
        try
        {
            _ = missingBuilder.Build();
            throw new Exception("assert failed: enabling a missing generated service must fail Build");
        }
        catch (InvalidOperationException exception)
        {
            Ensure(exception.Message.Contains(typeof(IMissingLifetimeProbe).FullName!, StringComparison.Ordinal),
                "missing enabled service diagnostic");
        }
        Ensure(missingBuilder.Transport is null,
            "failed Build must consume and release its listener");
    }

    private static ISharpLinkClient CreateClient(int port)
        => SharpClientBuilder.Create().DisableRequestTimeout()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2))
            .Build();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 3d);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() >= deadline)
                throw new TimeoutException("Lifetime condition was not reached.");
            await Task.Delay(10);
        }
    }

    private static async Task IgnoreStopAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
        {
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception($"assert failed: {message}");
    }
}

[RpcContract]
public interface IMissingLifetimeProbe : IService
{
    [NonCancellable]
    ValueTask<int> MissingAsync();
}

[RpcContract]
public interface IConnectionLifetimeProbe : IService
{
    [NonCancellable]
    ValueTask<int> GetInstanceIdAsync();
}

[RpcContract]
public interface IBlockingConnectionCleanupProbe : IService
{
    [NonCancellable]
    ValueTask<int> ActivateAsync();
}

[RpcService(Lifetime = SharpLinkServiceLifetime.Connection)]
public sealed class BlockingConnectionCleanupProbe : IBlockingConnectionCleanupProbe, IAsyncDisposable
{
    private static TaskCompletionSource _disposeStarted = NewSignal();
    private static TaskCompletionSource _disposeRelease = NewSignal();
    private static int _disposeCount;

    internal static Task DisposeStarted => Volatile.Read(ref _disposeStarted).Task;
    internal static int DisposeCount => Volatile.Read(ref _disposeCount);

    internal static void Reset()
    {
        Volatile.Write(ref _disposeStarted, NewSignal());
        Volatile.Write(ref _disposeRelease, NewSignal());
        Volatile.Write(ref _disposeCount, 0);
    }

    internal static void ReleaseDispose() => Volatile.Read(ref _disposeRelease).TrySetResult();

    public ValueTask<int> ActivateAsync() => ValueTask.FromResult(1);

    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        Volatile.Read(ref _disposeStarted).TrySetResult();
        await Volatile.Read(ref _disposeRelease).Task.ConfigureAwait(false);
    }

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

[RpcService(Lifetime = SharpLinkServiceLifetime.Connection)]
public sealed class ConnectionLifetimeProbe : IConnectionLifetimeProbe, IAsyncDisposable
{
    private static int _nextId;
    private static int _created;
    private static int _disposed;
    private readonly int _id;

    public ConnectionLifetimeProbe()
    {
        _id = Interlocked.Increment(ref _nextId);
        Interlocked.Increment(ref _created);
    }

    internal static int Created => Volatile.Read(ref _created);
    internal static int Disposed => Volatile.Read(ref _disposed);

    internal static void Reset()
    {
        Volatile.Write(ref _nextId, 0);
        Volatile.Write(ref _created, 0);
        Volatile.Write(ref _disposed, 0);
    }

    public ValueTask<int> GetInstanceIdAsync() => ValueTask.FromResult(_id);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposed);
        return ValueTask.CompletedTask;
    }
}

[RpcContract]
public interface ICallLifetimeProbe : IService
{
    [NonCancellable]
    ValueTask<int> GetInstanceIdAsync();

    [NonCancellable]
    ValueTask<int> GetGatedInstanceIdAsync();

    ValueTask<int> GetCooperativeGatedInstanceIdAsync(CancellationToken token);

    ValueTask AcknowledgeAsync(CancellationToken token);

    [NonCancellable]
    IAsyncEnumerable<int> StreamInstanceIdAsync();
}

[RpcService(Lifetime = SharpLinkServiceLifetime.Call)]
public sealed class CallLifetimeProbe : ICallLifetimeProbe, IAsyncDisposable
{
    internal static readonly AsyncLocal<int> LeaseAmbient = new();
    private static TaskCompletionSource _streamRelease = NewSignal();
    private static LeaseTail? _armedTail;
    private static int _nextId;
    private static int _created;
    private static int _disposed;
    private readonly int _id;
    private LeaseTail? _tail;

    public CallLifetimeProbe()
    {
        _id = Interlocked.Increment(ref _nextId);
        Interlocked.Increment(ref _created);
    }

    internal static int Created => Volatile.Read(ref _created);
    internal static int Disposed => Volatile.Read(ref _disposed);

    internal static void Reset()
    {
        Volatile.Write(ref _streamRelease, NewSignal());
        Volatile.Write(ref _armedTail, null);
        Volatile.Write(ref _nextId, 0);
        Volatile.Write(ref _created, 0);
        Volatile.Write(ref _disposed, 0);
    }

    internal static void ReleaseStream() => Volatile.Read(ref _streamRelease).TrySetResult();

    internal static LeaseTail ArmTail(bool handlerFault, bool serviceFault, bool synchronousHandler,
        bool suppressDisposalFlow, bool markProvider)
    {
        var tail = new LeaseTail(handlerFault, serviceFault, synchronousHandler, suppressDisposalFlow, markProvider);
        Volatile.Write(ref _armedTail, tail);
        return tail;
    }

    public ValueTask<int> GetInstanceIdAsync()
        => LeaseAmbient.Value == 0 ? ValueTask.FromResult(_id) : throw new InvalidOperationException("Leaked lease context.");

    public ValueTask<int> GetGatedInstanceIdAsync()
        => GetCooperativeGatedInstanceIdAsync(default);

    public ValueTask AcknowledgeAsync(CancellationToken token)
        => AwaitAcknowledgementAsync(GetCooperativeGatedInstanceIdAsync(token));

    private static async ValueTask AwaitAcknowledgementAsync(ValueTask<int> invocation)
        => _ = await invocation.ConfigureAwait(false);

    public ValueTask<int> GetCooperativeGatedInstanceIdAsync(CancellationToken token)
    {
        var tail = _tail = Interlocked.Exchange(ref _armedTail, null)
            ?? throw new InvalidOperationException("No gated call was requested.");
        var context = SharpLinkCallContext.Current ?? throw new InvalidOperationException("No ambient call context.");
        tail.HandlerToken = token;
        LeaseAmbient.Value = _id;
        if (tail.SynchronousHandler)
        {
            tail.HandlerEntered.TrySetResult(context);
            return ValueTask.FromResult(_id);
        }
        return AwaitGatedHandlerAsync(tail, context);
    }

    private async ValueTask<int> AwaitGatedHandlerAsync(LeaseTail tail, SharpLinkCallContextSnapshot context)
    {
        tail.HandlerEntered.TrySetResult(context);
        await tail.ReleaseHandler.Task.ConfigureAwait(false);
        if (!ReferenceEquals(context, SharpLinkCallContext.Current) || LeaseAmbient.Value != _id)
            throw new InvalidOperationException("The handler lost its call context.");
        if (tail.HandlerFault)
            throw new InvalidOperationException("gated handler failed");
        return _id;
    }

    public async IAsyncEnumerable<int> StreamInstanceIdAsync()
    {
        yield return _id;
        await Volatile.Read(ref _streamRelease).Task.ConfigureAwait(false);
        yield return _id;
    }

    public ValueTask DisposeAsync()
    {
        if (_tail is { } tail)
        {
            var pending = DisposeGatedAsync(tail);
            if (tail.MarkProvider)
                LeaseAmbient.Value = ProviderMarker;
            if (tail.SuppressDisposalFlow)
                ExecutionContext.SuppressFlow();
            return pending;
        }
        Interlocked.Increment(ref _disposed);
        return ValueTask.CompletedTask;
    }

    private async ValueTask DisposeGatedAsync(LeaseTail tail)
    {
        var context = SharpLinkCallContext.Current ?? throw new InvalidOperationException("No cleanup call context.");
        tail.DisposalEntered.TrySetResult(context);
        await tail.ReleaseDisposal.Task.ConfigureAwait(false);
        if (!ReferenceEquals(context, SharpLinkCallContext.Current) || LeaseAmbient.Value != _id)
            throw new InvalidOperationException("Cleanup lost its call context.");
        Interlocked.Increment(ref _disposed);
        if (tail.ServiceFault)
            throw new InvalidOperationException("gated disposal failed");
    }

    internal const int ProviderMarker = -1;

    internal sealed class LeaseTail(bool handlerFault, bool serviceFault, bool synchronousHandler,
        bool suppressDisposalFlow, bool markProvider)
    {
        internal bool HandlerFault { get; } = handlerFault;
        internal bool ServiceFault { get; } = serviceFault;
        internal bool SynchronousHandler { get; } = synchronousHandler;
        internal bool SuppressDisposalFlow { get; } = suppressDisposalFlow;
        internal bool MarkProvider { get; } = markProvider;
        internal CancellationToken HandlerToken { get; set; }
        internal TaskCompletionSource<SharpLinkCallContextSnapshot> HandlerEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<SharpLinkCallContextSnapshot> DisposalEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseHandler { get; } = NewSignal();
        internal TaskCompletionSource ReleaseDisposal { get; } = NewSignal();
    }

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
