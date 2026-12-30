namespace SharpLink.Client;

// A reverse endpoint gets its own runtime, but uses the local endpoint's build-time
// manifests and caller-owned logging factory for every physical connection.
internal sealed class PeerEndpointPlan<TOptions>(
    TOptions options, IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests, ILoggerFactory loggerFactory)
{
    internal TOptions Options { get; } = options;
    internal FixedGeneratedManifestSource Manifests { get; } = new(manifests);
    internal ILoggerFactory LoggerFactory { get; } = loggerFactory;
}

// The Server package supplies the generated service host. Outbound-only applications
// never load a server assembly or construct a listener, admission controller or registry.
internal interface IClientPeerHost
{
    bool HasServices { get; }
    bool PropagateDeadlines { get; }
    ContractBind[] Describe(ISharpLinkClient client);
    Task ServeAsync(ReversePeerTransport transport, FixedGeneratedManifestSource manifests,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken);
}

public sealed partial class SharpLinkClientBuilder
{
    private IClientPeerHost? _peerHost;

    internal void ConfigurePeerHost<THost>(Action<THost> configure)
        where THost : class, IClientPeerHost, new()
        => Configure(() => configure((THost)(_peerHost ??= new THost())));
}

internal sealed partial class SharpLinkClient
{
    private int _retiringPeers;

    internal PeerEndpointPlan<IClientPeerHost>? PeerHostPlan { get; set; }
    internal IClientPeerHost? PeerHost => PeerHostPlan?.Options;
    internal PeerDeadlinePropagation? PeerDeadlines;
    internal PeerTransportRole? TelemetryTransportRole { get; set; }

    private void StartPeerHost(RpcSession session)
    {
        if (PeerHostPlan is { } plan && session.OpenReverseTransport() is { } reverse)
        {
            if (plan.Options.PropagateDeadlines)
                session.PeerDeadlines = LazyInitializer.EnsureInitialized(
                    ref PeerDeadlines, static () => new PeerDeadlinePropagation());
            TrackFrameworkTask(RunPeerHostAsync(plan, reverse), "ReversePeerServer");
        }
    }

    // A listener's reverse client owns one pinned connection. GoAway seals it
    // synchronously but keeps it in the snapshot for DrainPeerCallsAsync.
    internal ClientConnectionState ReversePeerState
        => Volatile.Read(ref _readyConnections) is [var connection] ? connection.State : ClientConnectionState.Closed;

    internal async Task DrainPeerCallsAsync(CancellationToken ct)
    {
        foreach (var connection in Volatile.Read(ref _readyConnections))
        {
            connection.MarkDraining();
            await DrainOutboundAsync(connection, ct).ConfigureAwait(false);
        }
    }

    private static async Task DrainOutboundAsync(ClientConnection connection, CancellationToken ct)
    {
        while (connection.CallAdmissionReservationCount != 0 || connection.ActiveCallCount != 0)
            await Task.Delay(1, ct).ConfigureAwait(false);
        await connection.Session.FlushSendQueueAsync(ct).ConfigureAwait(false);
    }

