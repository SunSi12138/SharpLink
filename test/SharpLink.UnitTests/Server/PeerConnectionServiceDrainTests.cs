using Microsoft.Extensions.DependencyInjection;
using SharpLink.Server;
using System.IO.Pipelines;

namespace SharpLink.UnitTests.Server;

public partial class SharpLinkServerInvocationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PeerDispatchMayResolveItsConnectionServiceAfterDrainStarts(bool warm)
    {
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(new CancelThenRecoverStub(), new Pipe().Writer, 1024);
        var server = harness.Server;
        using var provider = new ServiceCollection().BuildServiceProvider();
        var activations = 0;
        var executions = 0;
        var stub = new SynchronouslyRespondingStub(() =>
        {
            Interlocked.Increment(ref executions);
            return ValueTask.CompletedTask;
        }, hasResponsePayload: false);
        await using var registration = ServiceRegistration.CreateConnection(
            typeof(object), stub, provider.GetRequiredService<IServiceScopeFactory>(),
            _ => { Interlocked.Increment(ref activations); return new object(); }, disposeService: false);

        var bridge = new DrainBeforeServiceLookup();
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "peer-service", new Pipe().Reader, output.Writer, RpcSessionTestFixture.ServerOptions());
        var connection = new ServerConnectionState(session, bridge, new StripedLongMap<ServerCallCancellationState>(),
            default, TimeProvider.System)
        { DispatchPeerCalls = true };
        Ensure(connection.MarkReady(null), "peer handshake");
        var dispatch = new PreparedServerDispatchFixture(server, connection, registration, methodId: 1);
        try
        {
            if (warm)
            {
                await using var existing = await registration.AcquireAsync(connection, isStream: false);
                Ensure(activations == 1, "warm service was not created");
            }
            // The bridge runs after ForceYielding, immediately before resolving
            // the connection service. It closes admission while the permit is live.
            bridge.OnEntry = () =>
            {
                Ensure(connection.ActiveCalls == 1 && server.ActiveCallCountForDiagnostics == 1,
                    "the physical permit must cover peer invocation");
                connection.MarkDraining();
            };
            await dispatch.Dispatch(1).WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(connection.LifecycleState == ServerConnectionLifecycleState.Draining &&
                   activations == 1 && executions == 1, "accepted peer call lost its connection service");
            Ensure(connection.ActiveCalls == 0 && server.ActiveCallCountForDiagnostics == 0,
                "peer invocation leaked a physical permit");
            await AssertLookupDeniedAsync(connection, registration, default);
        }
        finally
        {
            await connection.CloseAsync();
            await connection.ServiceCleanupTask;
            await output.Reader.CompleteAsync();
        }
    }

    [Test]
    [Arguments("heap")]
    [Arguments("inline")]
    [Arguments("pooled")]
    public async Task OnlyActivePermitsForThisConnectionCanResolveWhileDraining(string kind)
    {
        var output = new Pipe();
        await using var harness = new ServerDispatchHarness(new CancelThenRecoverStub(), output.Writer, 1024);
        var admission = new ServerCallAdmission(harness.Server, 4, 8);
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var registration = ServiceRegistration.CreateConnection(typeof(object),
            new SynchronouslyRespondingStub(), provider.GetRequiredService<IServiceScopeFactory>(),
            _ => new object(), disposeService: false);
        await using var session = RpcSessionTestFixture.CreateSessionOverTestTransport(
            "permit-owner", new Pipe().Reader, new Pipe().Writer, RpcSessionTestFixture.ServerOptions());
        var connection = new ServerConnectionState(session, new RpcSessionGeneratedServerBridge(session),
            new StripedLongMap<ServerCallCancellationState>(), default, TimeProvider.System,
            plainRequestPermitAdmission: admission);
        Ensure(connection.MarkReady(null), "permit owner ready");

        var stale = Rent(connection);
        stale.Activate();
        stale.Dispose();
        var active = Rent(connection);
        active.Activate();
        var reserved = Rent(connection);
        var foreign = Rent(harness.Connection);
        foreign.Activate();
        try
        {
            connection.MarkDraining();
            await AssertLookupDeniedAsync(connection, registration, default);
            await AssertLookupDeniedAsync(connection, registration, reserved);
            await AssertLookupDeniedAsync(connection, registration, stale);
            await AssertLookupDeniedAsync(connection, registration, foreign);
            await using var lease = await registration.AcquireAdmittedServiceAsync(
                connection, null, 1, default, requestOwner: active);
            await connection.CloseAsync();
            await AssertLookupDeniedAsync(connection, registration, active);
        }
        finally
        {
            foreign.Dispose();
            reserved.Dispose();
            active.Dispose();
            await connection.CloseAsync();
            await connection.ServiceCleanupTask;
            await output.Reader.CompleteAsync();
        }
        Ensure(admission.ActiveCallCount == 0 && connection.ActiveCalls == 0, "all permit kinds released");

        ServerDispatchPermit Rent(ServerConnectionState owner)
        {
            Ensure(admission.TryReserveDispatchCall(owner, kind == "pooled", kind == "inline", out var permit) ==
                   ServerCallAdmissionResult.Acquired, "reserve a real request permit");
            return permit;
        }
    }

    private static async Task AssertLookupDeniedAsync(ServerConnectionState connection,
        ServiceRegistration registration, ServerDispatchPermit permit)
    {
        try
        {
            await using var lease = await registration.AcquireAdmittedServiceAsync(
                connection, null, 1, default, requestOwner: permit);
        }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { return; }
        throw new InvalidOperationException("Service resolution accepted a caller without a matching active permit.");
    }

    private sealed class DrainBeforeServiceLookup : IRpcGeneratedServerBridge
    {
        internal Action? OnEntry;
        public void EnsureUserCodeEntry(long requestId, SharpLinkCallContextSnapshot? callContext = null)
            => Interlocked.Exchange(ref OnEntry, null)?.Invoke();

        public IAsyncEnumerable<T> CreateInboundStream<T>(long requestId, ushort streamId, IRpcCodec<T> codec,
            bool payloadNullable, CancellationToken cancellationToken, SharpLinkCallContextSnapshot? callContext = null)
            => throw new NotSupportedException();

        public ValueTask PumpOutboundStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> codec, RpcMethodDescriptor method, CancellationToken cancellationToken,
            SharpLinkCallContextSnapshot? callContext = null) => throw new NotSupportedException();
    }
}
