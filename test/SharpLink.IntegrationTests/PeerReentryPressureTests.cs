using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed class PeerReentryPressureTests
{
    private const int KiB = 1024;
    private const int Normal = 56 * KiB;
    private const int Queue = 64 * KiB;
    private const int Roots = 16;

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task CancelSurvivesOversizedRequestUntilPhysicalFlush(bool reverse)
        => HoldOversizedRequestAsync(reverse, returnCredit: false);

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public Task ConsumedCreditPrecedesAbandonmentWhileAnotherRequestIsOversized(bool reverse)
        => HoldOversizedRequestAsync(reverse, returnCredit: true);

    private static async Task HoldOversizedRequestAsync(bool reverse, bool returnCredit)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new Endpoint(100);
        var worker = new Endpoint(200);
        var target = reverse ? worker : hub;
        // Keep later periodic heartbeats out of this queue test. The guard uses wall time.
        var clock = new ManualTimeProvider();
        var listener = new Listener();
        await using var server = SharpLinkServerBuilder.Create().UseTransport(listener)
            .UseTimeProvider(clock).UseRuntime(SmallQueue).AddService<IPeerPressure>(hub)
            .OnPeerConnected(ready.CapturePeer).Build();
        await server.StartAsync(ct);
        var dialer = new Dialer(listener.LocalEndPoint!);
        await using var client = SharpLinkClientBuilder.Create().UseTransport(dialer)
            .UseTimeProvider(clock).UseRuntime(SmallQueue).DisableRequestTimeout()
            .AddService<IPeerPressure>(worker).Build();
        await client.ConnectAsync(ct);
        var peer = await ready.Task.WaitAsync(ct);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, ct);
        var direction = reverse ? pair.Reverse : pair.Forward;
        var proxy = reverse ? peer.GetProxy<IPeerPressure>() : client.GetProxy<IPeerPressure>();
        var wire = reverse ? listener.Wire : dialer.Wire;
        var gate = new Pause(blockRequest: true);
        // Either startup Ping can be in flight while both queues look empty. Wait for
        // both replies and their byte reservations before exercising an exclusive send.
        await Task.WhenAll(listener.Wire.InitialPong.Task, dialer.Wire.InitialPong.Task).WaitAsync(ct);
        await UntilAsync(() => pair.Forward.Clean && pair.Reverse.Clean, "idle peer", ct);
        // A is already streaming when B occupies the entire send budget.
        var credit = returnCredit ? proxy.CreditAsync(ct).GetAsyncEnumerator() : null;
        var first = credit?.MoveNextAsync().AsTask();
        if (first is not null)
        {
            await AwaitStartAsync(target.CreditReady.Task, first, ct);
            await UntilAsync(() => direction.Client.Session.QueuedSendBytes == 0 &&
                pair.Forward.Server.Session.QueuedSendBytes == 0, "first request flushed", ct);
        }
        wire.Arm(gate);
        try
        {
            using var stop = new CancellationTokenSource();
            await using (var reader = proxy.WaitAsync(new byte[20 * KiB], stop.Token).GetAsyncEnumerator())
            {
                var move = reader.MoveNextAsync().AsTask();
                await AwaitStartAsync(Task.WhenAll(gate.Entered.Task, target.Waiting.Task), move, ct);
                var session = direction.Client.Session;
                Require(session.RuntimeContext.FlowControl.MaxSendQueueBytes == 16 * KiB &&
                    session.QueuedSendBytes >= 20 * KiB, "The oversized request must still own its reservation.");
                if (credit is not null)
                {
                    var held = session.QueuedSendBytes;
                    target.WriteCredit.TrySetResult();
                    Require(await first!.WaitAsync(ct) && credit.Current == 123, "Missing stream A item.");
                    await credit.DisposeAsync().AsTask().WaitAsync(ct);
                    Require(session.IsConnected && session.QueuedSendBytes == held && gate.Cancels == 0,
                        "Consumption and abandonment must not close or overbook the blocked session.");
                }
                stop.Cancel();
                try
                {
                    await move.WaitAsync(ct);
                    throw new InvalidOperationException("The cancelled stream completed normally.");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Cancelled) { }
            }
            await UntilAsync(() => direction.Client.PendingCalls.Count == 0, "local cancellation", ct);
            gate.Resume.TrySetResult();
            await UntilAsync(() => Volatile.Read(ref gate.Cancels) > 0, "wire Cancel", ct);
            await UntilAsync(() => pair.Forward.Clean && pair.Reverse.Clean, "remote cancellation", ct);
            Require(gate.Cancels == (returnCredit ? 2 : 1) && gate.RequestId != 0 && gate.RequestCancelled,
                "Expected one Cancel after each matching request.");
            if (returnCredit)
                Require(gate.Updates == 1 && gate.CreditBeforeCancel,
                    "Stream A's 4-byte WindowUpdate must precede its own Cancel on the physical wire.");
            Require(peer.State == PeerSessionState.Active && await proxy.HopAsync(0, false, false, ct) ==
                (reverse ? 200 : 100), "The original connection must remain usable.");
        }
        finally
        {
            gate.Resume.TrySetResult();
            wire.Disarm();
        }

        static async Task AwaitStartAsync(Task started, Task<bool> move, CancellationToken ct)
        {
            if (await Task.WhenAny(move, started).WaitAsync(ct) == move)
            {
                await move;
                throw new InvalidOperationException("The stream completed before reaching its start barrier.");
            }
            await started;
        }

        static void SmallQueue(SharpLinkRuntimeOptions options)
        {
            options.FlowControl.MaxSendQueueBytes = 16 * KiB;
            options.FlowControl.StreamReceiveWindowBytes = sizeof(int);
        }
    }

    [Test]
    [NotInParallel]
    public async Task SaturatedPhysicalQueuesAllowNestedRepliesAndHeartbeatsBeforeBulkDrains()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = guard.Token;
        var ready = new TaskCompletionSource<IPeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hub = new Endpoint(100);
        var worker = new Endpoint(200);
        var listener = new Listener();
        await using var server = SharpLinkServerBuilder.Create().UseTransport(listener)
            .UseRuntime(Limits).UseAdmissionControl(Admission)
            .UseHeartbeat(TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(10))
            .AddService<IPeerPressure>(hub).OnPeerConnected(ready.CapturePeer).Build();
        await server.StartAsync(token);
        var dialer = new Dialer(listener.LocalEndPoint!);
        await using var client = SharpLinkClientBuilder.Create().UseTransport(dialer)
            .UseRuntime(Limits).UsePeerAdmissionControl(Admission)
            .UseHeartbeat(TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(10))
            .UseRequestTimeout().AddService<IPeerPressure>(worker).Build();
        await client.ConnectAsync(token);
        var peer = await ready.Task.WaitAsync(token);
        var pair = await PeerFlowPair.CaptureAsync(client, peer, token);
        var forward = worker.Remote = client.GetProxy<IPeerPressure>();
        var reverse = hub.Remote = peer.GetProxy<IPeerPressure>();
        var a = new Accounting(pair.Forward);
        var b = new Accounting(pair.Reverse);
        var outgoing = pair.Forward.Client.Session;
        var incoming = pair.Forward.Server.Session;
        for (var turn = 1; turn <= 10; turn++)
        {
            using var round = CancellationTokenSource.CreateLinkedTokenSource(token);
            round.CancelAfter(TimeSpan.FromSeconds(20));
            var ct = round.Token;
            var load = hub.Current = worker.Current = new Round();
            try
            {
                // Pin a reverse stream and one forward duplex. The latter loads
                // both physical pumps independently of the logical reverse pump.
                var reverseStream = ReadMirrorAsync(reverse.MirrorAsync(ct), load, ct);
                var duplex = ReadAsync(forward.DuplexAsync(load.WriteAsync(load.Up, 1, ct), ct), load, 2, ct);
                await Task.WhenAll(load.MirrorReading.Task, load.DuplexStarted.Task).WaitAsync(ct);
                var calls = Task.WhenAll(Enumerable.Range(0, Roots).SelectMany(i => new[]
                {
                    InvokeAsync(forward, 100, i, ct),
                    InvokeAsync(reverse, 200, i, ct)
                }));
                await UntilAsync(() => a.Full && b.Full && Volatile.Read(ref load.Leaves) == 2,
                    "four admitted calls and fifteen queued roots per direction", ct);

                // Stop the first physical StreamData submission at each socket.
                // Later chunks occupy the normal budget. The final chunk waits
                // for stream credit while the consumers are deliberately slow.
                dialer.Wire.Arm(load.Up);
                listener.Wire.Arm(load.Down);
                load.Start.TrySetResult();
                await UntilAsync(() => pair.Forward.ClientFlow.PendingSendCreditWaiterCount == 1 &&
                    pair.Forward.ServerFlow.PendingSendCreditWaiterCount == 1, "both credit waiters", ct);
                var sent = CheckFull(outgoing);
                var received = CheckFull(incoming);

                Console.WriteLine($"PEER_PRESSURE blocked round={turn} active=4+4 queued=15+15 " +
                    $"normal={sent}/{received} cap={Normal} credit_waiters=1+1");
                await outgoing.SendPingWithBackpressureAsync(ct);
                await incoming.SendPingWithBackpressureAsync(ct);
                load.Reply.TrySetResult();
                await UntilAsync(() => outgoing.QueuedSendBytes >= sent + 2 * KiB &&
                    incoming.QueuedSendBytes >= received + 2 * KiB, "both reserved replies", ct);
                var up = outgoing.QueuedSendBytes;
                var down = incoming.QueuedSendBytes;
                Require(up is > Normal and <= Queue && down is > Normal and <= Queue,
                    "The two pending replies must use reserved space and stay within the total budget.");
                load.Up.Resume.TrySetResult();
                load.Down.Resume.TrySetResult();

                await Task.WhenAll(load.Up.Pong.Task, load.Down.Pong.Task, load.Up.Reading.Task, load.Down.Reading.Task)
                    .WaitAsync(ct);
                Require((await client.CheckHealthAsync(ct)).Outcome == SharpLinkHealthProbeOutcome.Success,
                    "Health traffic failed under backpressure.");
                await calls.WaitAsync(ct);
                Require(load.Leaves == Roots && load.Sync == Roots && load.Async == Roots,
                    "Every root must finish its actual callback chain.");
                Require(load.Up.ReplyBeforeBulk && load.Down.ReplyBeforeBulk,
                    "The pre-existing stream backlog overtook a queued reply.");
                Require(!duplex.IsCompleted && !reverseStream.IsCompleted &&
                    pair.Forward.ClientFlow.PendingSendCreditWaiterCount == 1 &&
                    pair.Forward.ServerFlow.PendingSendCreditWaiterCount == 1,
                    "The RPCs must complete while streams in both directions are stalled.");

                load.Consume.TrySetResult();
                await Task.WhenAll(duplex, reverseStream).WaitAsync(ct);
                await UntilAsync(() => a.Clean && b.Clean, "all endpoint leases and credit refunds", ct);
                Require(peer.State == PeerSessionState.Active && server.Peers.ActiveSessionCount == 1,
                    "The original peer was lost.");
                Console.WriteLine($"PEER_PRESSURE round={turn} roots=16+16 sync={load.Sync} async={load.Async} " +
                    $"leaves={load.Leaves} normal={sent}/{received} reserved={up}/{down} " +
                    $"pong={load.Up.Pongs}/{load.Down.Pongs} duplex=65536+65536 mirror=65536 clean=true/true");
            }
            finally
            {
                load.Release();
                dialer.Wire.Disarm();
                listener.Wire.Disarm();
            }
        }
    }

    private static void Limits(SharpLinkRuntimeOptions options)
    {
        options.FlowControl.MaxSendQueueBytes = Queue;
        options.FlowControl.StreamReceiveWindowBytes = Normal;
        options.FlowControl.ConnectionReceiveWindowBytes = 128 * KiB;
    }

    private static void Admission(SharpLinkAdmissionControlOptions options)
    {
        // Bound the roots separately so one stream, one root, one callback
        // and one leaf can hold all four slots. PeerReentryTests covers the
        // no-queue overload policy, where extra calls must be rejected.
        options.Global.UseConcurrency(4);
        options.AddMethod<IPeerPressure>(nameof(IPeerPressure.RootAsync), rule => rule.UseConcurrency(1));
        options.MaxQueuedCalls = Roots;
        options.MaxQueuedBytes = Queue;
        options.MaxQueueDelay = TimeSpan.FromSeconds(15);
    }

    private static long CheckFull(RpcSession session)
    {
        var bytes = session.QueuedSendBytes;
        Require(session.RuntimeContext.FlowControl.MaxSendQueueBytes == Queue &&
            bytes is >= 55 * KiB and <= Normal && bytes + 2 * KiB > Normal,
            $"Expected no space for a 2 KiB ordinary frame, queued {bytes} bytes.");
        return bytes;
    }

    private static async Task UntilAsync(Func<bool> ready, string stage, CancellationToken ct)
    {
        try
        {
            while (!ready())
                await Task.Delay(1, ct);
        }
        catch (OperationCanceledException error) when (ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Peer pressure stalled waiting for {stage}.", error);
        }
    }

    private static void Require(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }

    private sealed class Accounting(PeerFlowDirection direction)
    {
        private readonly SharpLinkServer _server = Owner(CallAdmission(direction.Server)!);
        private readonly SharpLinkAdmissionController _policy = Controller(Owner(CallAdmission(direction.Server)!))!;

        internal bool Full => _policy.ActivePermits == 4 && _policy.QueuedCalls == Roots - 1;
        internal bool Clean => direction.Clean && _policy.ActivePermits == 0 && _policy.QueuedCalls == 0 &&
            _policy.QueuedBytes == 0 && _server.ActiveCallCountForDiagnostics == 0 &&
            _server.PendingCallAdmissionsForDiagnostics == 0 && _server.ActiveDecodeCountForDiagnostics == 0 &&
            _server.RetainedCompressedBytesForDiagnostics == 0 && _server.DecodedBytesInFlightForDiagnostics == 0 &&
            _server.PreAdmissionStreamBytesForDiagnostics == 0;

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_plainRequestPermitAdmission")]
        private static extern ref ServerCallAdmission? CallAdmission(ServerConnectionState connection);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_server")]
        private static extern ref SharpLinkServer Owner(ServerCallAdmission admission);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_admissionController")]
        private static extern ref SharpLinkAdmissionController? Controller(SharpLinkServer server);
    }

    private static async Task InvokeAsync(IPeerPressure target, int endpoint, int index, CancellationToken ct)
    {
        var result = await target.RootAsync(index, ct);
        Require(result == endpoint * 1000 + (300 - endpoint) + index, "A nested response crossed endpoints.");
    }

    private sealed class Endpoint(int id) : IPeerPressure
    {
        internal IPeerPressure Remote = null!;
        internal Round Current = null!;
        private int _ordinal;

        public async ValueTask<int> RootAsync(int index, CancellationToken ct)
        {
            // The first eight roots at each endpoint include a third hop.
            // Alternate real blocking waits with async waits at both depths.
            var ordinal = (Interlocked.Increment(ref _ordinal) - 1) % Roots;
            var blocking = ordinal % 2 == 0;
            var callback = Remote.HopAsync(index, ordinal < Roots / 2, blocking, ct);
            int result;
            if (blocking)
            {
                result = callback.AsTask().WaitAsync(ct).GetAwaiter().GetResult();
                Interlocked.Increment(ref Current.Sync);
            }
            else
            {
                result = await callback;
                Interlocked.Increment(ref Current.Async);
            }
            return id * 1000 + result;
        }

        public async ValueTask<int> HopAsync(int index, bool thirdHop, bool blocking, CancellationToken ct)
        {
            if (thirdHop)
            {
                var pending = Remote.LeafAsync(index, ct);
                var response = blocking ? pending.AsTask().WaitAsync(ct).GetAwaiter().GetResult() : await pending;
                Require(response.Length == 2 * KiB && response[0] == 300 - id && response[^1] == index,
                    "Incorrect leaf payload.");
            }
            return id + index;
        }

        public async ValueTask<byte[]> LeafAsync(int index, CancellationToken ct)
        {
            Interlocked.Increment(ref Current.Leaves);
            await Current.Reply.Task.WaitAsync(ct);
            var result = new byte[2 * KiB];
            result[0] = (byte)id;
            result[^1] = (byte)index;
            return result;
        }

        public async IAsyncEnumerable<byte[]> DuplexAsync(
            IAsyncEnumerable<byte[]> upload, [EnumeratorCancellation] CancellationToken ct)
        {
            var load = Current;
            load.DuplexStarted.TrySetResult();
            var input = ReadAsync(upload, load, 1, ct);
            try
            {
                await foreach (var item in load.WriteAsync(load.Down, 2, ct))
                    yield return item;
            }
            finally { await input; }
        }

        internal readonly TaskCompletionSource CreditReady = Signal();
        internal readonly TaskCompletionSource WriteCredit = Signal();

        public async IAsyncEnumerable<int> CreditAsync([EnumeratorCancellation] CancellationToken ct)
        {
            CreditReady.TrySetResult();
            await WriteCredit.Task.WaitAsync(ct);
            yield return 123;
            await Task.Delay(Timeout.Infinite, ct);
        }

        internal readonly TaskCompletionSource Waiting = Signal();

        public async IAsyncEnumerable<byte[]> WaitAsync(byte[] payload, [EnumeratorCancellation] CancellationToken ct)
        {
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            yield return payload;
        }

        public async IAsyncEnumerable<byte[]> MirrorAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var load = Current;
            yield return Block(3, 0, 32 * KiB);
            await load.Consume.Task.WaitAsync(ct);
            yield return Block(3, 1, 32 * KiB);
        }
    }

    private static async Task ReadMirrorAsync(IAsyncEnumerable<byte[]> stream, Round load, CancellationToken ct)
    {
        var index = 0;
        await foreach (var value in stream.WithCancellation(ct))
        {
            CheckBlock(value, 3, index++, 32 * KiB);
            load.MirrorReading.TrySetResult();
            await load.Consume.Task.WaitAsync(ct);
        }
        Require(index == 2, "The reverse stream ended early.");
    }

    private static async Task ReadAsync(IAsyncEnumerable<byte[]> stream, Round load, byte direction, CancellationToken ct)
    {
        var index = 0;
        var size = 0;
        await foreach (var value in stream.WithCancellation(ct))
        {
            CheckBlock(value, direction, index, BlockSize(index));
            size += value.Length;
            if (index++ == 0)
            {
                (direction == 1 ? load.Up : load.Down).Reading.TrySetResult();
                await load.Consume.Task.WaitAsync(ct);
            }
        }
        Require(index == 15 && size == Queue, "The duplex stream lost data or its terminal.");
    }

    // 13 x 4 KiB + 3 KiB outstanding, leaving room for the wire headers.
    // The last 9 KiB require a real WindowUpdate from the slow consumer.
    private static int BlockSize(int index) => index switch { 13 => 3 * KiB, 14 => 9 * KiB, _ => 4 * KiB };

    private static byte[] Block(byte direction, int index, int size)
        => Enumerable.Repeat((byte)(direction * 32 + index), size).ToArray();

    private static void CheckBlock(byte[] value, byte direction, int index, int size)
        => Require(value.Length == size && value.AsSpan().IndexOfAnyExcept((byte)(direction * 32 + index)) < 0,
            "Stream data was corrupted, reordered or delivered to the wrong direction.");

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Round
    {
        internal readonly Pause Up = new();
        internal readonly Pause Down = new();
        internal readonly TaskCompletionSource MirrorReading = Signal();
        internal readonly TaskCompletionSource DuplexStarted = Signal();
        internal readonly TaskCompletionSource Start = Signal();
        internal readonly TaskCompletionSource Reply = Signal();
        internal readonly TaskCompletionSource Consume = Signal();
        internal int Leaves;
        internal int Sync;
        internal int Async;

        internal async IAsyncEnumerable<byte[]> WriteAsync(
            Pause gate, byte direction, [EnumeratorCancellation] CancellationToken ct)
        {
            await Start.Task.WaitAsync(ct);
            for (var index = 0; index < 15; index++)
            {
                yield return Block(direction, index, BlockSize(index));
                if (index == 0)
                    await gate.Entered.Task.WaitAsync(ct);
            }
        }

        internal void Release()
        {
            Start.TrySetResult();
            Reply.TrySetResult();
            Consume.TrySetResult();
            Up.Resume.TrySetResult();
            Down.Resume.TrySetResult();
            Up.Entered.TrySetResult();
            Down.Entered.TrySetResult();
        }
    }

    private sealed class Pause(bool blockRequest = false)
    {
        internal long RequestId;
        private long _creditId;
        internal bool RequestCancelled;
        internal bool CreditBeforeCancel;
        internal int Updates;
        internal int Cancels;
        internal readonly TaskCompletionSource Entered = Signal();
        internal readonly TaskCompletionSource Resume = Signal();
        internal readonly TaskCompletionSource Reading = Signal();
        internal readonly TaskCompletionSource Pong = Signal();
        internal int Pongs;
        private bool _backlogStarted;
        internal bool ReplyBeforeBulk { get; private set; }

        internal bool Inspect(ReadOnlySpan<byte> frame)
        {
            var type = (ProtocolV2FrameType)frame[1];
            if (blockRequest && type == ProtocolV2FrameType.Request && RequestId == 0)
            {
                RequestId = BinaryPrimitives.ReadInt64LittleEndian(frame[8..]);
                return Entered.TrySetResult();
            }
            if (blockRequest && type == ProtocolV2FrameType.WindowUpdate)
            {
                Updates++;
                if (BinaryPrimitives.ReadUInt32LittleEndian(frame[^4..]) == sizeof(int))
                    _creditId = BinaryPrimitives.ReadInt64LittleEndian(frame[8..]);
            }
            if (blockRequest && type == ProtocolV2FrameType.Cancel)
            {
                var id = BinaryPrimitives.ReadInt64LittleEndian(frame[8..]);
                if (id == RequestId)
                    RequestCancelled = true;
                else
                    CreditBeforeCancel = id != 0 && id == _creditId;
                Interlocked.Increment(ref Cancels);
            }
            switch (type)
            {
                case ProtocolV2FrameType.StreamData:
                    if (Entered.TrySetResult())
                        return true;
                    _backlogStarted = true;
                    break;
                case ProtocolV2FrameType.Response when !_backlogStarted:
                    ReplyBeforeBulk = true;
                    break;
                case ProtocolV2FrameType.Pong:
                    Pongs++;
                    Pong.TrySetResult();
                    break;
            }
            return false;
        }
    }

    private sealed class Wire(bool reversePong)
    {
        internal readonly TaskCompletionSource InitialPong = Signal();
        private readonly byte _pongType = (byte)((byte)ProtocolV2FrameType.Pong ^ (reversePong ? 0x40 : 0));
        private Pause? _pause;
        internal void Arm(Pause pause) => Volatile.Write(ref _pause, pause);
        internal void Disarm() => Volatile.Write(ref _pause, null);

        internal async ValueTask<FlushResult> WriteAsync(IVectoredWriteTransport socket,
            ReadOnlyMemory<ReadOnlyMemory<byte>> frames, CancellationToken ct)
        {
            for (var i = 0; !InitialPong.Task.IsCompleted && i < frames.Length; i++)
            {
                var frame = frames.Span[i].Span;
                if (frame.Length >= ProtocolV3Constants.HeaderBytes && frame[1] == _pongType)
                    InitialPong.TrySetResult();
            }

            var pause = Volatile.Read(ref _pause);
            if (pause is null)
                return await socket.WriteVectoredAsync(frames, ct);
            for (var i = 0; i < frames.Length; i++)
            {
                if (!pause.Inspect(frames.Span[i].Span))
                    continue;
                if (pause.RequestId != 0)
                {
                    // Deliver the request but hold both pumps' byte reservations
                    // until cancellation finishes locally.
                    var result = await socket.WriteVectoredAsync(frames, ct);
                    await pause.Resume.Task.WaitAsync(ct);
                    return result;
                }
                await pause.Resume.Task.WaitAsync(ct);
            }
            return await socket.WriteVectoredAsync(frames, ct);
        }
    }

    private sealed class Connection(ITransportConnection inner, Wire wire) : ITransportConnection, IVectoredWriteTransport
    {
        public string Id => inner.Id;
        public PipeReader Input => inner.Input;
        public PipeWriter Output => inner.Output;
        public EndPoint? LocalEndPoint => inner.LocalEndPoint;
        public EndPoint? RemoteEndPoint => inner.RemoteEndPoint;
        public ValueTask DisposeAsync() => inner.DisposeAsync();
        public ValueTask<FlushResult> WriteVectoredAsync(
            ReadOnlyMemory<ReadOnlyMemory<byte>> segments, CancellationToken cancellationToken = default)
            => wire.WriteAsync((IVectoredWriteTransport)inner, segments, cancellationToken);
    }

    private sealed class Listener : IServerTransportListener
    {
        internal readonly Wire Wire = new(reversePong: false);
        private readonly SocketServerTransportListener _inner = new(new IPEndPoint(IPAddress.Loopback, 0));
        public EndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public async ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => new Connection(await _inner.AcceptAsync(cancellationToken), Wire);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class Dialer(EndPoint endpoint) : IClientTransportFactory
    {
        internal readonly Wire Wire = new(reversePong: true);
        private readonly SocketClientTransportFactory _inner = new(endpoint);
        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken = default)
            => new Connection(await _inner.ConnectAsync(cancellationToken), Wire);
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}

[RpcContract]
public interface IPeerPressure : IService
{
    ValueTask<int> RootAsync(int index, CancellationToken ct);
    ValueTask<int> HopAsync(int index, bool thirdHop, bool blocking, CancellationToken ct);
    ValueTask<byte[]> LeafAsync(int index, CancellationToken ct);
    IAsyncEnumerable<byte[]> DuplexAsync(IAsyncEnumerable<byte[]> upload, CancellationToken ct);
    IAsyncEnumerable<byte[]> MirrorAsync(CancellationToken ct);
    IAsyncEnumerable<byte[]> WaitAsync(byte[] payload, CancellationToken ct);
    IAsyncEnumerable<int> CreditAsync(CancellationToken ct);
}
