using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using SharpLink.Server;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public class ServerRequestPermitTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReservedPermitShouldHoldCapacityAndReleaseExactlyOnce(bool mayDecode)
    {
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 1;
                options.FlowControl.MaxConcurrentCallsPerServer = 1;
            })
            .UseTransport(new IdleListener())
            .Build();
        await using var session = CreateSession("permit-capacity");
        var connection = CreateConnection(session);
        Ensure(connection.MarkReady(null), "connection ready");
        SetServerState(server, 2); // Running

        try
        {
            var admission = server.TryReserveCall(connection, mayDecode, out var permit);
            Ensure(admission == ServerCallAdmissionResult.Acquired && permit is not null,
                "first permit must reserve call capacity");
            var reservedPermit = permit!;
            Ensure(reservedPermit.IsReserved && !reservedPermit.IsActive,
                "new permit must start in Reserved state");
            Ensure(server.PendingCallAdmissionsForDiagnostics == 0 &&
                   server.ActiveCallCountForDiagnostics == 1 &&
                   connection.ActiveCalls == 1,
                "Reserved permit must remain visible to the existing drain-safe capacity accounting");

            var rejected = server.TryReserveCall(connection, mayDecode, out var rejectedPermit);
            Ensure(rejected == ServerCallAdmissionResult.PerConnectionCapacityExhausted &&
                   rejectedPermit is null,
                "a Reserved permit must consume the configured connection capacity before activation");

            if (!mayDecode)
            {
                Ensure(!reservedPermit.TryAcquireDecodePermit(0, out var decodePermit) && decodePermit is null,
                    "a plain request must not upgrade into decode ownership");
            }
            var alias = reservedPermit;
            reservedPermit.Activate();
            Ensure(reservedPermit.IsActive && !reservedPermit.IsReserved,
                "Activate must move the unique permit to Active without changing occupied capacity");
            Ensure(server.ActiveCallCountForDiagnostics == 1 && connection.ActiveCalls == 1,
                "activation must not acquire a second call slot");

            alias.Dispose();
            reservedPermit.Dispose();
            Ensure(server.PendingCallAdmissionsForDiagnostics == 0 &&
                   server.ActiveCallCountForDiagnostics == 0 &&
                   connection.ActiveCalls == 0,
                "aliases must release the backing local/global capacity exactly once");

            var recovered = server.TryReserveCall(connection, mayDecode, out var recoveredPermit);
            Ensure(recovered == ServerCallAdmissionResult.Acquired &&
                   recoveredPermit is not null,
                "capacity must be reusable after permit disposal");
            recoveredPermit!.Dispose();
            Ensure(server.ActiveCallCountForDiagnostics == 0 && connection.ActiveCalls == 0,
                "disposing a still-Reserved permit must roll capacity back without activation");
        }
        finally
        {
            SetServerState(server, 3); // Draining
            await connection.CloseAsync();
            await connection.ServiceCleanupTask;
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ConcurrentDisposeShouldWaitUntilBackingCapacityIsReleased(bool mayDecode)
    {
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 1;
                options.FlowControl.MaxConcurrentCallsPerServer = 1;
            })
            .UseTransport(new IdleListener())
            .Build();
        await using var session = CreateSession("permit-concurrent-dispose");
        var connection = CreateConnection(session);
        Ensure(connection.MarkReady(null), "connection ready");
        SetServerState(server, 2); // Running

        using var releaseClaimed = new ManualResetEventSlim();
        using var allowRelease = new ManualResetEventSlim();
        using var secondObservedReleasing = new ManualResetEventSlim();
        Task? firstDispose = null;
        Task? secondDispose = null;
        ServerRequestPermit? permit = null;

        try
        {
            var hooks = new ServerRequestPermitTestHooks
            {
                ReleaseClaimed = () =>
                {
                    releaseClaimed.Set();
                    allowRelease.Wait();
                },
                DisposeObservedReleasing = () => secondObservedReleasing.Set()
            };
            var admission = server.TryReserveCall(connection, hooks, mayDecode, out permit);
            Ensure(admission == ServerCallAdmissionResult.Acquired && permit is not null,
                "permit reservation");
            var reservedPermit = permit!;
            if (!mayDecode)
            {
                Ensure(!reservedPermit.TryAcquireDecodePermit(0, out var decodePermit) && decodePermit is null,
                    "a plain request must not upgrade into decode ownership");
            }
            var alias = reservedPermit;

            var firstDisposeTask = Task.Factory.StartNew(
                reservedPermit.Dispose,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            firstDispose = firstDisposeTask;
            Ensure(releaseClaimed.Wait(TimeSpan.FromSeconds(1)),
                "the first disposer must claim release before the race probe continues");
            Ensure(server.ActiveCallCountForDiagnostics == 1 && connection.ActiveCalls == 1,
                "capacity must remain occupied while the release winner is paused before ReleaseCall");

            var secondReturned = 0;
            var secondDisposeTask = Task.Factory.StartNew(
                () =>
                {
                    alias.Dispose();
                    Volatile.Write(ref secondReturned, 1);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            secondDispose = secondDisposeTask;
            Ensure(secondObservedReleasing.Wait(TimeSpan.FromSeconds(1)),
                "the second disposer must observe the in-progress Releasing state");
            Ensure(Volatile.Read(ref secondReturned) == 0 && !secondDisposeTask.IsCompleted,
                "a concurrent alias must not return from Dispose while backing capacity is still owned");
            Ensure(server.ActiveCallCountForDiagnostics == 1 && connection.ActiveCalls == 1,
                "the second disposer must not release or hide backing capacity owned by the winner");

            allowRelease.Set();
            await Task.WhenAll(firstDisposeTask, secondDisposeTask).WaitAsync(TimeSpan.FromSeconds(1));
            Ensure(Volatile.Read(ref secondReturned) == 1,
                "the waiting disposer must return after terminal Disposed is published");
            Ensure(server.ActiveCallCountForDiagnostics == 0 && connection.ActiveCalls == 0,
                "the release winner must free both capacity scopes exactly once");

            var recovered = server.TryReserveCall(connection, mayDecode, out var recoveredPermit);
            Ensure(recovered == ServerCallAdmissionResult.Acquired &&
                   recoveredPermit is not null,
                "capacity must be reusable after both disposal aliases complete");
            recoveredPermit!.Dispose();
        }
        finally
        {
            allowRelease.Set();
            if (firstDispose is not null)
                await firstDispose;
            if (secondDispose is not null)
                await secondDispose;
            permit?.Dispose();
            SetServerState(server, 3); // Draining
            await connection.CloseAsync();
            await connection.ServiceCleanupTask;
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReservedPermitShouldKeepServerDrainOpenUntilDisposed(bool mayDecode)
    {
        await using var server = (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 1;
                options.FlowControl.MaxConcurrentCallsPerServer = 1;
            })
            .UseTransport(new IdleListener())
            .Build();
        await using var session = CreateSession("permit-drain");
        var connection = CreateConnection(session);
        Ensure(connection.MarkReady(null), "connection ready");
        SetServerState(server, 2); // Running

        var admission = server.TryReserveCall(connection, mayDecode, out var permit);
        Ensure(admission == ServerCallAdmissionResult.Acquired && permit is not null,
            "permit reservation");
        var reservedPermit = permit!;
        Ensure(reservedPermit.IsReserved, "permit must remain Reserved for the drain-boundary probe");

        SetServerState(server, 3); // Draining
        InvokeTrySignalCallsDrained(server);
        Ensure(!server.CallsDrainedForDiagnostics.IsCompleted,
            "drain must not complete while a Reserved permit owns capacity");
        Ensure(server.ActiveCallCountForDiagnostics == 1 && connection.ActiveCalls == 1,
            "Reserved ownership must remain counted across the server drain boundary");

        reservedPermit.Dispose();
        await server.CallsDrainedForDiagnostics.WaitAsync(TimeSpan.FromSeconds(1));
        Ensure(server.ActiveCallCountForDiagnostics == 0 && connection.ActiveCalls == 0,
            "disposing the Reserved permit must release both capacity scopes");

        await connection.CloseAsync();
        await connection.ServiceCleanupTask;
    }

    [Test]
    public async Task PlainDispatchSlotShouldFallbackAndIgnoreStaleAliasesAcrossReuse()
    {
        const int slots = 16;
        await using var server = CreateDispatchPermitServer(slots + 1);
        await using var session = CreateSession("plain-dispatch-slots");
        var (connection, admission) = CreateDispatchPermitConnection(server, session, slots + 1);
        var acquired = new List<ServerDispatchPermit>();
        try
        {
            for (var index = 0; index < slots; index++)
            {
                var permit = ReservePlainDispatch(admission, connection);
                acquired.Add(permit);
                Ensure(UsesPlainSlot(permit) && permit.IsReserved, "each concurrent call uses a distinct reusable slot");
                permit.Activate();
            }
            Ensure(acquired.All(permit => permit.IsActive), "all reusable slots remain active independently");

            var fallback = ReservePlainDispatch(admission, connection);
            acquired.Add(fallback);
            Ensure(!UsesPlainSlot(fallback) && fallback.IsReserved, "full slot cache uses original heap permit");
            fallback.Activate();
            var rejection = admission.TryReserveDispatchCall(connection, false, true, out _);
            Ensure(rejection == ServerCallAdmissionResult.PerConnectionCapacityExhausted,
                "cache fallback must not change the capacity limit");
            Ensure(server.ActiveCallCountForDiagnostics == slots + 1 && connection.ActiveCalls == slots + 1,
                "all permits counted");

            foreach (var index in new[] { 0, 8, slots - 1 })
            {
                var stale = acquired[index];
                await Task.Run(stale.Dispose);
                var next = ReservePlainDispatch(admission, connection);
                acquired.Add(next);
                Ensure(UsesPlainSlot(next) && next.IsReserved, "released slot reused across threads");
                Ensure(!stale.IsReserved && !stale.IsActive, "old alias observes only its own generation");
                stale.ReleaseDecodeResources();
                stale.Dispose();
                try
                {
                    stale.Activate();
                    throw new Exception("stale activation must fail");
                }
                catch (ObjectDisposedException) { }

                Ensure(next.IsReserved && connection.ActiveCalls == slots + 1,
                    "stale alias cannot mutate a newer generation");
                Ensure(!next.TryAcquireDecodePermit(0, out var decodePermit) && decodePermit is null,
                    "reusable slot must never acquire decode resources");
                next.Activate();
            }

            // Race duplicate releases of each old/new lease on other workers.
            // Each valid rental owns exactly one local and one global increment.
            await Task.WhenAll(acquired.Select(permit => Task.Run(() =>
            {
                permit.Dispose();
                permit.Dispose();
            })));
            Ensure(server.ActiveCallCountForDiagnostics == 0 && connection.ActiveCalls == 0,
                "all slots and heap fallback released exactly once");
        }
        finally
        {
            foreach (var permit in acquired)
                permit.Dispose();
            SetServerState(server, 3);
            await connection.CloseAsync();
            await connection.ServiceCleanupTask;
        }
    }

    [Test]
    public async Task PlainDispatchSlotShouldStayOccupiedUntilFaultedResponseFinishes()
    {
        await using var server = CreateDispatchPermitServer();
        await using var session = CreateSession("plain-dispatch-slot-response");
        var (connection, admission) = CreateDispatchPermitConnection(server, session);
        try
        {
            var slot = ReservePlainDispatch(admission, connection);
            Ensure(UsesPlainSlot(slot), "slot acquired");
            slot.Activate();

            var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var signal = new InvalidOperationException("injected response failure");
            var releaseAfterResponse = typeof(SharpLinkServer).GetMethod(
                "ReleaseDispatchResourcesAfterResponseAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("cannot find response-completion release helper");
            var pending = (ValueTask)releaseAfterResponse.Invoke(server,
            [
                new ValueTask(send.Task),
                null,
                71L,
                connection.CallCancellations,
                connection,
                slot
            ])!;
            Ensure(!pending.IsCompleted && connection.ActiveCalls == 1 && slot.IsActive,
                "a pending response still owns the active slot and capacity");
            var other = ReservePlainDispatch(admission, connection);
            Ensure(UsesPlainSlot(other) && slot.IsActive && other.IsReserved,
                "pending response retains its own slot while another call uses a distinct slot");
            Ensure(admission.TryReserveDispatchCall(connection, false, true, out _) ==
                ServerCallAdmissionResult.PerConnectionCapacityExhausted, "capacity remains two despite larger cache");
            other.Dispose();
            Ensure(slot.IsActive && connection.ActiveCalls == 1, "other release cannot free the pending slot");

            SetServerState(server, 3);
            InvokeTrySignalCallsDrained(server);
            Ensure(!server.CallsDrainedForDiagnostics.IsCompleted, "response retains server drain");
            send.SetException(signal);
            try
            {
                await pending;
                throw new Exception("faulted response must propagate original failure");
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, signal)) { }

            await server.CallsDrainedForDiagnostics.WaitAsync(TimeSpan.FromSeconds(1));
            Ensure(!slot.IsActive && server.ActiveCallCountForDiagnostics == 0 && connection.ActiveCalls == 0,
                "the faulted response must release both scopes before drain closes");
        }
        finally
        {
            SetServerState(server, 3);
            await connection.CloseAsync();
            await connection.ServiceCleanupTask;
        }
    }

    [Test]
    public async Task DecodeDispatchPermitShouldReusePoolIgnoreStaleAliasesAndTransferDecodedBytesInline()
    {
        const int slots = 16;
        await using var server = CreateDispatchPermitServer(slots + 1);
        await using var session = CreateSession("decode-dispatch-slots");
        var (connection, admission) = CreateDispatchPermitConnection(server, session, slots + 1);
        var acquired = new List<ServerDispatchPermit>();
        try
        {
            for (var index = 0; index < slots + 1; index++)
            {
                var result = admission.TryReserveDispatchCall(connection, mayDecode: true, reusePlainPermit: true, out var permit);
                Ensure(result == ServerCallAdmissionResult.Acquired, "decode dispatch permit acquired");
                Ensure(UsesPlainSlot(permit) && permit.IsReserved, "pooled decode permit starts reserved with positive generation");
                acquired.Add(permit);
            }

            Ensure(admission.TryReserveDispatchCall(connection, mayDecode: true, reusePlainPermit: true, out _) ==
                ServerCallAdmissionResult.PerConnectionCapacityExhausted,
                "pooled decode permit must not change capacity limits");
            Ensure(server.ActiveCallCountForDiagnostics == slots + 1 && connection.ActiveCalls == slots + 1,
                "all decode permits counted");

            var stale = acquired[0];
            var ownerField = typeof(ServerDispatchPermit).GetField("_owner", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("cannot find dispatch permit owner");
            var firstOwner = ownerField.GetValue(stale);

            Ensure(stale.TryAcquireDecodePermit(64, out var firstDecode) && firstDecode is not null,
                "decode permit acquired from pooled dispatch permit");
            Ensure(server.ActiveDecodeCountForDiagnostics == 1 && server.RetainedCompressedBytesForDiagnostics == 64,
                "active decode and retained compressed bytes tracked");
            Ensure(firstDecode!.TryReserveDecodedBytes(256), "decoded bytes reserved");
            Ensure(server.DecodedBytesInFlightForDiagnostics == 256, "decoded bytes tracked");
            firstDecode.CompleteDecode();
            Ensure(server.ActiveDecodeCountForDiagnostics == 0 && server.RetainedCompressedBytesForDiagnostics == 0 &&
                server.DecodedBytesInFlightForDiagnostics == 256,
                "complete decode releases decode slot and retained bytes while keeping decoded bytes");

            using var payloadPool = new SharpLinkBufferWriterPool(new BufferWriterPoolOptions());
            var callState = ServerCallCancellationState.Rent(
                requestId: 91L,
                deadline: default,
                timeProvider: TimeProvider.System,
                connectionClosedToken: CancellationToken.None,
                serverStoppingToken: CancellationToken.None,
                supportsCooperativeCancellation: false);
            try
            {
                callState.AttachPayloadOwner(payloadPool, payloadPool.Rent());
                stale.TransferDecodedBytesTo(callState);
                Ensure(firstDecode.DecodedBytesOwned == 0 && server.DecodedBytesInFlightForDiagnostics == 256,
                    "decoded bytes transferred inline to call state without releasing budget early");
                stale.Activate();
                Ensure(stale.IsActive, "activated pooled decode permit");
                stale.Dispose();
                Ensure(server.DecodedBytesInFlightForDiagnostics == 256,
                    "call state still owns decoded bytes after request permit disposal");
            }
            finally
            {
                callState.Dispose();
            }

            Ensure(server.DecodedBytesInFlightForDiagnostics == 0,
                "disposing call state releases inline decoded bytes");

            var reuseResult = admission.TryReserveDispatchCall(connection, mayDecode: true, reusePlainPermit: true, out var reused);
            Ensure(reuseResult == ServerCallAdmissionResult.Acquired && UsesPlainSlot(reused) && reused.IsReserved,
                "released pooled decode permit re-acquired");
            acquired.Add(reused);
            Ensure(ReferenceEquals(ownerField.GetValue(reused), firstOwner),
                "released decode permit returned to pool and reused");
            Ensure(reused.TryAcquireDecodePermit(32, out var reusedDecode) && ReferenceEquals(reusedDecode, firstDecode),
                "reused decode permit reuses embedded ServerDecodePermit");
            Ensure(server.ActiveDecodeCountForDiagnostics == 1 && server.RetainedCompressedBytesForDiagnostics == 32,
                "reused decode permit tracks new decode budget");

            Ensure(!stale.IsReserved && !stale.IsActive, "stale alias observes only its own generation");
            Ensure(!stale.TryAcquireDecodePermit(16, out var denied) && denied is null,
                "stale alias cannot acquire decode permit on newer generation");
            stale.ReleaseDecodeResources();
            Ensure(server.ActiveDecodeCountForDiagnostics == 1 && server.RetainedCompressedBytesForDiagnostics == 32,
                "stale ReleaseDecodeResources cannot disturb newer generation");
            stale.Dispose();
            Ensure(reused.IsReserved && server.ActiveCallCountForDiagnostics == slots + 1,
                "stale Dispose cannot release newer generation");
            try
            {
                stale.Activate();
                throw new Exception("stale activation must fail");
            }
            catch (ObjectDisposedException) { }

            reusedDecode!.CompleteDecode();
            reused.Activate();
            Ensure(reused.IsActive, "newer generation still activates cleanly after stale alias probes");

            await Task.WhenAll(acquired.Select(permit => Task.Run(() =>
            {
                permit.Dispose();
                permit.Dispose();
            })));
            Ensure(server.ActiveCallCountForDiagnostics == 0 && connection.ActiveCalls == 0 &&
                server.ActiveDecodeCountForDiagnostics == 0 && server.RetainedCompressedBytesForDiagnostics == 0 &&
                server.DecodedBytesInFlightForDiagnostics == 0,
                "all pooled decode permits and decode resources released exactly once");
        }
        finally
        {
            foreach (var permit in acquired)
                permit.Dispose();
            SetServerState(server, 3);
            await connection.CloseAsync();
            await connection.ServiceCleanupTask;
        }
    }

    [Test]
    public async Task ReleaseDecodeResourcesShouldSerializeWithConcurrentDisposeBeforePoolReuse()
    {
        await using var server = CreateDispatchPermitServer(capacity: 2);
        await using var session = CreateSession("decode-release-dispose-race");
        var (connection, admission) = CreateDispatchPermitConnection(server, session, capacity: 2);
        using var enteredDetach = new ManualResetEventSlim();
        using var allowFinishDetach = new ManualResetEventSlim();
        Task? releaseTask = null;
        Task? disposeTask = null;
        try
        {
            var resultA = admission.TryReserveDispatchCall(
                connection, mayDecode: true, reusePlainPermit: true, out var permitA);
            Ensure(resultA == ServerCallAdmissionResult.Acquired && UsesPlainSlot(permitA),
                "Generation A pooled decode permit acquired");
            Ensure(permitA.TryAcquireDecodePermit(64, out var decodeA) && decodeA is not null,
                "Generation A decode permit acquired");
            Ensure(decodeA!.TryReserveDecodedBytes(256), "Generation A decoded bytes reserved");

            var ownerField = typeof(ServerDispatchPermit).GetField(
                "_owner", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("cannot find dispatch permit owner");
            var gateField = typeof(ServerRequestPermit).GetField(
                "_resourceGate", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("cannot find permit resource gate");
            var rawPermit = (ServerRequestPermit)ownerField.GetValue(permitA)!;
            var resourceGate = (Lock)gateField.GetValue(rawPermit)!;
            var lockHeldDuringDecodeDispose = false;
            rawPermit.BeforeDisposeDetachedDecodePermitForTests = () =>
            {
                lockHeldDuringDecodeDispose = resourceGate.IsHeldByCurrentThread;
                enteredDetach.Set();
                if (!allowFinishDetach.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Decode dispose barrier timed out instead of being released.");
            };

            releaseTask = Task.Run(() => permitA.ReleaseDecodeResources());
            Ensure(enteredDetach.Wait(TimeSpan.FromSeconds(5)),
                "ReleaseDecodeResources must reach decode permit dispose point");
            Ensure(lockHeldDuringDecodeDispose,
                "_resourceGate must be held by ReleaseDecodeResources while disposing the embedded ServerDecodePermit");

            using var disposeStarting = new ManualResetEventSlim();
            var disposeFinished = 0;
            disposeTask = Task.Run(() =>
            {
                disposeStarting.Set();
                permitA.Dispose();
                Volatile.Write(ref disposeFinished, 1);
            });

            Ensure(disposeStarting.Wait(TimeSpan.FromSeconds(5)),
                "concurrent Dispose thread must reach the Dispose call boundary");
            // Wait briefly for the Dispose thread to attempt entering _resourceGate;
            // it must remain blocked because ReleaseDecodeResources holds _resourceGate.
            await Task.Delay(50);
            Ensure(Volatile.Read(ref disposeFinished) == 0 && !disposeTask.IsCompleted,
                "concurrent Dispose must not return or recycle permit while ReleaseDecodeResources is still disposing embedded decode permit");
            Ensure(server.ActiveCallCountForDiagnostics == 1,
                "Generation A must retain capacity until decode permit disposal completes");

            allowFinishDetach.Set();
            await Task.WhenAll(releaseTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
            rawPermit.BeforeDisposeDetachedDecodePermitForTests = null;

            Ensure(server.ActiveCallCountForDiagnostics == 0 &&
                   server.ActiveDecodeCountForDiagnostics == 0 &&
                   server.RetainedCompressedBytesForDiagnostics == 0 &&
                   server.DecodedBytesInFlightForDiagnostics == 0,
                "all Generation A resources must be released cleanly");

            // Generation B must reuse the pooled permit and embedded ServerDecodePermit cleanly.
            var resultB = admission.TryReserveDispatchCall(
                connection, mayDecode: true, reusePlainPermit: true, out var permitB);
            Ensure(resultB == ServerCallAdmissionResult.Acquired &&
                   ReferenceEquals(ownerField.GetValue(permitB), rawPermit),
                "Generation B should reuse the pooled permit");
            Ensure(permitB.TryAcquireDecodePermit(48, out var decodeB) &&
                   ReferenceEquals(decodeB, decodeA),
                "Generation B should reuse the embedded ServerDecodePermit");
            Ensure(decodeB!.TryReserveDecodedBytes(192), "Generation B decoded bytes reserved");
            decodeB.CompleteDecode();
            permitB.Activate();
            permitB.Dispose();

            Ensure(server.ActiveCallCountForDiagnostics == 0 &&
                   server.ActiveDecodeCountForDiagnostics == 0 &&
                   server.RetainedCompressedBytesForDiagnostics == 0 &&
                   server.DecodedBytesInFlightForDiagnostics == 0,
                "all Generation B resources must return to zero");
        }
        finally
        {
            allowFinishDetach.Set();
            try
            {
                try
                {
                    if (releaseTask is not null)
                        await releaseTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally
                {
                    if (disposeTask is not null)
                        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                SetServerState(server, 3);
                await connection.CloseAsync();
                await connection.ServiceCleanupTask;
            }
        }
    }

    [Test]
    public void TryConsumeCompletedDispatchShouldConsumePooledCompletedSourceOnce()
    {
        var completedSource = new CountingVoidValueTaskSource();
        completedSource.SetResult();
        Ensure(SharpLinkServer.TryConsumeCompletedDispatch(completedSource.AsValueTask()),
            "completed pooled ValueTask must be consumed synchronously");
        Ensure(completedSource.GetResultCount == 1,
            "completed pooled ValueTask must invoke GetResult exactly once");

        Ensure(SharpLinkServer.TryConsumeCompletedDispatch(ValueTask.CompletedTask),
            "default completed ValueTask must return true");

        var pendingSource = new CountingVoidValueTaskSource();
        Ensure(!SharpLinkServer.TryConsumeCompletedDispatch(pendingSource.AsValueTask()),
            "pending ValueTask must return false so caller awaits it");
        Ensure(pendingSource.GetResultCount == 0,
            "pending ValueTask must not invoke GetResult");

        var faultedSource = new CountingVoidValueTaskSource();
        faultedSource.SetException(new InvalidOperationException("dispatch failed"));
        Ensure(!SharpLinkServer.TryConsumeCompletedDispatch(faultedSource.AsValueTask()),
            "faulted ValueTask must return false so caller awaits and observes the exception");
        Ensure(faultedSource.GetResultCount == 0,
            "faulted ValueTask must not be consumed by TryConsumeCompletedDispatch");
        try
        {
            faultedSource.AsValueTask().GetAwaiter().GetResult();
            throw new Exception("expected faulted dispatch exception");
        }
        catch (InvalidOperationException)
        {
        }
        Ensure(faultedSource.GetResultCount == 1, "awaiting faulted source must consume it once");
    }

    private sealed class CountingVoidValueTaskSource : System.Threading.Tasks.Sources.IValueTaskSource
    {
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<bool> _core;
        private int _getResultCount;

        internal int GetResultCount => Volatile.Read(ref _getResultCount);
        internal void SetResult() => _core.SetResult(true);
        internal void SetException(Exception error) => _core.SetException(error);
        internal ValueTask AsValueTask() => new(this, _core.Version);

        public void GetResult(short token)
        {
            Interlocked.Increment(ref _getResultCount);
            _ = _core.GetResult(token);
        }

        public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token)
            => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    private static SharpLinkServer CreateDispatchPermitServer(int capacity = 2)
        => (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = capacity;
                options.FlowControl.MaxConcurrentCallsPerServer = capacity;
            })
            .UseTransport(new IdleListener())
            .Build();

    private static (ServerConnectionState Connection, ServerCallAdmission Admission) CreateDispatchPermitConnection(
        SharpLinkServer server,
        RpcSession session,
        int capacity = 2)
    {
        var admissionField = typeof(SharpLinkServer).GetField(
            "_callAdmission", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("cannot find server call admission owner");
        var admission = (ServerCallAdmission)admissionField.GetValue(server)!;
        var connection = new ServerConnectionState(
            session,
            new RpcSessionGeneratedServerBridge(session),
            new StripedLongMap<ServerCallCancellationState>(),
            CancellationToken.None,
            TimeProvider.System,
            maxConcurrentCalls: capacity,
            plainRequestPermitAdmission: admission);
        Ensure(connection.MarkReady(null), "connection ready");
        SetServerState(server, 2);
        return (connection, admission);
    }

    private static ServerDispatchPermit ReservePlainDispatch(
        ServerCallAdmission admission,
        ServerConnectionState connection)
    {
        var result = admission.TryReserveDispatchCall(connection, false, true, out var permit);
        Ensure(result == ServerCallAdmissionResult.Acquired, "plain dispatch permit acquired");
        return permit;
    }

    private static bool UsesPlainSlot(ServerDispatchPermit permit)
    {
        var generationField = typeof(ServerDispatchPermit).GetField(
            "_generation", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("cannot find dispatch permit generation");
        return (long)generationField.GetValue(permit)! != 0;
    }

    private static RpcSession CreateSession(string id)
    {
        var input = new Pipe();
        var output = new Pipe();
        return RpcSessionTestFixture.CreateSessionOverTestTransport(
            id,
            input.Reader,
            output.Writer,
            RpcSessionTestFixture.ServerOptions());
    }

    private static ServerConnectionState CreateConnection(RpcSession session)
        => new(
            session,
            new RpcSessionGeneratedServerBridge(session),
            new StripedLongMap<ServerCallCancellationState>(),
            CancellationToken.None,
            TimeProvider.System,
            maxConcurrentCalls: 1);

    private static void SetServerState(SharpLinkServer server, int state)
    {
        var field = typeof(SharpLinkServer).GetField(
            "_state",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("cannot find server lifecycle state");
        field.SetValue(server, state);
    }

    private static void InvokeTrySignalCallsDrained(SharpLinkServer server)
    {
        var method = typeof(SharpLinkServer).GetMethod(
            "TrySignalCallsDrained",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("cannot find call-drain signal path");
        method.Invoke(server, [null]);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class IdleListener : IServerTransportListener
    {
        public EndPoint? LocalEndPoint => null;

        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ITransportConnection>(new OperationCanceledException(cancellationToken));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
