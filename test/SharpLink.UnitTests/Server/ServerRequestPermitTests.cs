using System.IO.Pipelines;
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
        await using var server = CreateDispatchPermitServer();
        await using var session = CreateSession("plain-dispatch-slot");
        var (connection, admission) = CreateDispatchPermitConnection(server, session);
        try
        {
            var first = ReservePlainDispatch(admission, connection);
            Ensure(UsesPlainSlot(first) && first.IsReserved, "first call must use the reusable slot");
            first.Activate();

            var fallback = ReservePlainDispatch(admission, connection);
            Ensure(!UsesPlainSlot(fallback) && fallback.IsReserved, "a busy slot uses the original heap permit");
            fallback.Activate();
            var rejection = admission.TryReserveDispatchCall(connection, false, true, out _);
            Ensure(rejection == ServerCallAdmissionResult.PerConnectionCapacityExhausted,
                "slot fallback must not add or replace capacity semantics");
            Ensure(server.ActiveCallCountForDiagnostics == 2 && connection.ActiveCalls == 2, "both permits counted");

            first.Dispose();
            var next = ReservePlainDispatch(admission, connection);
            Ensure(UsesPlainSlot(next) && next.IsReserved, "released slot must be usable again");
            Ensure(!first.IsReserved && !first.IsActive, "old alias observes only its own generation");
            first.ReleaseDecodeResources();
            first.Dispose();
            try
            {
                first.Activate();
                throw new Exception("stale activation must fail");
            }
            catch (ObjectDisposedException) { }

            Ensure(next.IsReserved && connection.ActiveCalls == 2, "old alias must not mutate the next generation");
            Ensure(!next.TryAcquireDecodePermit(0, out var decodePermit) && decodePermit is null,
                "reusable plain slot must never acquire decode resources");
            next.Activate();
            fallback.Dispose();
            fallback.Dispose();
            next.Dispose();
            next.Dispose();
            Ensure(server.ActiveCallCountForDiagnostics == 0 && connection.ActiveCalls == 0,
                "both the slot and heap fallback release exactly once");
        }
        finally
        {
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
            var fallback = ReservePlainDispatch(admission, connection);
            Ensure(!UsesPlainSlot(fallback), "the pending owner cannot be reused");
            fallback.Dispose();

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

    private static SharpLinkServer CreateDispatchPermitServer()
        => (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseGeneratedManifestSource(FixedGeneratedManifestSource.Empty)
            .DisableAutomaticServiceRegistration()
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 2;
                options.FlowControl.MaxConcurrentCallsPerServer = 2;
            })
            .UseTransport(new IdleListener())
            .Build();

    private static (ServerConnectionState Connection, ServerCallAdmission Admission) CreateDispatchPermitConnection(
        SharpLinkServer server,
        RpcSession session)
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
            maxConcurrentCalls: 2,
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
