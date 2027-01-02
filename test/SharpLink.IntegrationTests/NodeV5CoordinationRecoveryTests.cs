using System.Buffers;
using System.IO.Pipelines;
using System.Threading.Channels;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // RecoveryWire.DisposeAsync completes the listener's accept queue. Only
    // the listener owns it. Stopping a dialer must leave the peer running.
    private sealed class RecoveryDialer(RecoveryWire wire) : IClientTransportFactory
    {
        internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => wire.ConnectAsync(cancellationToken);

        internal async Task CheckDisconnectAsync(SharpLinkNode client, PeerSession outgoing,
            SharpLinkNode server, PeerSession incoming, CancellationToken ct, bool stopped = true)
        {
            // Zero grace can return before the dialer is released. GoAway
            // closes the pair of sessions but retains both endpoints.
            if (stopped) await Disposed.Task.WaitAsync(ct);
            await Task.WhenAll(outgoing.Completion, incoming.Completion).WaitAsync(ct);
            Check(Disposed.Task.IsCompleted == stopped && client.Fault == null &&
                client.State == (stopped ? NodeState.Stopped : NodeState.Running) && client.RegisteredSessionCount == 0,
                "The dialer did not distinguish session drain from node stop.");
            Check(wire.Accepting && server is { State: NodeState.Running, Fault: null, RegisteredSessionCount: 0 },
                "Disconnecting the dialer stopped the listener or retained the closed session.");
        }

        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return default;
        }
    }

    // Connect two real sessions. Drop a complete outbound control before
    // the other end can observe any of it, without editing node state.
    private sealed class RecoveryWire : IServerTransportListener
    {
        private readonly Channel<ITransportConnection> _waiting = Channel.CreateUnbounded<ITransportConnection>();
        internal bool Accepting => !_waiting.Reader.Completion.IsCompleted;
        internal readonly Channel<PeerSession> Accepted = Channel.CreateUnbounded<PeerSession>();
        internal int DropOperation, Checks, Dropped;
        internal byte Initiator;
        internal byte[]? Challenge;
        internal TaskCompletionSource? CommitInTransit;
        internal Func<byte, PipeWriter, ReadOnlyMemory<byte>, CancellationToken, ValueTask<FlushResult>>? WriteBatch;
        public EndPoint? LocalEndPoint => null;

        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => _waiting.Reader.ReadAsync(cancellationToken);

        internal ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var toListener = new Pipe();
            var toDialer = new Pipe();
            if (!_waiting.Writer.TryWrite(new End(this, toListener, toDialer, 1)))
                throw new IOException("Listener closed.");
            return new(new End(this, toDialer, toListener, 0));
        }

        public ValueTask DisposeAsync()
        {
            _waiting.Writer.TryComplete();
            return default;
        }

        private sealed class End(RecoveryWire wire, Pipe input, Pipe output, byte direction) : ITransportConnection
        {
            public string Id { get; } = Guid.NewGuid().ToString("N");
            public PipeReader Input => input.Reader;
            public PipeWriter Output { get; } = new CutWriter(wire, output.Writer, direction);
            public EndPoint? LocalEndPoint => null;
            public EndPoint? RemoteEndPoint => null;
            public async ValueTask DisposeAsync()
            {
                await Output.CompleteAsync();
                await Input.CompleteAsync();
            }
        }

        private sealed class CutWriter(RecoveryWire wire, PipeWriter output, byte direction) : PipeWriter
        {
            private ArrayBufferWriter<byte> _batch = new();
            public override Memory<byte> GetMemory(int sizeHint = 0) => _batch.GetMemory(sizeHint);
            public override Span<byte> GetSpan(int sizeHint = 0) => _batch.GetSpan(sizeHint);
            public override void Advance(int bytes) => _batch.Advance(bytes);
            public override void CancelPendingFlush() => output.CancelPendingFlush();
            public override void Complete(Exception? exception = null) => output.Complete(exception);
            public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
            {
                var sent = _batch;
                _batch = new();
                if (wire.WriteBatch is { } write) return write(direction, output, sent.WrittenMemory, cancellationToken);
                var bytes = sent.WrittenSpan;
                while (!bytes.IsEmpty)
                {
                    int size = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
                    if (bytes[1] == 16 && bytes[2] == wire.Initiator && direction == wire.Initiator)
                    {
                        int op = BinaryPrimitives.ReadUInt16LittleEndian(bytes[16..]);
                        if (op == 13)
                        {
                            Check(BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]) == 0, "Recovery used an active transaction.");
                            wire.Challenge = bytes.Slice(16, size).ToArray();
                            Interlocked.Increment(ref wire.Checks);
                        }
                        if (op is 10 or 11 or 12 && Interlocked.CompareExchange(ref wire.DropOperation, 0, op) == op)
                        {
                            Interlocked.Increment(ref wire.Dropped);
                            if (op == 11 && wire.CommitInTransit is { } inTransit)
                            {
                                // Accept the batch locally but leave its commit in transit.
                                // The peer sees the preceding frames and an open connection.
                                var prefix = sent.WrittenCount - bytes.Length;
                                inTransit.SetResult();
                                return prefix == 0 ? new(new FlushResult(false, false)) :
                                    output.WriteAsync(sent.WrittenMemory[..prefix], cancellationToken);
                            }
                            return ValueTask.FromException<FlushResult>(new IOException("Lost the control before delivery."));
                        }
                    }
                    bytes = bytes[(16 + size)..];
                }
                return output.WriteAsync(sent.WrittenMemory, cancellationToken);
            }
        }
    }

    [Test]
    [Arguments(false, 10, true)]
    [Arguments(true, 10, true)]
    [Arguments(false, 11, true)]
    [Arguments(true, 11, true)]
    [Arguments(false, 12, true)]
    [Arguments(true, 12, true)]
    [Arguments(false, 11, false)]
    [Arguments(true, 11, false)]
    public Task ReconnectChecksBothPublicationInventoriesAfterInterruptedPromotion(bool reverse, int drop, bool required)
        => CheckInterruptedPromotionAsync(reverse, drop, required, null);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task CoordinatedTimeoutAfterLocalPublicationKeepsTheReceiptAndOldStream(bool reverse)
        => CheckInterruptedPromotionAsync(reverse, 11, true, new ManualTimeProvider());

    private static async Task CheckInterruptedPromotionAsync(bool reverse, int drop, bool required, ManualTimeProvider? clock)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var wire = new RecoveryWire { Initiator = (byte)(reverse ? 1 : 0) };
        string tenant = "shop";
        var verifier = SharpLinkAuthenticator.CreateServer((_, _) => ValueTask.FromResult(
            SharpLinkAuthenticationResult.Authenticate(new SharpLinkAuthenticationContext(required ? "principal" : null,
                Volatile.Read(ref tenant), ["deploy"]))));
        var serverBuilder = SharpLinkNode.CreateBuilder()
            .Listen("api", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .Authenticate("api", verifier)
            .OnPeerConnected(peer => { wire.Accepted.Writer.TryWrite(peer); return default; });
        var clientBuilder = SharpLinkNode.CreateBuilder().Dial("hub", () => new RecoveryDialer(wire))
            .Authenticate("hub", verifier);
        var timeout = TimeSpan.FromSeconds(2);
        if (clock != null)
            (reverse ? serverBuilder : clientBuilder).ConfigureRuntime(b => b.UseTimeProvider(clock))
                .UseLimits(new NodeLimits { HandshakeTimeout = timeout });
        if (required)
        {
            serverBuilder.RequireContract<INodeV5Counter>("api");
            clientBuilder.RequireContract<INodeV5Counter>("hub");
        }
        int approvals = 0;
        RpcRollout? approved = null;
        (reverse ? clientBuilder : serverBuilder).AllowCoordinatedPromotion(reverse ? "hub" : "api", (_, _, _) =>
        {
            Interlocked.Increment(ref approvals);
            return ValueTask.FromResult(approved);
        });
        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("api"), ct);
        await using var callback = await client.CreateServiceAsync<INodeV5Counter>(new Counter(2), Expose.On("hub"), ct);
        var staged = await service.StageServiceAsync(new Counter(11), cancellationToken: ct);
        var back = await callback.StageServiceAsync(new Counter(22), cancellationToken: ct);
        var local = reverse ? staged : back;
        approved = reverse ? back : staged;
        var contract = service.LastChange.AffectedContracts.Single();
        var before = service.GetPrimaryGeneration(contract);
        var prior = callback.GetPrimaryGeneration(contract);
        var target = staged.GetCandidateGeneration(contract);
        var returnTarget = back.GetCandidateGeneration(contract);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var outgoing = await client.OpenSessionAsync("hub", ct);
        await using var incoming = await wire.Accepted.Reader.ReadAsync(ct);
        var session = reverse ? incoming : outgoing;
        await using var sibling = clock == null ? null : await client.OpenSessionAsync("hub", ct);
        await using var acceptedSibling = sibling == null ? null : await wire.Accepted.Reader.ReadAsync(ct);
        var source = reverse ? sibling : acceptedSibling;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<int> Inputs([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return 10;
            await release.Task.WaitAsync(token);
            yield return 20;
        }
        await using var stream = source?.GetProxy<INodeV5Counter>().Map(Inputs(ct), ct).GetAsyncEnumerator(ct);
        if (stream != null)
        {
            Check(await stream.MoveNextAsync() && stream.Current == (reverse ? 11 : 12), "Wrong pre-commit generation.");
            wire.CommitInTransit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        wire.DropOperation = drop;
        byte[]? expectedChallenge = null;
        if (drop == 10)
        {
            await ExpectAsync<Exception>(() => session.PromoteTogetherAsync(local, ct).AsTask(),
                e => !ct.IsCancellationRequested && e is SharpLinkException or IOException);
            Check(service.GetPrimaryGeneration(contract) == before && callback.GetPrimaryGeneration(contract) == prior,
                "A disconnect before approval changed one of the primaries.");
        }
        else
        {
            var promotion = session.PromoteTogetherAsync(local, ct).AsTask();
            if (clock != null)
            {
                await wire.CommitInTransit!.Task.WaitAsync(ct);
                clock.Advance(timeout - TimeSpan.FromTicks(1));
                Check(!promotion.IsCompleted && incoming.IsActive && outgoing.IsActive,
                    "The session closed before its deadline.");
                clock.Advance(TimeSpan.FromTicks(1));
            }
            var result = await promotion.WaitAsync(ct);
            Check(!result.PeerReady && result.RecoveryError != null && result.OperationId == result.Remote.OperationId &&
                result.Local.RegistrationId == (reverse ? service : callback).RegistrationId &&
                result.Remote.RegistrationId == (reverse ? callback : service).RegistrationId,
                "The receipt lost the distinction between local commit and peer readiness.");
            if (stream != null)
            {
                var owner = reverse ? server : client;
                Check(result.RecoveryError == SharpLinkErrorCode.DeadlineExceeded &&
                    ReferenceEquals(owner.GetChange(result.Local.OperationId), result.Local) &&
                    !result.Local.Retirement.ReferencesReleased && source!.IsActive,
                    "A timed-out control lost the commit or retired a sibling stream.");
                release.SetResult();
                Check(await stream.MoveNextAsync() && stream.Current == (reverse ? 21 : 22) && !await stream.MoveNextAsync(),
                    "The old stream changed generations after the coordinator timed out.");
            }
            await result.Local.Retirement.WaitAsync(ct);
            var expectedRemote = reverse ? returnTarget : target;
            expectedChallenge =
            [
                13, 0, .. I32(76), .. result.OperationId.ToByteArray(), .. expectedRemote.PublisherEpoch.ToByteArray(),
                .. expectedRemote.RegistrationId.ToByteArray(), .. I64(result.Remote.Revision + 1), .. I32(1),
                .. I64(contract), .. I64(expectedRemote.Generation)
            ];
            Check(service.GetPrimaryGeneration(contract) == (reverse || drop == 12 ? target : before) &&
                callback.GetPrimaryGeneration(contract) == (!reverse || drop == 12 ? returnTarget : prior),
                "A disconnect replayed or rolled back a committed promotion.");
        }
        await Task.WhenAll(outgoing.Completion, incoming.Completion).WaitAsync(ct);
        if (sibling != null)
        {
            await sibling.DisposeAsync();
            await acceptedSibling!.Completion.WaitAsync(ct);
        }
        Check(wire.Dropped == 1, "The selected break point was not reached.");
        if (drop == 11)
        {
            // A different tenant on this same endpoint must neither receive
            // this operation's proof nor consume the recovery requirement.
            Volatile.Write(ref tenant, "independent");
            await using (var unrelated = await client.OpenSessionAsync("hub", ct))
            await using (var otherTenant = await wire.Accepted.Reader.ReadAsync(ct))
                Check(wire.Checks == 0 && otherTenant.IsActive && unrelated.IsActive, "Recovery crossed a tenant boundary.");
            Volatile.Write(ref tenant, "shop");

            // Both generations have exactly the same method signatures. A
            // successful Bind alone cannot establish the publication identity.
            await ExpectAsync<Exception>(() => client.OpenSessionAsync("hub", ct),
                e => !ct.IsCancellationRequested && e is SharpLinkException or IOException);
            Check(wire.Checks == 1 && !wire.Accepted.Reader.TryPeek(out _) &&
                client.RegisteredSessionCount == 0 && server.RegisteredSessionCount == 0,
                "A mismatched generation became ready on reconnect.");
            var committed = await approved.PromoteAsync(cancellationToken: ct);
            await committed.Retirement.WaitAsync(ct);
        }

        await using var next = await client.OpenSessionAsync("hub", ct);
        await using var other = await wire.Accepted.Reader.ReadAsync(ct);
        Check(expectedChallenge == null ? wire.Challenge == null : wire.Challenge.AsSpan().SequenceEqual(expectedChallenge),
            "The recovery proof did not name the approved remote registration and generation.");
        Check(wire.Checks == (drop == 10 ? 0 : drop == 11 ? 2 : 1) && approvals == (drop == 10 ? 0 : 1),
            "Recovery skipped inventory validation or replayed the approval.");
        Check(await next.GetProxy<INodeV5Counter>().Add(0, ct) == (drop == 10 ? 1 : 11) &&
            await other.GetProxy<INodeV5Counter>().Add(0, ct) == (drop == 10 ? 2 : 22),
            "The two directions disagree about the committed inventory.");

        var checks = wire.Checks;
        await using var ordinary = await client.OpenSessionAsync("hub", ct);
        await using var accepted = await wire.Accepted.Reader.ReadAsync(ct);
        Check(wire.Checks == checks && ordinary.IsActive && accepted.IsActive,
            "A resolved recovery requirement leaked into an unrelated handshake.");
    }
}
