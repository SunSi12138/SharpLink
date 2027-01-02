using System.IO.Pipelines;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharpLink.Sdk;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public class ServerConnectionStateTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VersionControlWaitsOnlyForANegotiatedBootstrapManifest(bool manifest)
    {
        var state = CreateState(static () => { }, capabilities: manifest
            ? ProtocolV2Capabilities.ContractManifest : ProtocolV2Capabilities.None);
        try
        {
            Ensure(!state.VersionControlReady, "no version requests before authentication");
            Ensure(state.MarkReady(new SharpLinkAuthenticationContext("peer")), "authenticated Ready transition");
            Ensure(state.VersionControlReady == !manifest, "only negotiated manifests delay version requests");
            if (manifest)
                state.MarkBootstrapManifestQueued(0);
            Ensure(state.VersionControlReady, "the bootstrap permits version requests");
            state.MarkDraining();
            Ensure(!state.VersionControlReady, "drain closes the same gate");
        }
        finally { await state.CloseAsync(); }
    }

    [Test]
    public async Task EarlierIdleNotificationCannotCompleteANewerPeerOneWayDrain()
    {
        var state = CreateState(static () => { });
        Ensure(state.MarkReady(null), "peer connection ready");
        state.BeginPeerOneWay();
        state.EndPeerOneWay();
        // Replay just the notification following the first decrement. No
        // waiter existed then, so the original notification had no effect.
        Action delayed = state.TrySignalPeerOneWayDrained;
        state.BeginPeerOneWay();
        try
        {
            state.MarkDraining();
            var drain = state.WaitForPeerOneWayAsync(CancellationToken.None);
            Ensure(!drain.IsCompleted, "second notification must keep GoAway pending");
            delayed();
            Ensure(!drain.IsCompleted, "an earlier idle interval released a newer OneWay dispatch");
            state.EndPeerOneWay();
            await drain.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await state.CloseAsync(); }
    }

    [Test]
    public async Task EarlierIdleNotificationCannotReleaseServicesOwnedByANewerCall()
    {
        var state = CreateState(static () => { });
        Ensure(state.MarkReady(null), "peer connection ready");
        Ensure(state.TryAcquireCall(1), "first dispatch");
        state.ReleaseCall();
        // The first zero was observed while Ready. Delay its signal until
        // another physical owner has acquired the only slot and drain starts.
        Action delayed = state.TrySignalCallsDrained;
        Ensure(state.TryAcquireCall(1), "second dispatch");
        try
        {
            state.MarkDraining();
            delayed();
            await state.CloseAsync();
            Ensure(state.ActiveCalls == 1 && !state.ServiceCleanupTask.IsCompleted,
                "a stale release completed the reverse drain and connection service cleanup");
        }
        finally
        {
            state.ReleaseCall();
            await state.CloseAsync();
        }
        await state.ServiceCleanupTask.WaitAsync(TimeSpan.FromSeconds(5));
        Ensure(state.ActiveCalls == 0, "the final owner must complete the drain");
    }

    [Test]
    public async Task LifecycleShouldPublishAuthenticationAndCloseOnce()
    {
        var disconnectCount = 0;
        var state = CreateState(() => Interlocked.Increment(ref disconnectCount));
        var authentication = new SharpLinkAuthenticationContext(subject: "alice");

        Ensure(state.LifecycleState == ServerConnectionLifecycleState.Handshaking, "initial state");
        Ensure(!state.TryAcquireCall(1),
            "a handshaking connection must not admit a business invocation");
        Ensure(!state.TryRecordAcceptedRequest(1),
            "a handshaking connection must not publish a business request ID");
        Ensure(state.DefaultCallContext is null, "handshaking connection must not publish a call context");
        Ensure(state.MarkReady(authentication), "handshake should mark the connection ready");
        state.Session.AssertStateInvariant();
        state.AssertStateInvariant();
        Ensure(ReferenceEquals(authentication, state.AuthenticationContext), "authentication must belong to the connection");
        var callContext = state.DefaultCallContext ??
            throw new Exception("ready connection must publish a default call context");
        Ensure(callContext.SessionId == state.Session.Id, "call context session ID");
        Ensure(ReferenceEquals(authentication, callContext.Authentication), "call context authentication");
        Ensure(!callContext.LocalRpcDeadline.HasValue, "default call context deadline");
        Ensure(callContext.Metadata is null, "default call context metadata");
        Ensure(ReferenceEquals(callContext, state.GetCallContextSnapshot(default, null)),
            "plain calls must reuse the default call context");

        var deadline = RpcDeadline.Create(TimeSpan.FromSeconds(30), TimeProvider.System);
        var deadlineContext = state.GetCallContextSnapshot(deadline, null);
        Ensure(!ReferenceEquals(callContext, deadlineContext), "deadline calls must not reuse the default context");
        Ensure(deadlineContext.LocalRpcDeadline.HasValue &&
               deadlineContext.LocalRpcDeadline.Timestamp == deadline.Timestamp,
            "deadline call context");
        VerifyExplicitCallIsolation(callContext, deadlineContext);
        VerifyRequestLogScope();

        var metadata = new SharpLinkMetadata();
        var metadataContext = state.GetCallContextSnapshot(default, metadata);
        Ensure(!ReferenceEquals(callContext, metadataContext), "metadata calls must not reuse the default context");
        Ensure(ReferenceEquals(metadata, metadataContext.Metadata), "metadata call context");
        Ensure(state.TryRecordAcceptedRequest(42), "ready connection should accept request IDs");
        Ensure(state.TryRecordAcceptedRequest(40) && state.LastAcceptedRequestId == 42,
            "an older arrival cannot move the GoAway upper bound backwards");
        const long unsignedHigh = long.MinValue + 2;
        Ensure(state.TryRecordAcceptedRequest(unsignedHigh) && state.TryRecordAcceptedRequest(44) &&
            state.LastAcceptedRequestId == unsignedHigh, "request ID ordering is unsigned");

        state.MarkDraining();
        state.Session.AssertStateInvariant();
        state.AssertStateInvariant();
        Ensure(!state.TryRecordAcceptedRequest(43), "draining connection must reject new request IDs");
        Ensure(state.Session.ProtocolPhase == RpcSessionProtocolPhase.Draining,
            "server connection draining must update the shared Session protocol phase");

        await Task.WhenAll(state.CloseAsync().AsTask(), state.CloseAsync().AsTask());
        state.Session.AssertStateInvariant();
        state.AssertStateInvariant();
        Ensure(state.LifecycleState == ServerConnectionLifecycleState.Closed, "closed state");
        Ensure(state.SessionTask.IsCompletedSuccessfully, "session completion should be published");
        Ensure(state.AuthenticationContext is null, "closed connection must release authentication context");
        Ensure(state.DefaultCallContext is null, "closed connection must release default call context");
        Ensure(disconnectCount == 1, "session should disconnect exactly once");
    }

    private static void VerifyRequestLogScope()
    {
        const long requestId = 71;
        var disabled = SharpLinkServerBuilder.ResolveServerLogger(NullLoggerFactory.Instance);
        Ensure(ReferenceEquals(disabled, NullLogger<SharpLinkServer>.Instance),
            "the default factory must resolve to the no-capture logger sentinel");
        using (var scope = SharpLinkServer.BeginRequestLogScope(disabled, requestId))
            Ensure(scope is not null, "the default logger still supplies its non-null no-op scope");

        foreach (var captureScopes in new[] { false, true })
        {
            var logger = new LoggerScopeProbe(captureScopes);
            using var scope = SharpLinkServer.BeginRequestLogScope(logger, requestId);

            Ensure(CountRequestLogScope(logger.Scopes, requestId) == (captureScopes ? 1 : 0),
                "the configured logger must keep exactly the intended request ID");
        }

        using var factory = new ReimplementedNullLoggerFactory();
        var resolved = SharpLinkServerBuilder.ResolveServerLogger(factory);
        Ensure(factory.CreateLoggerCalls == 1,
            "the configured NullLoggerFactory subtype must receive the ILoggerFactory.CreateLogger call");
        using var derivedScope = SharpLinkServer.BeginRequestLogScope(resolved, requestId);
        Ensure(derivedScope is not null && CountRequestLogScope(factory.Logger.Scopes, requestId) == 1,
            "the configured NullLoggerFactory subtype must expose the original request scope");
    }

    private static int CountRequestLogScope(IExternalScopeProvider scopes, long requestId)
    {
        var count = 0;
        scopes.ForEachScope((entry, _) =>
        {
            if (entry is IReadOnlyList<KeyValuePair<string, object?>> { Count: > 0 } tags &&
                tags[0] is { Key: "RequestId", Value: long id } && id == requestId)
                count++;
        }, 0);
        return count;
    }

    private sealed class ReimplementedNullLoggerFactory : NullLoggerFactory, ILoggerFactory
    {
        internal LoggerScopeProbe Logger { get; } = new(captureScopes: true);
        internal int CreateLoggerCalls { get; private set; }

        ILogger ILoggerFactory.CreateLogger(string categoryName)
        {
            CreateLoggerCalls++;
            return Logger;
        }
    }

    private sealed class LoggerScopeProbe(bool captureScopes) : ILogger
    {
        internal LoggerExternalScopeProvider Scopes { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => captureScopes ? Scopes.Push(state) : NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        { }
    }

    private static void VerifyExplicitCallIsolation(
        SharpLinkCallContextSnapshot outer, SharpLinkCallContextSnapshot inner)
    {
        var initial = ExecutionContext.Capture()!;
        var transitions = 0;
        var marker = new AsyncLocal<string?>(change =>
        {
            if (change.ThreadContextChanged)
                transitions++;
        });

        try
        {
            marker.Value = "request";
            var parent = ExecutionContext.Capture();
            var value = inner.Call;
            Ensure(value.SessionId == inner.SessionId && value.Deadline.HasValue &&
                   !outer.Call.Deadline.HasValue && outer.Call.SessionId == outer.SessionId,
                "explicit calls must retain their distinct deadlines without installing a scope");
            Ensure(ReferenceEquals(ExecutionContext.Capture(), parent) && marker.Value == "request" && transitions == 0,
                "obtaining call facts cannot alter logging scope or execution context");
            using (ExecutionContext.SuppressFlow())
                Ensure(ExecutionContext.IsFlowSuppressed() && inner.Call.SessionId == inner.SessionId,
                    "explicit access never requires execution context flow");
        }
        finally
        {
            ExecutionContext.Restore(initial);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetiringAGrantShouldNotFaultServerDrainAfterTheSessionTerminates(bool disconnect)
    {
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseTcp(0, System.Net.IPAddress.Loopback)
            .Build();
        var state = CreateState(static () => { });
        await using var registration = CreateConnectionRegistration(new ThrowingService("never activated"));
        try
        {
            Ensure(state.MarkReady(null) && state.PreparedBindings.TryInstall(registration, out _), "grant installed");
            Ensure(state.PreparedBindings.Seal(registration.VersionTarget), "a notice was pending at retirement");

            // The physical session can stop before connection cleanup cancels the worker token.
            if (disconnect)
                state.Session.NotifyDisconnected();
            else
                state.Session.BeginShutdown();
            Ensure(!state.Session.IsConnected && !state.ConnectionToken.IsCancellationRequested, "close is still pending");
            await PublishRetirementAsync(server, state).WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(state.PreparedBindings.TakeInvalidated(new long[ContractBindingWire.BindingLimit]) == 0,
                "the worker retired the obsolete notice");
        }
        finally
        {
            await state.CloseAsync();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetiringAGrantDuringDisconnectPreservesIndependentFlushFailures(bool failFlush)
    {
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseTcp(0, System.Net.IPAddress.Loopback)
            .Build();
        var output = new SendPumpPooledFlushTests.ControlledFlushWriter(asynchronousContinuations: true);
        var state = CreateState(static () => { }, output: output);
        await using var registration = CreateConnectionRegistration(new ThrowingService("never activated"));
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            Ensure(state.MarkReady(null) && state.PreparedBindings.TryInstall(registration, out _), "grant installed");
            Ensure(state.PreparedBindings.Seal(registration.VersionTarget), "retirement queued a notice");
            output.Arm();
            var publishing = PublishRetirementAsync(server, state);
            await output.Registered.WaitAsync(timeout);

            // Peer disposal wins publication while the transport still owns the notice.
            state.Session.NotifyDisconnected();
            var terminal = state.Session.PublishedFailure;
            Ensure(terminal is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed, InnerException: null } &&
                   output.FlushCancellation.IsCancellationRequested && !state.ConnectionToken.IsCancellationRequested &&
                   !publishing.IsCompleted, "only the physical session has closed");

            if (failFlush)
            {
                var failure = new InvalidOperationException("late binding notice flush failure");
                output.Fail(failure);
                var reported = await CaptureFailureAsync(publishing.WaitAsync(timeout));
                Ensure(reported is SharpLinkException { Code: SharpLinkErrorCode.ConnectionClosed } &&
                       ReferenceEquals(reported.InnerException, failure), "the worker must report the actual flush fault");
            }
            else
            {
                output.Fail(new OperationCanceledException(output.FlushCancellation));
                await publishing.WaitAsync(timeout);
            }
            Ensure(ReferenceEquals(terminal, state.Session.PublishedFailure) && output.GetResultCount == 1,
                "the earlier disconnect remains published and the flush is consumed once");
        }
        finally
        {
            output.Abort();
            await state.CloseAsync();
        }
    }

    private static Task PublishRetirementAsync(SharpLinkServer server, ServerConnectionState state)
    {
        var publish = typeof(SharpLinkServer).GetMethod("PublishBindingRetirementAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        return (Task)publish.Invoke(server, [state])!;
    }

    [Test]
    public async Task CloseShouldReleaseIdleGrantsAndKeepEachBorrowReturnable()
    {
        var state = CreateState(static () => { });
        Ensure(state.MarkReady(null), "connection ready");
        var bindings = state.PreparedBindings;
        await using var active = CreateConnectionRegistration(new ThrowingService("never activated"));
        await using var idle = CreateConnectionRegistration(new ThrowingService("never activated"));
        await using var invalidating = CreateConnectionRegistration(new ThrowingService("never activated"));
        Ensure(bindings.TryInstall(active, out var activeId), "install the active grant");
        Ensure(bindings.TryInstall(idle, out var idleId), "install another independent idle grant");
        Ensure(bindings.TryInstall(invalidating, out _), "install a different registration");
        Ensure(bindings.Seal(invalidating.VersionTarget), "an invalidation is pending before closure");
        Ensure(bindings.TryBorrow(activeId, out _, out var use), "borrow the original slot");
        using (use)
        {
            Ensure(use.CanPrepareDispatch() && bindings.Snapshot() == (2, 0, 1), "one exact borrowed grant is active");
            await state.CloseAsync();
            Ensure(bindings.Snapshot() == (0, 1, 1) && !use.CanPrepareDispatch() &&
                   !use.TryEnterExecution(isStream: false, out _, out _) &&
                   !bindings.TryResolve(idleId, out _) && !bindings.TryInstall(idle, out _) &&
                   bindings.TakeInvalidated(new long[ContractBindingWire.BindingLimit]) == 0,
                "close drops idle grants and pending notices without forgetting the exact physical borrower");
        }
        Ensure(bindings.Snapshot() == (0, 0, 0), "the last original borrow can return normally");
    }

    [Test]
    public async Task BindingGroupCutClosesOldStartsAndKeepsTheirSlotsUntilReturn()
    {
        var table = new ServerPreparedBindings();
        await using var group = CreateConnectionRegistration(new ThrowingService("never activated"));
        await using var sibling = CreateConnectionRegistration(new ThrowingService("never activated"));
        Ensure(table.TryInstall(group, out var first), "install the first group member");
        Ensure(table.TryInstall(group, out var second), "install the second group member");
        Ensure(table.TryInstall(sibling, out var other), "install the unrelated member");
        Ensure(table.TryBorrow(first, out _, out var firstUse), "capture the first exact slot");
        using (firstUse)
        {
            Ensure(table.TryBorrow(second, out _, out var secondUse), "capture the second exact slot");
            using (secondUse)
            {
                Ensure(firstUse.CanPrepareDispatch() && secondUse.CanPrepareDispatch(),
                    "both original routes pass preparation before the cut");
                Ensure(table.Seal(group.VersionTarget), "the group has pending invalidations");
                Ensure(!firstUse.CanPrepareDispatch() && !secondUse.CanPrepareDispatch() &&
                       !firstUse.TryEnterExecution(isStream: false, out _, out _) &&
                       !secondUse.TryEnterExecution(isStream: true, out _, out _) && table.Snapshot() == (1, 2, 2),
                    "the cut denies both new starts but keeps both physical owners until they return");
                Ensure(table.TryResolve(other, out var current) && ReferenceEquals(current, sibling),
                    "the cut does not close the unrelated binding");
            }
        }

        Ensure(table.Snapshot() == (1, 0, 0), "both old slots are reclaimable only after return");
        Ensure(table.TryInstall(sibling, out var replacement) && ContractBindingWire.SlotIndex(replacement) == ContractBindingWire.SlotIndex(first) &&
               replacement != first && !table.TryResolve(first, out _), "slot reuse does not reopen the previous incarnation");
        Ensure(table.TryBorrow(replacement, out _, out var nextUse), "capture the new incarnation");
        using (nextUse)
        {
            Ensure(nextUse.TryEnterExecution(isStream: false, out var selected, out var lease) &&
                   ReferenceEquals(selected, sibling) && !lease.IsAcquired,
                "the new static incarnation can start without a dynamic module lease");
            table.Release(replacement);
            Ensure(!nextUse.CanPrepareDispatch() && !nextUse.TryEnterExecution(isStream: false, out _, out _),
                "single-binding release prevents subsequent preparation and execution claims");
        }
    }

    [Test]
    public async Task FirstBindingWordStaysInlineAndBothSidesOfTheBoundaryCloseWithOutstandingUses()
    {
        var table = new ServerPreparedBindings();
        await using var service = CreateConnectionRegistration(new ThrowingService("never activated"));
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
                                                     System.Reflection.BindingFlags.NonPublic;
        var words = typeof(ServerPreparedBindings).GetField("_additionalOpenSlots", flags)!;
        var slots = typeof(ServerPreparedBindings).GetField("_slots", flags)!;
        Ensure(table.TryInstall(service, out _), "install the first grant");
        Ensure(slots.GetValue(table) is Array { Length: 1 }, "one grant needs only one binding slot");
        long lower = 0;
        for (var i = 1; i < 64; i++)
            Ensure(table.TryInstall(service, out lower), "fill the first word");
        Ensure(words.GetValue(table) is null, "the first 64 grants need no separate bitmap");
        Ensure(table.TryBorrow(lower, out _, out var lowUse), "borrow the last inline bit");
        using (lowUse)
        {
            Ensure(table.TryInstall(service, out var upper), "allocate the second word");
            Ensure(table.TryBorrow(upper, out _, out var highUse), "borrow the first overflow bit");
            using (highUse)
            {
                Ensure(lowUse.CanPrepareDispatch() && highUse.CanPrepareDispatch(), "both words are open");
                table.Release(lower);
                Ensure(!lowUse.CanPrepareDispatch() && highUse.CanPrepareDispatch(),
                    "releasing bit 63 must preserve bit 64");
                await Task.Run(table.Close);
                Ensure(!lowUse.CanPrepareDispatch() && !highUse.CanPrepareDispatch() &&
                       table.Snapshot() == (0, 2, 2), "close denies both starts without losing either lease");
            }
        }
        Ensure(table.Snapshot() == (0, 0, 0), "both pinned slots drain on return");
    }

    [Test]
    public async Task BindingTableGrowthPreservesRetiringBorrowAndPendingNotice()
    {
        var table = new ServerPreparedBindings();
        await using var retiring = CreateConnectionRegistration(new ThrowingService("never activated"));
        await using var live = CreateConnectionRegistration(new ThrowingService("never activated"));
        Ensure(table.TryInstall(retiring, out var original), "install the initial grant");
        Ensure(table.TryBorrow(original, out _, out var borrow), "hold the old grant through table growth");
        long last = 0;
        using (borrow)
        {
            Ensure(table.Seal(retiring.VersionTarget), "retirement records a notice while the borrower is active");
            for (var index = 1; index < ContractBindingWire.BindingLimit; index++)
            {
                Ensure(table.TryInstall(live, out var binding) && ContractBindingWire.SlotIndex(binding) == index &&
                       table.TryResolve(binding, out var current) && ReferenceEquals(current, live),
                    "growing the table must retain published indices and exact service selection");
                last = binding;
            }

            Ensure(!borrow.CanPrepareDispatch() && !borrow.TryEnterExecution(isStream: false, out _, out _) &&
                   table.Snapshot() == (ContractBindingWire.BindingLimit - 1, 1, 1) &&
                   !table.TryInstall(live, out _), "an old physical borrower still occupies one of the binding slots");
            var notices = new long[ContractBindingWire.BindingLimit];
            Ensure(table.TakeInvalidated(notices) == 1 && notices[0] == original && table.TakeInvalidated(notices) == 0,
                "growth preserves the queued notice for the exact original token");
        }

        Ensure(table.TryInstall(live, out var replacement) &&
               ContractBindingWire.SlotIndex(replacement) == ContractBindingWire.SlotIndex(original) && replacement != original &&
               !table.TryResolve(original, out _) && table.IsRetired(original),
            "only physical return enables reuse at the next incarnation");
        Ensure(table.TryBorrow(last, out _, out var lastUse), "borrow the last protocol slot after growth");
        using (lastUse)
        {
            Ensure(lastUse.CanPrepareDispatch(), "the last protocol slot retains its independent open state");
            table.Release(last);
            Ensure(!lastUse.CanPrepareDispatch() && table.TryResolve(replacement, out _),
                "retiring the last slot leaves the first slot open");
        }
        table.Close();
        Ensure(table.Snapshot() == (0, 0, 0), "close reclaims all grown slots");
    }

    [Test]
    public async Task OpenBorrowAdmitsOriginalStaticRegistrationAfterTableGrowth()
    {
        var table = new ServerPreparedBindings();
        await using var first = CreateConnectionRegistration(new ThrowingService("never activated"));
        await using var sibling = CreateConnectionRegistration(new ThrowingService("never activated"));
        Ensure(table.TryInstall(first, out var original), "publish the original static binding");
        Ensure(table.TryBorrow(original, out _, out var borrow), "borrow it before table growth");
        using (borrow)
        {
            for (var index = 1; index < ContractBindingWire.BindingLimit; index++)
                Ensure(table.TryInstall(sibling, out _), "fill the table through every growth step");

            Ensure(borrow.TryEnterExecution(isStream: false, out var selected, out var lease) &&
                   ReferenceEquals(selected, first) && !lease.IsAcquired,
                "the physical borrow still admits its original static service, without a dynamic lease");
            table.Release(original);
            Ensure(!borrow.TryEnterExecution(isStream: false, out _, out _) && !table.TryInstall(sibling, out _),
                "release closes admission but the physical borrow still pins the full table");
        }

        Ensure(table.TryInstall(sibling, out var next) && next != original &&
               ContractBindingWire.SlotIndex(next) == ContractBindingWire.SlotIndex(original),
            "return frees the old slot for a new incarnation");
    }

    [Test]
    public async Task CloseShouldWaitForSessionLoopToReleaseItsReadBuffer()
    {
        var input = new Pipe();
        var reader = new CompletionTrackingPipeReader(input.Reader);
        var output = new Pipe();
        var transport = RpcSessionTestFixture.Transport(
            Guid.NewGuid().ToString("N"),
            reader,
            output.Writer);
        var session = new RpcSession(transport, RpcSessionTestFixture.ServerOptions());
        var state = new ServerConnectionState(
            session,
            new RpcSessionGeneratedServerBridge(session),
            CreateCallCancellations(),
            CancellationToken.None,
            RpcSessionTestFixture.RuntimeContext.TimeProvider);
        var stream = new ShutdownJoiningDispatcher();
        session.StreamManager.Register(7, 1, stream);
        var streamDispatch = session.StreamManager.DispatchChunkAsync(
            7,
            1,
            new ReadOnlySequence<byte>(new byte[] { 1 })).AsTask();
        await stream.Entered.WaitAsync(TimeSpan.FromSeconds(2));
        state.MarkSessionLoopStarted();

        var close = state.CloseAsync().AsTask();

        Ensure(state.ConnectionToken.IsCancellationRequested,
            "close must cancel the session loop before waiting for its read buffer");
        Ensure(!close.IsCompleted,
            "close must not complete the PipeReader while the session loop still owns a ReadResult");
        Ensure(!session.IsConnected,
            "close must signal stream and send-pump shutdown before joining the read loop");
        await streamDispatch.WaitAsync(TimeSpan.FromSeconds(2));
        Ensure(stream.CompleteCount == 1,
            "the pre-disposal shutdown phase must release a read loop blocked in stream dispatch");
        Ensure(reader.CompleteCount == 0 && transport.DisposeCount == 0,
            "PipeReader and transport completion must wait until the read buffer has been released");

        state.MarkSessionLoopCompleted();
        // The ownership invariant ends at the loop-completed publication. Session disposal is a
        // cleanup tail and must not be turned into a two-second read-buffer ownership deadline.
        await close;

        Ensure(reader.CompleteCount == 1 && transport.DisposeCount == 1,
            "PipeReader and transport completion should resume after the loop releases its buffer");
        Ensure(state.LifecycleState == ServerConnectionLifecycleState.Closed, "closed state");
        await input.Writer.CompleteAsync();
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task DefaultCallContextShouldBeIsolatedPerConnectionAndSafeForConcurrentReads()
    {
        var first = CreateState(static () => { });
        var second = CreateState(static () => { });
        var firstAuthentication = new SharpLinkAuthenticationContext(subject: "alice");
        var secondAuthentication = new SharpLinkAuthenticationContext(subject: "bob");

        Ensure(first.MarkReady(firstAuthentication), "first ready");
        Ensure(second.MarkReady(secondAuthentication), "second ready");

        var firstContext = first.DefaultCallContext ?? throw new Exception("first context");
        var secondContext = second.DefaultCallContext ?? throw new Exception("second context");
        Ensure(!ReferenceEquals(firstContext, secondContext), "connections must not share call contexts");
        Ensure(ReferenceEquals(firstAuthentication, firstContext.Authentication), "first authentication");
        Ensure(ReferenceEquals(secondAuthentication, secondContext.Authentication), "second authentication");

        Parallel.For(0, 1024, _ =>
            Ensure(ReferenceEquals(firstContext, first.DefaultCallContext), "concurrent context read"));

        await first.CloseAsync();
        await second.CloseAsync();
    }

    [Test]
    public async Task ServerCancellationShouldCancelOnlyLinkedConnectionState()
    {
        using var serverCancellation = new CancellationTokenSource();
        var state = CreateState(static () => { }, serverCancellation.Token);
        var unrelated = CreateState(static () => { });

        serverCancellation.Cancel();

        Ensure(state.ConnectionToken.IsCancellationRequested, "linked connection token should be canceled");
        Ensure(!unrelated.ConnectionToken.IsCancellationRequested, "unrelated connection token should remain active");
        await state.CloseAsync();
        await unrelated.CloseAsync();
    }

    [Test]
    public async Task CallAdmissionShouldBePerConnectionAndRecoverCapacity()
    {
        var first = CreateState(static () => { });
        var second = CreateState(static () => { });
        Ensure(first.MarkReady(null), "first ready");
        Ensure(second.MarkReady(null), "second ready");
        first.AssertStateInvariant();
        second.AssertStateInvariant();

        Ensure(first.TryAcquireCall(1), "first call should acquire capacity");
        Ensure(!first.TryAcquireCall(1), "same connection should enforce its limit");
        Ensure(second.TryAcquireCall(1), "another connection should have independent capacity");
        first.ReleaseCall();
        Ensure(first.TryAcquireCall(1), "released capacity should be reusable");

        first.ReleaseCall();
        second.ReleaseCall();
        await first.CloseAsync();
        await second.CloseAsync();
    }

    [Test]
    public async Task ConnectionServiceCleanupShouldSurfaceEveryFailure()
    {
        var state = CreateState(static () => { });
        Ensure(state.MarkReady(null), "connection ready");
        var firstService = new ThrowingService("first connection service cleanup failed");
        var secondService = new ThrowingService("second connection service cleanup failed");
        var first = CreateConnectionRegistration(firstService);
        var second = CreateConnectionRegistration(secondService);
        _ = await state.AcquireServiceAsync(first, default);
        _ = await state.AcquireServiceAsync(second, default);

        await state.CloseAsync();
        var failure = await CaptureFailureAsync(state.ServiceCleanupTask);

        Ensure(ContainsMessage(failure, "first connection service cleanup failed"),
            "connection cleanup must retain the first service failure");
        Ensure(ContainsMessage(failure, "second connection service cleanup failed"),
            "connection cleanup must retain the second service failure");
        Ensure(firstService.DisposeCount == 1 && secondService.DisposeCount == 1,
            "one service failure must not skip later connection services");
    }

    [Test]
    public async Task CloseShouldPreserveCancellationAndSessionCleanupFailures()
    {
        // A second CloseAsync call would observe the shared completion task itself.
        await TaskFaultAssert.ObservedAsync(new InvalidOperationException("single close failure"), static async fault =>
        {
            var single = CreateState(() => throw fault);
            var observed = await CaptureFailureAsync(single.CloseAsync().AsTask());
            Ensure(ReferenceEquals(fault, observed), "a sole closer must observe the original session failure");
        });

        var cleanup = new InvalidOperationException("session cleanup failed");
        var cancellation = new InvalidOperationException("connection cancellation failed");
        var state = CreateState(() => throw cleanup);
        using var registration = state.ConnectionToken.Register(() => throw cancellation);

        var failure = await CaptureFailureAsync(state.CloseAsync().AsTask());
        var repeated = await CaptureFailureAsync(state.CloseAsync().AsTask());

        Ensure(failure is AggregateException aggregate && ReferenceEquals(failure, repeated) &&
               aggregate.Flatten().InnerExceptions is { Count: 2 } causes &&
               causes.Contains(cancellation) && causes.Contains(cleanup),
            "both close callers must receive the same aggregate with both original failures");
        Ensure(ContainsMessage(failure, "connection cancellation failed"),
            "connection close must retain cancellation callback failure");
        Ensure(ContainsMessage(failure, "session cleanup failed"),
            "connection close must retain Session cleanup failure");
    }

    private static ServerConnectionState CreateState(
        Action disconnect,
        CancellationToken serverToken = default,
        ProtocolV2Capabilities capabilities = ProtocolV2Capabilities.None,
        PipeWriter? output = null)
    {
        var input = new Pipe();
        var transport = RpcSessionTestFixture.Transport(
            Guid.NewGuid().ToString("N"),
            input.Reader,
            output ?? new Pipe().Writer,
            () =>
            {
                disconnect();
                return ValueTask.CompletedTask;
            });
        var session = new RpcSession(transport, RpcSessionTestFixture.ServerOptions());
        RpcSessionTestFixture.CompleteHandshake(session, capabilities);
        return new ServerConnectionState(
            session,
            new RpcSessionGeneratedServerBridge(session),
            CreateCallCancellations(),
            serverToken,
            RpcSessionTestFixture.RuntimeContext.TimeProvider);
    }

    private static StripedLongMap<ServerCallCancellationState> CreateCallCancellations()
        => new(RpcSessionTestFixture.RuntimeContext.Concurrency);

    private static ServiceRegistration CreateConnectionRegistration(ThrowingService service)
        => ServiceRegistration.CreateConnection(
            typeof(object),
            new StubMarker(),
            new ScopeFactory(),
            _ => service,
            disposeService: true);

    private static async Task<Exception> CaptureFailureAsync(Task operation)
    {
        try
        {
            await operation;
        }
        catch (Exception exception)
        {
            return exception;
        }
        throw new Exception("expected the operation to fail");
    }

    private static bool ContainsMessage(Exception exception, string message)
    {
        if (exception.Message == message)
            return true;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (ContainsMessage(inner, message))
                    return true;
            }
            return false;
        }
        return exception.InnerException is { } nested && ContainsMessage(nested, message);
    }

    private sealed class ScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope();
    }

    private sealed class Scope : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = new EmptyServiceProvider();
        public void Dispose() { }
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class CompletionTrackingPipeReader(PipeReader inner) : PipeReader
    {
        private int _completeCount;

        internal int CompleteCount => Volatile.Read(ref _completeCount);

        public override void AdvanceTo(SequencePosition consumed) => inner.AdvanceTo(consumed);

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
            => inner.AdvanceTo(consumed, examined);

        public override void CancelPendingRead() => inner.CancelPendingRead();

        public override void Complete(Exception? exception = null)
        {
            Interlocked.Increment(ref _completeCount);
            inner.Complete(exception);
        }

        public override async ValueTask CompleteAsync(Exception? exception = null)
        {
            Interlocked.Increment(ref _completeCount);
            await inner.CompleteAsync(exception);
        }

        public override bool TryRead(out ReadResult result) => inner.TryRead(out result);

        public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            => inner.ReadAsync(cancellationToken);
    }

    private sealed class ShutdownJoiningDispatcher : IStreamDispatcher
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _completeCount;

        internal Task Entered => _entered.Task;
        internal int CompleteCount => Volatile.Read(ref _completeCount);

        public async ValueTask DispatchAsync(ReadOnlySequence<byte> payload)
        {
            _ = payload;
            _entered.TrySetResult();
            await _release.Task.ConfigureAwait(false);
        }

        public void Complete(bool isError, string? errorMessage)
            => Complete(isError ? new Exception(errorMessage) : null);

        public void Complete(Exception? exception)
        {
            _ = exception;
            Interlocked.Increment(ref _completeCount);
            _release.TrySetResult();
        }
    }

    private sealed class ThrowingService(string message) : IAsyncDisposable
    {
        private int _disposeCount;
        internal int DisposeCount => Volatile.Read(ref _disposeCount);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.FromException(new InvalidOperationException(message));
        }
    }

    private sealed class StubMarker : IRpcStub
    {
        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            method = default;
            return false;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