    private async Task DrainBeforeStopAsync(TimeSpan timeout)
    {
        using var grace = new CancellationTokenSource(timeout, _runtimeContext.TimeProvider);
        ClientConnection[] connections;
        if (_cluster is not null)
            connections = _cluster.CaptureOwnedConnections();
        else
        {
            lock (_poolGate)
                connections = [.. _connections];
        }

        // Seal every route before sending the first GoAway. This includes retiring
        // generations with pending calls that no longer appear in the ready snapshot.
        foreach (var connection in connections)
            connection.MarkDraining();
        await Task.WhenAll(connections.Select(connection =>
            DrainConnectionAsync(connection, grace.Token))).ConfigureAwait(false);

        // A topology cut can already have detached a socket with no forward
        // calls but live reverse work. Its cleanup owns the GoAway exchange.
        // Do not cancel that owner until its fence or our shared deadline.
        try
        {
            while (Volatile.Read(ref _retiringPeers) != 0)
                await Task.Delay(1, grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (grace.IsCancellationRequested) { }
    }

    private static async Task DrainConnectionAsync(ClientConnection connection, CancellationToken grace)
    {
        var session = connection.Session;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(grace, session.LifetimeToken);
        try
        {
            // Send the reverse GoAway even if a forward stream is still waiting for
            // its final frame. Legacy sessions have only the outbound fence.
            var inbound = session.PeerTransport?.DrainAsync(stop.Token) ?? Task.CompletedTask;
            await Task.WhenAll(inbound, DrainOutboundAsync(connection, stop.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is SharpLinkException or IOException or SocketException or ObjectDisposedException)
        {
            // A broken transport cannot deliver any further replies. The ordinary
            // stop path still owns failing pending calls and disposing the session.
        }
    }

    private static async Task RunPeerHostAsync(PeerEndpointPlan<IClientPeerHost> plan, ReversePeerTransport reverse)
    {
        // Service construction and application code must run off the handshake reader.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var session = reverse.Physical;
        try
        {
            await plan.Options.ServeAsync(reverse, plan.Manifests, plan.LoggerFactory, session.LifetimeToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (session.LifetimeToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            session.NotifyDisconnected(error);
            throw;
        }
        finally
        {
            await reverse.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal async ValueTask<ReadOnlyMemory<byte>> InvokePeerRouteAsync(
        RpcRouteId route, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (!route.IsValid)
            throw new ArgumentException("Invalid route handle.", nameof(route));
        ct.ThrowIfCancellationRequested();
        var source = ClientCallLifetimeSource.None;
        var deadline = PeerDeadlines is null
            ? _hasRequestTimeout ? RpcDeadline.Create(_requestTimeoutValue, _runtimeContext.TimeProvider) : default
            : ResolveCallControl(null, true, false, null, ref source, allocateSharedLogicalCall: false).Deadline;
        var connection = FixedPool.ReservePeer();

        RpcRequestOperation<ReadOnlyMemory<byte>> operation;
        long id;
        try
        {
            operation = connection.PendingCalls.Rent(PeerBytes.Instance, PendingCallKind.Unary, deadline,
                ct, out id, hasResponsePayload: true);
        }
        catch
        {
            connection.ReleaseCallAdmissionReservation();
            throw;
        }
        try
        {
            var session = connection.Session;
            IRpcByteBufferWriter? writer = session.RentFrameWriter();
            try
            {
                var flags = ProtocolV2FrameFlags.HasReturn | ProtocolV2FrameFlags.Cancellable;
                if (deadline.HasValue)
                    flags |= ProtocolV2FrameFlags.HasTimeBudget;
                using (writer.BeginPacketScope(ProtocolV2FrameType.Request, flags, unchecked((ulong)id)))
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(writer.GetSpan(sizeof(ulong)), route.RawValue);
                    writer.Advance(sizeof(ulong));
                    if (deadline.HasValue)
                    {
                        BinaryPrimitives.WriteInt64LittleEndian(writer.GetSpan(sizeof(long)),
                            deadline.GetRemaining(_runtimeContext.TimeProvider).Ticks);
                        writer.Advance(sizeof(long));
                    }
                    writer.Write(payload.Span);
                }
                var frame = writer;
                writer = null;
                var prepared = session.PrepareOutboundFrame(frame, ct);
                if (!connection.PendingCalls.TryPublishRequest(id, session, prepared, false, ct, null,
                        out _, out var rejection))
                {
                    if (rejection is not null)
                        throw rejection;
                    _runtimeContext.Buffers.Return(prepared);
                }
            }
            finally
            {
                if (writer is not null)
                    _runtimeContext.Buffers.Return(writer);
            }
        }
        catch (Exception error)
        {
            connection.PendingCalls.TryComplete(id, PendingCallCompletionReason.SendFailure, error);
        }
        return await operation.AsValueTask().ConfigureAwait(false);
    }

    private sealed class PeerBytes : IRpcCodec<ReadOnlyMemory<byte>>
    {
        internal static PeerBytes Instance { get; } = new();
        public void Serialize(in ReadOnlyMemory<byte> value, IBufferWriter<byte> buffer) => buffer.Write(value.Span);
        public ReadOnlyMemory<byte> Deserialize(in ReadOnlySequence<byte> buffer) => buffer.ToArray();
    }
}
