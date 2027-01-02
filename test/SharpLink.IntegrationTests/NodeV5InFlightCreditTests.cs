using System.IO.Pipelines;
using System.Text.Json;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static TaskCompletionSource CreditSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Hold the real listener writer inside FlushAsync. In both orders the reader
    // has already charged the grant, but its physical receipt is still pending.
    private sealed class LastCreditGate(bool delivered)
    {
        internal readonly TaskCompletionSource Held = CreditSignal(), Resume = CreditSignal(), Replied = CreditSignal();
        private readonly List<(PeerOp Kind, int Slot, long Id)>[] _frames = [[], []];
        private int _grants;
        private SharpLinkErrorCode _status;

        internal async ValueTask<FlushResult> WriteAsync(byte direction, PipeWriter output, ReadOnlyMemory<byte> batch,
            CancellationToken token)
        {
            bool hold = false, reply = false;
            for (var bytes = batch.Span; !bytes.IsEmpty;)
            {
                var kind = (PeerOp)bytes[1];
                int length = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
                if (kind is PeerOp.Request or PeerOp.Response or PeerOp.Cancel or PeerOp.Item or PeerOp.End or PeerOp.Credit)
                {
                    var id = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
                    int slot = kind is PeerOp.Item or PeerOp.End or PeerOp.Credit
                        ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[16..]) : -1;
                    _frames[direction].Add((kind, slot, id));
                    if (kind == PeerOp.Credit)
                    {
                        Check(length == 2, "A single-window call batched a grant.");
                        if (direction == 1 && slot == 2 && ++_grants == 3) hold = true;
                    }
                    if (kind == PeerOp.Response)
                    {
                        _status = (SharpLinkErrorCode)BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]);
                        reply = true;
                    }
                }
                bytes = bytes[(16 + length)..];
            }
            if (hold && !delivered) await PauseAsync(token);
            var result = await output.WriteAsync(batch, token);
            if (hold && delivered) await PauseAsync(token);
            if (reply) Replied.TrySetResult();
            return result;
        }

        private Task PauseAsync(CancellationToken token)
        {
            Held.SetResult();
            return Resume.Task.WaitAsync(token);
        }

        internal void CheckFrames()
        {
            var client = _frames[0];
            var server = _frames[1];
            Check(client.Concat(server).Select(f => f.Id).Distinct().Count() == 1, "Unexpected duplex request ID.");
            Check(client.Count == 9 && client.First().Kind == PeerOp.Request && client.Last().Kind == PeerOp.Cancel &&
                server.Count == 8 && server.Last().Kind == PeerOp.Response && _status == SharpLinkErrorCode.Cancelled,
                "Lost or repeated the call terminal.");
            Check(client.Where(f => f.Slot == 1).Select(f => f.Kind).SequenceEqual([PeerOp.Item, PeerOp.End]) &&
                client.Where(f => f.Slot == 2).Select(f => f.Kind).SequenceEqual([PeerOp.Item, PeerOp.Item]) &&
                server.Where(f => f.Slot == 0).Select(f => f.Kind).SequenceEqual([PeerOp.Item, PeerOp.Item]),
                "An item or End crossed the wrong terminal.");
            Check(server.Count(f => f is (PeerOp.Credit, 1, _)) == 2 && _grants == 3 &&
                client.Count(f => f is (PeerOp.Credit, 0, _)) == 3, "Unexpected credit count.");
        }
    }

    private sealed class CreditSlot<T>(IAsyncEnumerable<T> source, Task? release = null)
        : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        private IAsyncEnumerator<T>? _reader;
        private CancellationToken _token;
        private int _items, _ends, _cancelled, _disposals;
        internal readonly TaskCompletionSource<bool> Disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public T Current => _reader!.Current;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            Check(_reader == null, "A duplex slot was reopened.");
            _token = cancellationToken;
            _reader = source.GetAsyncEnumerator(cancellationToken);
            return this;
        }

        public async ValueTask<bool> MoveNextAsync()
        {
            try
            {
                bool moved = await _reader!.MoveNextAsync();
                if (moved) _items++;
                else _ends++;
                return moved;
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested)
            {
                _cancelled++;
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            await _reader!.DisposeAsync();
            Disposing.TrySetResult(_token.IsCancellationRequested);
            if (release != null) await release;
        }

        internal void Verify(int items, int ends, int cancelled) =>
            Check((_items, _ends, _cancelled, _disposals) == (items, ends, cancelled, 1),
                $"Unexpected duplex slot: {_items} items, {_ends} ends, {_cancelled} cancellations, {_disposals} disposals.");
    }

    private sealed class CreditEndpoint : INodeV5OutputLifecycle
    {
        private readonly SingleSlotEndpoint _service = new();
        internal CreditSlot<int> Left = null!, Right = null!, Output = null!;

        public IAsyncEnumerable<int> RangeAsync(int count, CancellationToken token) => throw new NotSupportedException();

        public IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, CancellationToken token)
        {
            _service.FirstStarted.SetResult();
            Left = new(left);
            Right = new(right);
            return Output = new(_service.JoinAsync(Left, Right, token));
        }
    }

    [Test]
    [Arguments("generated", false)]
    [Arguments("generated", true)]
    [Arguments("interpreted", false)]
    [Arguments("interpreted", true)]
    [Arguments("emit", false)]
    [Arguments("emit", true)]
    public async Task DuplexCancellationWhileLastInputCreditIsFlushing(string adapter, bool delivered)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var gate = new LastCreditGate(delivered);
        var wire = new RecoveryWire { WriteBatch = gate.WriteAsync };
        var limits = new NodeLimits { MaxPayloadBytes = 4096, ReceiveBytes = 4096 };
        var service = new CreditEndpoint();
        await using var server = SharpLinkNode.CreateBuilder()
            .Listen("in", _ => ValueTask.FromResult<IServerTransportListener>(wire))
            .AllowAnonymous("in").AllowDiscovery("in").UseLimits(limits).Build();
        await using var handle = await server.CreateServiceAsync<INodeV5OutputLifecycle>(service, Expose.On("in"), ct);
        await using var client = SharpLinkNode.CreateBuilder().Dial("out", () => new RecoveryDialer(wire))
            .AllowAnonymous("out").UseLimits(limits).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        await using var peer = await client.OpenSessionAsync("out", ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = stop.Token;
        if (adapter == "generated")
        {
            var proxy = peer.GetProxy<INodeV5OutputLifecycle>();
            await Replay<int, int>((a, b) => proxy.JoinAsync(a, b, token), n => n, n => n);
        }
        else
        {
            var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(INodeV5OutputLifecycle), ct);
            using var plan = adapter == "emit"
                ? view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider()) : view.CreatePlan();
            var join = plan.BindMethod("JoinAsync");
            Check(join.Backend == (adapter == "emit" ? DynamicBackend.Emit : DynamicBackend.Interpreted),
                "Unexpected dynamic backend.");
            if (adapter == "emit")
                await Replay<object?, object?>((a, b) => join.InvokeDuplexAsync(null, OutputInputs(a, b), token),
                    n => n, n => (int)n!);
            else
                await Replay<ReadOnlyMemory<byte>, byte[]>((a, b) => join.InvokeUtf8DuplexAsync(default, OutputInputs(a, b), token),
                    n => JsonSerializer.SerializeToUtf8Bytes(n), bytes => JsonSerializer.Deserialize<int>(bytes));
        }

        async Task Replay<T, R>(Func<IAsyncEnumerable<T>, IAsyncEnumerable<T>, IAsyncEnumerable<R>> join,
            Func<int, T> encode, Func<R, int> decode)
        {
            var second = CreditSignal();
            var pulled = CreditSignal();
            var release = CreditSignal();
            var left = new CreditSlot<T>(Left());
            var right = new CreditSlot<T>(Right(), release.Task.WaitAsync(ct));
            var output = new CreditSlot<R>(join(left, right));
            var remote = server.Peers.Sessions.Single();
            await using (var reader = output.GetAsyncEnumerator(token))
            {
                try
                {
                    Check(await reader.MoveNextAsync() && decode(reader.Current) == 42, "Lost the first output.");
                    await second.Task.WaitAsync(ct);
                    Check(!pulled.Task.IsCompleted, "The paused reader advanced the right slot twice.");
                    Check(await reader.MoveNextAsync() && decode(reader.Current) == 3, "Lost the second output.");
                    Check(!pulled.Task.IsCompleted && peer.ReservedStreamBytes == 0 && remote.ReservedStreamBytes == 0,
                        "The paused reader opened another window.");
                    var pending = reader.MoveNextAsync().AsTask();
                    await gate.Held.Task.WaitAsync(ct);
                    if (delivered) await pulled.Task.WaitAsync(ct);
                    Check(pulled.Task.IsCompleted == delivered && !pending.IsCompleted &&
                        peer.ReservedStreamBytes == 4096 && remote.ReservedStreamBytes == 4096, "Wrong pending grant.");
                    await stop.CancelAsync();
                    await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == token);
                    Check(await right.Disposing.Task.WaitAsync(ct) && await service.Output.Disposing.Task.WaitAsync(ct),
                        "Both peers must observe cancellation before the credit flush completes.");
                    Check(!gate.Replied.Task.IsCompleted && peer.ReservedStreamBytes == 0 && remote.ReservedStreamBytes == 0,
                        "Cancellation retained a grant or let the reply pass the writer.");
                    // Keep the upload registered while the late grant and trailer
                    // traverse the session reader. Discovery is a fresh round trip.
                    gate.Resume.SetResult();
                    await gate.Replied.Task.WaitAsync(ct);
                    Check((await peer.ListSchemasAsync(ct)).Count == 1 && Volatile.Read(ref PendingCalls(peer)) == 1,
                        "The session lost the outstanding upload or failed to process the late grant.");
                }
                finally
                {
                    gate.Resume.TrySetResult();
                    release.TrySetResult();
                }
            }
            while (Volatile.Read(ref PendingCalls(peer)) != 0 || server.AdmissionSnapshot.Active != 0 ||
                   server.AdmissionSnapshot.Queued != 0) await Task.Delay(1, ct);
            Check(peer.IsActive && remote.IsActive && peer.ReservedStreamBytes == 0 && remote.ReservedStreamBytes == 0 &&
                pulled.Task.IsCompleted == delivered, "A late grant restarted production or leaked a window.");
            gate.CheckFrames();
            left.Verify(1, 1, 0);
            right.Verify(2, 0, delivered ? 1 : 0);
            output.Verify(2, 0, 1);
            service.Left.Verify(1, 1, 0);
            service.Right.Verify(2, 0, 1);
            service.Output.Verify(2, 0, 1);

            async IAsyncEnumerable<T> Left()
            {
                await Task.CompletedTask;
                yield return encode(40);
            }

            async IAsyncEnumerable<T> Right([EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                yield return encode(2);
                second.SetResult();
                yield return encode(3);
                pulled.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pendingCalls")]
        static extern ref int PendingCalls(PeerSession session);
    }
}
