using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;
using System.Threading.Channels;
using FrameType = SharpLink.Abstractions.ProtocolV2FrameType;
using GatePipeWriter = SharpLink.UnitTests.Runtime.BackpressuredSendOwnershipTests.GatePipeWriter;

namespace SharpLink.UnitTests.Runtime;

public sealed class PeerSendIsolationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Test]
    [NotInParallel]
    [Arguments(32768, false)]
    [Arguments(32768, true)]
    [Arguments(1024, false)]
    [Arguments(1024, true)]
    public async Task ReverseControlsAndReplyFlushWhilePhysicalNormalAdmissionIsBlocked(int budget, bool stream)
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(budget);
        var output = new Pipe();
        await using var physical = Physical(context, output.Writer);
        await using var reverse = Reverse(physical, context);

        await reverse.SendPacketAndFlushAsync(Frame(context, FrameType.Request, 2), ct);
        var capacity = budget - 2 * Math.Min(budget / 4, 4096);
        // Pin the real physical reservation before publication. Blocking output
        // instead would also block a correctly prioritized socket writer.
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var meter = new MeterListener();
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, SharpLinkTelemetry.Meter) &&
                instrument.Name == "sharplink.send.queue.bytes")
                listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, bytes, _, _) =>
        {
            if (bytes == capacity && reserved.TrySetResult())
                release.Wait(Limit + Limit);
        });
        meter.Start();
        var producer = Task.Factory.StartNew(
            () => physical.SendPacket(Frame(context, FrameType.Request, 1, capacity)),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task fence;
        try
        {
            await reserved.Task.WaitAsync(ct);
            Require(physical.QueuedSendBytes == capacity);
            reverse.SendPacket(Frame(context, stream ? FrameType.StreamData : FrameType.Request, 4));
            while (physical.CaptureBackpressuredSendDrain().IsCompleted)
                await Task.Delay(1, ct);

            if (stream)
                reverse.SendPacket(Frame(context, FrameType.StreamComplete, 4));
            else
            {
                reverse.SendPacket(Frame(context, FrameType.Request, 6));
                // Both a not-yet-admitted request and a still queued request.
                reverse.SendCancelAsync(4, ProtocolV2CancelReason.UserCancellation);
                reverse.SendCancelAsync(6, ProtocolV2CancelReason.UserCancellation);
            }

            reverse.SendWindowUpdate(2, 0, 100);
            var cancel = reverse.SendPacketAndFlushAsync(Frame(context, FrameType.Cancel, 2), ct).AsTask();
            var reply = reverse.SendPacketAndFlushAsync(Frame(context, FrameType.Response, 8), ct).AsTask();
            fence = reverse.FlushSendQueueAsync().AsTask();
            await Task.WhenAll(cancel, reply).WaitAsync(ct);
            Require(!producer.IsCompleted && !fence.IsCompleted && physical.QueuedSendBytes == capacity);
            var early = await ReadAsync(output.Reader);
            Require(early.Count == 4 && early[0] == (FrameType.Request, 2));
            Require(early.Contains((FrameType.Response, 8)));
            Before(early, (FrameType.WindowUpdate, 2), (FrameType.Cancel, 2));
        }
        finally
        {
            release.Set();
            await producer.WaitAsync(Limit);
        }

        await fence.WaitAsync(ct);
        await physical.FlushSendQueueAsync(ct);
        var remaining = await ReadAsync(output.Reader);
        Require(remaining[0] == (FrameType.Request, 1));
        if (stream)
        {
            Require(remaining.Count == 3);
            Before(remaining, (FrameType.StreamData, 4), (FrameType.StreamComplete, 4));
        }
        else
        {
            Require(remaining.Count == 5);
            Before(remaining, (FrameType.Request, 4), (FrameType.Cancel, 4));
            Before(remaining, (FrameType.Request, 6), (FrameType.Cancel, 6));
        }
        Require(physical.QueuedSendBytes == 0 && reverse.QueuedSendBytes == 0);
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StreamTailsAndFenceAdvanceWhileEveryFlushReplenishesRequests(bool reversed)
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(4096);
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var physical = Physical(context, output.Writer);
        await using var reverse = Reverse(physical, context);
        var sender = reversed ? reverse : physical;
        var next = reversed ? 2 : 1;
        var first = next + 2;
        var second = 0;
        var sent = new List<(FrameType, int)>();
        Task? fence = null;
        const int arrivals = 64;
        try
        {
            SendRequest();
            // LowLatency and a one-byte pause threshold hold exactly one physical
            // frame. Replace it before releasing the writer, even on reverse RPC.
            for (var i = 0; i < arrivals + 1 + 2 * 3; i++)
            {
                var read = await output.Reader.ReadAsync(ct);
                try
                {
                    var bytes = read.Buffer.ToArray();
                    Require(bytes.Length == ProtocolV3Constants.HeaderBytes +
                        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));
                    var frame = ((FrameType)bytes[1], (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)));
                    sent.Add(frame);
                    if (i == 0)
                    {
                        SendStream();
                        fence = sender.FlushSendQueueAsync(ct).AsTask();
                    }
                    if (frame == (FrameType.StreamData, first))
                    {
                        // This request was published after the first head's turn.
                        // Its stream must wait for a fresh request prefix.
                        second = next;
                        SendStream();
                    }
                    if (frame == (FrameType.StreamComplete, first))
                        Require(fence is { IsCompleted: false });
                    if (i < arrivals)
                        SendRequest();
                }
                finally { output.Reader.AdvanceTo(read.Buffer.End); }
            }
            await fence!.WaitAsync(ct);
            await sender.FlushSendQueueAsync(ct);
            Before(sent, (FrameType.Request, first), (FrameType.StreamData, first));
            Before(sent, (FrameType.StreamData, first), (FrameType.StreamComplete, first));
            Before(sent, (FrameType.StreamComplete, first), (FrameType.StreamData, second));
            Before(sent, (FrameType.Request, second), (FrameType.StreamData, second));
            Before(sent, (FrameType.StreamData, second), (FrameType.StreamComplete, second));
            Require(sent.IndexOf((FrameType.StreamComplete, second)) < arrivals);
            Require(physical.QueuedSendBytes == 0 && reverse.QueuedSendBytes == 0);
        }
        finally { await output.Reader.CompleteAsync(); }

        void SendRequest()
        {
            sender.SendPacket(Frame(context, FrameType.Request, (ulong)next, ProtocolV3Constants.HeaderBytes));
            next += 2;
        }

        void SendStream()
        {
            var id = (ulong)next;
            SendRequest();
            sender.SendPacket(Frame(context, FrameType.StreamData, id, 32));
            sender.SendPacket(Frame(context, FrameType.StreamComplete, id, 32));
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task StreamAndFenceAdvanceWhileRequestsAndWindowUpdatesRefill(bool reversed, bool ordinary)
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(4096);
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var physical = ordinary
            ? RpcSessionTestFixture.CreateSessionOverTestTransport("ordinary-send", PipeReader.Create(Stream.Null),
                output.Writer, RpcSessionTestFixture.ClientOptions(context))
            : Physical(context, output.Writer);
        await using var reverse = ordinary ? null : Reverse(physical, context);
        var sender = reversed ? reverse! : physical;
        var receiving = reversed ? 2 : 1;
        const int depth = 4;
        var sending = receiving + 2 * depth;
        var requests = 0;
        var updates = 0;
        try
        {
            sender.SendPacket(Frame(context, FrameType.Request, (ulong)receiving));
            var initial = await output.Reader.ReadAsync(ct);
            Require(SingleFrame(initial.Buffer) == (FrameType.Request, receiving));
            // Keep multiple credits queued even when one occupies the reverse
            // control slot. The last of the older requests opens the other stream.
            for (var i = 0; i < depth; i++)
            {
                SendRequest();
                SendUpdate();
            }
            sender.SendPacket(Frame(context, FrameType.StreamData, (ulong)sending, 32));
            sender.SendPacket(Frame(context, FrameType.StreamComplete, (ulong)sending, 32));
            var fence = sender.FlushSendQueueAsync(ct);
            output.Reader.AdvanceTo(initial.Buffer.End);

            var seenRequests = 0;
            var seenUpdates = 0;
            var streamFrames = 0;
            var advanced = false;
            const int refillLimit = 4096;
            for (var i = 0; i < requests + updates + 2; i++)
            {
                var read = await output.Reader.ReadAsync(ct);
                try
                {
                    // Sample while this flush is still blocked. Replace only
                    // the lane just consumed, regardless of the other lane's rate.
                    if (fence.IsCompleted)
                    {
                        Require(seenRequests >= depth && seenUpdates >= depth && streamFrames == 2);
                        advanced |= i < refillLimit && fence.IsCompletedSuccessfully;
                    }
                    var refill = !advanced && i < refillLimit;
                    var (type, id) = SingleFrame(read.Buffer);
                    if (type == FrameType.WindowUpdate)
                    {
                        var credit = ProtocolV2PayloadCodec.ReadWindowUpdate(
                            read.Buffer.Slice(ProtocolV3Constants.HeaderBytes));
                        seenUpdates++;
                        Require(id == receiving && credit.StreamId == 0 && credit.Credit == seenUpdates);
                        if (refill) SendUpdate();
                    }
                    else if (type == FrameType.Request)
                    {
                        seenRequests++;
                        Require(id == receiving + 2 * seenRequests);
                        if (refill) SendRequest();
                    }
                    else
                    {
                        Require(id == sending && seenRequests >= depth && !fence.IsCompleted);
                        Require(type == (streamFrames == 0 ? FrameType.StreamData : FrameType.StreamComplete));
                        streamFrames++;
                    }
                }
                finally { output.Reader.AdvanceTo(read.Buffer.End); }
            }
            await fence;
            await sender.FlushSendQueueAsync(ct);
            Require(advanced && seenRequests == requests && seenUpdates == updates && streamFrames == 2);
            Require(physical.QueuedSendBytes == 0 && (reverse?.QueuedSendBytes ?? 0) == 0);
        }
        finally { await output.Reader.CompleteAsync(); }

        void SendRequest()
        {
            requests++;
            sender.SendPacket(Frame(context, FrameType.Request, (ulong)(receiving + 2 * requests)));
        }

        void SendUpdate() => sender.SendWindowUpdate(receiving, 0, ++updates);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ImmediatelyForwardedRequestObservesThePhysicalReceipt(bool fail)
    {
        using var context = Context(4096);
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer) { FailOnRelease = fail };
        await using var physical = Physical(context, gate);
        try
        {
            physical.SendPacket(Frame(context, FrameType.Request, 1));
            await gate.FirstFlushEntered.Task.WaitAsync(Limit);
            using var request = new PooledByteBufferWriter();
            using (request.BeginPacketScope(FrameType.Request, ProtocolV2FrameFlags.None, 2)) { }
            var forwarded = physical.ForwardPeerFrameAsync(request.WrittenMemory, default).AsTask();

            // The only reader is held in the first flush. Another reply could
            // wake the reverse pump before a continuation of this receipt runs.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var pump = typeof(RpcSession).GetField("_pump", flags)!.GetValue(physical)!;
            var lane = (Channel<OwnedFrame>)pump.GetType().GetField("_normalQueue", flags)!.GetValue(pump)!;
            Require(lane.Reader.TryPeek(out var queued));
            Require(!forwarded.IsCompleted);
            var receipt = queued.FlushCompletion!.Task;

            gate.Release();
            try
            {
                await forwarded.WaitAsync(Limit);
                Require(!fail);
            }
            catch (SharpLinkException) when (fail) { }
            Require(ReferenceEquals(forwarded, receipt));
            Require(physical.QueuedSendBytes == 0);
        }
        finally
        {
            gate.Release();
            await output.Reader.CompleteAsync();
        }
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(false, 24)]
    [Arguments(true, 24)]
    public Task StreamAndFenceAdvanceWhileEveryReplyIsReplaced(bool reversed, int olderReplies)
        => CheckStreamAndFenceAsync(reversed, olderReplies, ordinary: false);

    [Test]
    [Arguments(0)]
    [Arguments(24)]
    public Task OrdinaryServerStreamAndFenceAdvanceWhileEveryReplyIsReplaced(int olderReplies)
        => CheckStreamAndFenceAsync(reversed: false, olderReplies, ordinary: true);

    private static async Task CheckStreamAndFenceAsync(bool reversed, int olderReplies, bool ordinary)
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(4096);
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var physical = ordinary ? OrdinaryServer(context, output.Writer) : Physical(context, output.Writer);
        await using var reverse = ordinary ? null : Reverse(physical, context);
        var sender = reversed ? reverse! : physical;
        var stream = reversed ? 2 : 1;
        var next = stream + 2;
        const int replies = 96;
        try
        {
            // An ordinary server is already serving this output stream. Hold
            // the writer with an unrelated unary reply instead of a new call.
            sender.SendPacket(ordinary
                ? Frame(context, FrameType.Response, 999)
                : Frame(context, FrameType.Request, (ulong)stream));
            var initial = await output.Reader.ReadAsync(ct);
            sender.SendPacket(Frame(context, FrameType.StreamData, (ulong)stream, 32));
            sender.SendPacket(Frame(context, FrameType.StreamComplete, (ulong)stream, 32));
            for (var i = 0; i < olderReplies; i++)
                SendReply();
            var fence = sender.FlushSendQueueAsync(ct);
            if (olderReplies == 0)
                SendReply();
            // The first logical reply can reach the physical queue while the
            // opening Request still holds the reverse normal slot.
            if (reversed)
                while (physical.QueuedSendBytes != 128)
                    await Task.Delay(1, ct);
            output.Reader.AdvanceTo(initial.Buffer.End);

            var seen = 0;
            var streamFrames = 0;
            var advanced = false;
            for (var i = 0; i < replies + 2; i++)
            {
                var read = await output.Reader.ReadAsync(ct);
                try
                {
                    var (type, id) = SingleFrame(read.Buffer);
                    if (i == 0)
                        Require(type == FrameType.Response);
                    if (type == FrameType.Response)
                    {
                        seen++;
                        Require(id == stream + 2 * seen);
                        if (seen <= olderReplies)
                            Require(!fence.IsCompleted);
                        if (next <= stream + 2 * replies)
                        {
                            advanced |= fence.IsCompletedSuccessfully;
                            SendReply();
                        }
                    }
                    else
                    {
                        Require(id == stream && !fence.IsCompleted);
                        Require(type == (streamFrames == 0 ? FrameType.StreamData : FrameType.StreamComplete));
                        streamFrames++;
                        if (!reversed)
                            Require(seen <= 8 * streamFrames);
                    }
                }
                finally { output.Reader.AdvanceTo(read.Buffer.End); }
            }
            await fence;
            await sender.FlushSendQueueAsync(ct);
            Require(seen == replies && streamFrames == 2 && advanced);
            Require(physical.QueuedSendBytes == 0 && (reverse is null || reverse.QueuedSendBytes == 0));
        }
        finally { await output.Reader.CompleteAsync(); }

        void SendReply()
        {
            sender.SendPacket(Frame(context, FrameType.Response, (ulong)next));
            next += 2;
        }
    }

    [Test]
    public async Task OrdinaryServerFailedFlushSettlesEveryReplyAndFenceAcrossBursts()
    {
        using var guard = new CancellationTokenSource(Limit);
        using var context = Context(4096);
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer) { FailOnRelease = true };
        await using var session = OrdinaryServer(context, gate);
        var sends = new List<Task>();
        try
        {
            sends.Add(session.SendPacketAndFlushAsync(Frame(context, FrameType.Response, 1)).AsTask());
            await gate.FirstFlushEntered.Task.WaitAsync(guard.Token);
            for (ulong id = 3; id <= 49; id += 2)
                sends.Add(session.SendPacketAndFlushAsync(Frame(context, FrameType.Response, id)).AsTask());
            sends.Add(session.FlushSendQueueAsync().AsTask());
        }
        finally { gate.Release(); }

        foreach (var send in sends)
        {
            try { await send.WaitAsync(guard.Token); }
            catch (SharpLinkException) { continue; }
            throw new InvalidOperationException("A failed flush was reported as successful.");
        }
        Require(session.QueuedSendBytes == 0);
        await output.Reader.CompleteAsync();
    }

    private static RpcSession OrdinaryServer(SharpLinkRuntimeContext context, PipeWriter output)
        => RpcSessionTestFixture.CreateSessionOverTestTransport("ordinary-send", PipeReader.Create(Stream.Null),
            output, RpcSessionTestFixture.ServerOptions(context));

    [Test]
    public Task ReverseRequestGetsATurnUnderContinuousPhysicalReplies()
        => CheckRequestLaneAsync(ordinary: false);

    [Test]
    public Task OrdinaryServerPublishesUpdatedManifestUnderContinuousReplies()
        => CheckRequestLaneAsync(ordinary: true);

    private static async Task CheckRequestLaneAsync(bool ordinary)
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(4096);
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var physical = ordinary ? OrdinaryServer(context, output.Writer) : Physical(context, output.Writer);
        await using var reverse = ordinary ? null : Reverse(physical, context);
        try
        {
            physical.SendPacket(Frame(context, ordinary ? FrameType.Response : FrameType.Request, 1));
            var initial = await output.Reader.ReadAsync(ct);
            if (reverse is null)
            {
                physical.SendContractManifest(new ProtocolV2ContractManifest(2, []));
            }
            else
            {
                reverse.SendPacket(Frame(context, FrameType.Request, 2));
                while (physical.QueuedSendBytes != 128)
                    await Task.Delay(1, ct);
            }
            physical.SendPacket(Frame(context, FrameType.Response, 3));
            output.Reader.AdvanceTo(initial.Buffer.End);

            var seen = 0;
            for (var i = 0; i < 17; i++)
            {
                var read = await output.Reader.ReadAsync(ct);
                try
                {
                    var (type, id) = SingleFrame(read.Buffer);
                    if (type == FrameType.Response)
                    {
                        Require(id == 3 + 2 * seen);
                        if (++seen < 16)
                            physical.SendPacket(Frame(context, FrameType.Response, (ulong)(3 + 2 * seen)));
                    }
                    else
                    {
                        Require(seen is > 0 and <= 8);
                        Require(ordinary ? type == FrameType.ContractManifest && id == 0 : type == FrameType.Request && id == 2);
                    }
                }
                finally { output.Reader.AdvanceTo(read.Buffer.End); }
            }
            if (reverse is not null)
                await reverse.FlushSendQueueAsync(ct);
            await physical.FlushSendQueueAsync(ct);
            Require(seen == 16 && physical.QueuedSendBytes == 0 && (reverse is null || reverse.QueuedSendBytes == 0));
        }
        finally { await output.Reader.CompleteAsync(); }
    }

    [Test]
    [Arguments(32, 64)]
    [Arguments(48, 64)]
    [Arguments(48, 2048)]
    public async Task ReverseAdmissionAndFlushAdvanceWhilePhysicalRepliesRefill(int initial, int requestBytes)
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(4096);
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var physical = Physical(context, output.Writer);
        await using var reverse = Reverse(physical, context);
        var next = 1;
        const int replacements = 80;
        var admissions = new List<Task>();
        try
        {
            for (var i = 0; i < initial; i++)
                physical.SendPacket(Reply());
            var first = await output.Reader.ReadAsync(ct);
            Require(physical.QueuedSendBytes == initial * 64);

            reverse.SendPacket(Frame(context, FrameType.Request, 2, requestBytes));
            var fence = reverse.FlushSendQueueAsync(ct);
            while (physical.CaptureBackpressuredSendDrain().IsCompleted)
                await Task.Delay(1, ct);

            var replies = 0;
            var requestSeen = false;
            for (var i = 0; i < initial + replacements + 1; i++)
            {
                var read = i == 0 ? first : await output.Reader.ReadAsync(ct);
                try
                {
                    var (type, id) = SingleFrame(read.Buffer);
                    if (type == FrameType.Response)
                    {
                        Require((id & 1) == 1);
                        if (++replies <= replacements)
                        {
                            // Refill before releasing the write. The 32-frame
                            // case always had synchronous response capacity.
                            if (initial == 32)
                                physical.SendPacket(Reply());
                            else
                                admissions.Add(physical.SendPacketWithBackpressureAsync(Reply(), ct).AsTask());
                        }
                    }
                    else
                    {
                        Require(type == FrameType.Request && id == 2 && !requestSeen);
                        Require(replies <= initial + 8 && !fence.IsCompleted);
                        requestSeen = true;
                    }
                    Require(physical.QueuedSendBytes <= 3072);
                }
                finally { output.Reader.AdvanceTo(read.Buffer.End); }
            }
            await Task.WhenAll(admissions).WaitAsync(ct);
            await fence;
            await physical.FlushSendQueueAsync(ct);
            Require(requestSeen && replies == initial + replacements);
            Require(physical.QueuedSendBytes == 0 && reverse.QueuedSendBytes == 0);
        }
        finally { await output.Reader.CompleteAsync(); }

        IRpcByteBufferWriter Reply()
        {
            var frame = Frame(context, FrameType.Response, (ulong)next);
            next += 2;
            return frame;
        }
    }

    private static (FrameType, int) SingleFrame(ReadOnlySequence<byte> buffer)
    {
        var bytes = buffer.ToArray();
        Require(bytes.Length == ProtocolV3Constants.HeaderBytes + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));
        return ((FrameType)bytes[1], (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8)));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task CanceledRequestPairsCannotKeepAStreamOrFenceWaiting(bool reversed, bool stream)
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(4096);
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var physical = Physical(context, output.Writer);
        await using var reverse = Reverse(physical, context);
        var sender = reversed ? reverse : physical;
        var first = reversed ? 2 : 1;
        var next = first + 2;
        const int pairs = 64;
        var sent = new List<(FrameType, int)>();
        try
        {
            sender.SendPacket(Frame(context, FrameType.Request, (ulong)first));
            var initial = await output.Reader.ReadAsync(ct);
            if (stream)
            {
                sender.SendPacket(Frame(context, FrameType.StreamData, (ulong)first, 32));
                sender.SendPacket(Frame(context, FrameType.StreamComplete, (ulong)first, 32));
            }
            SendPair();
            var fence = sender.FlushSendQueueAsync(ct);
            SendPair();
            output.Reader.AdvanceTo(initial.Buffer.End);

            var canceled = 0;
            var advanced = false;
            for (var i = 0; i < pairs * 2 + (stream ? 2 : 0); i++)
            {
                var read = await output.Reader.ReadAsync(ct);
                try
                {
                    var bytes = read.Buffer.ToArray();
                    Require(bytes.Length == ProtocolV3Constants.HeaderBytes +
                        BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));
                    var type = (FrameType)bytes[1];
                    var id = (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8));
                    sent.Add((type, id));
                    if (type == FrameType.StreamComplete || (type == FrameType.Cancel && id == first + 2))
                        Require(!fence.IsCompleted);
                    if (type == FrameType.Cancel)
                    {
                        // Keep two dependent pairs outstanding. Sample the actual
                        // receipt while the physical writer is still blocked.
                        if (++canceled <= pairs - 2)
                        {
                            advanced |= fence.IsCompletedSuccessfully;
                            SendPair();
                        }
                    }
                }
                finally { output.Reader.AdvanceTo(read.Buffer.End); }
            }
            await fence;
            await sender.FlushSendQueueAsync(ct);
            Require(canceled == pairs && advanced);
            for (var id = first + 2; id < next; id += 2)
                Before(sent, (FrameType.Request, id), (FrameType.Cancel, id));
            if (stream)
                Before(sent, (FrameType.StreamData, first), (FrameType.StreamComplete, first));
            Require(physical.QueuedSendBytes == 0 && reverse.QueuedSendBytes == 0);
        }
        finally { await output.Reader.CompleteAsync(); }

        void SendPair()
        {
            sender.SendPacket(Frame(context, FrameType.Request, (ulong)next, 64));
            sender.SendCancelAsync(next, ProtocolV2CancelReason.UserCancellation);
            next += 2;
        }
    }

    [Test]
    public async Task ReverseFenceWaitsForTheLastStagedCancelToFlush()
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(4096);
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var physical = Physical(context, output.Writer);
        await using var reverse = Reverse(physical, context);
        try
        {
            reverse.SendPacket(Frame(context, FrameType.Request, 2));
            var first = await output.Reader.ReadAsync(ct);
            Require(SingleFrame(first.Buffer) == (FrameType.Request, 2));
            // This is the entire remaining request prefix. Its byte snapshot
            // includes the Cancel, so the allowance outlasts the Request.
            reverse.SendPacket(Frame(context, FrameType.Request, 4));
            reverse.SendCancelAsync(4, ProtocolV2CancelReason.UserCancellation);
            var fence = reverse.FlushSendQueueAsync(ct);
            output.Reader.AdvanceTo(first.Buffer.End);

            var second = await output.Reader.ReadAsync(ct);
            Require(SingleFrame(second.Buffer) == (FrameType.Request, 4));
            output.Reader.AdvanceTo(second.Buffer.End);
            var cancel = await output.Reader.ReadAsync(ct);
            Require(SingleFrame(cancel.Buffer) == (FrameType.Cancel, 4));
            // Wait for the logical pump to finish its turn while the
            // physical writer still lacks the receipt for this Cancel.
            while (!reverse.HasPendingSendPumpIdleWait && !fence.IsCompleted)
                await Task.Delay(1, ct);
            Require(!fence.IsCompleted);
            output.Reader.AdvanceTo(cancel.Buffer.End);
            await fence;
            Require(physical.QueuedSendBytes == 0 && reverse.QueuedSendBytes == 0);
        }
        finally { await output.Reader.CompleteAsync(); }
    }

    [Test]
    public async Task PhysicalCancelsOvertakeOnlyUnrelatedQueuedRequests()
    {
        using var context = Context(1024);
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer);
        await using var physical = Physical(context, gate);
        await using var reverse = physical.OpenReverseTransport()!;
        try
        {
            physical.SendPacket(Frame(context, FrameType.Request, 1));
            await gate.FirstFlushEntered.Task.WaitAsync(Limit);
            // A binding transaction must not satisfy the dependency on Request 3.
            physical.SendPacket(Frame(context, ContractBindingWire.Bind, 3));
            physical.SendPacket(Frame(context, FrameType.Request, 3));
            physical.SendPacket(Frame(context, FrameType.Request, 5));
            physical.SendCancelAsync(3, ProtocolV2CancelReason.UserCancellation);
            physical.SendWindowUpdate(1, 0, 100);
            physical.SendCancelAsync(1, ProtocolV2CancelReason.UserCancellation);
        }
        finally { gate.Release(); }
        await physical.FlushSendQueueAsync().AsTask().WaitAsync(Limit);
        var sent = await ReadAsync(output.Reader);
        Require(sent is [(FrameType.Request, 1), (FrameType.WindowUpdate, 1), (FrameType.Cancel, 1),
            (ContractBindingWire.Bind, 3), (FrameType.Request, 3), (FrameType.Cancel, 3), (FrameType.Request, 5)]);
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GoAwaySupersedesOnlyStagedSnapshotsInItsOwnDirection(bool retireReverse)
    {
        using var guard = new CancellationTokenSource(Limit);
        var ct = guard.Token;
        using var context = Context(4096);
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer);
        await using var physical = Physical(context, gate);
        await using var reverse = Reverse(physical, context);
        Task goAway;
        try
        {
            // Already selected by the physical writer, but not yet flushed.
            physical.SendContractManifest(new ProtocolV2ContractManifest(1, []));
            await gate.FirstFlushEntered.Task.WaitAsync(ct);
            var first = physical.QueuedSendBytes;
            physical.SendContractManifest(new ProtocolV2ContractManifest(2, []));
            reverse.SendContractManifest(new ProtocolV2ContractManifest(3, []));
            while (physical.QueuedSendBytes != first * 3)
                await Task.Delay(1, ct);

            // Cancel will stage the normal queue through Request 3 before
            // the next control (GoAway) is selected by the physical pump.
            physical.SendPacket(Frame(context, FrameType.Request, 3));
            physical.SendCancelAsync(3, ProtocolV2CancelReason.UserCancellation);
            var beforeGoAway = physical.QueuedSendBytes;
            var retiring = retireReverse ? reverse : physical;
            goAway = retiring.SendGoAwayAsync(0, SharpLinkErrorCode.Unavailable, "retire", ct).AsTask();
            while (physical.QueuedSendBytes == beforeGoAway)
                await Task.Delay(1, ct);
        }
        finally { gate.Release(); }

        await goAway.WaitAsync(ct);
        await reverse.FlushSendQueueAsync(ct);
        await physical.FlushSendQueueAsync(ct);
        var sent = await ReadAsync(output.Reader);
        var expectedGoAway = retireReverse ? ReversePeerTransport.ReverseGoAway : FrameType.GoAway;
        var expectedUpdate = retireReverse ? FrameType.ContractManifest : ReversePeerTransport.ReverseManifest;
        Require(sent.SequenceEqual([(FrameType.ContractManifest, 0), (expectedGoAway, 0),
            (expectedUpdate, 0), (FrameType.Request, 3), (FrameType.Cancel, 3)]));
        Require(physical.QueuedSendBytes == 0 && reverse.QueuedSendBytes == 0);
        await output.Reader.CompleteAsync();
    }

    [Test]
    [Arguments(1)]
    [Arguments(1024)]
    public async Task EmptySmallQueuesStillAcceptOneOversizedPeerFrame(int budget)
    {
        using var context = Context(budget);
        var output = new Pipe();
        await using var physical = Physical(context, output.Writer);
        await using var reverse = Reverse(physical, context);
        await reverse.SendPacketAndFlushAsync(Frame(context, FrameType.Request, 2, budget + 64))
            .AsTask().WaitAsync(Limit);
        Require(await ReadAsync(output.Reader) is [(FrameType.Request, 2)]);
        Require(physical.QueuedSendBytes == 0 && reverse.QueuedSendBytes == 0);
        await output.Reader.CompleteAsync();
    }

    [Test]
    public async Task FailedPhysicalFlushReleasesAllReverseOwnersAndFence()
    {
        using var guard = new CancellationTokenSource(Limit);
        using var context = Context(1024);
        var output = new Pipe();
        var gate = new GatePipeWriter(output.Writer) { FailOnRelease = true };
        await using var physical = Physical(context, gate);
        await using var reverse = Reverse(physical, context);
        var normal = reverse.SendPacketAndFlushAsync(Frame(context, FrameType.Request, 2)).AsTask();
        Task control, reply, fence;
        try
        {
            await gate.FirstFlushEntered.Task.WaitAsync(guard.Token);
            reply = reverse.SendPacketAndFlushAsync(Frame(context, FrameType.Response, 4)).AsTask();
            control = reverse.SendPacketAndFlushAsync(Frame(context, FrameType.WindowUpdate, 6)).AsTask();
            fence = reverse.FlushSendQueueAsync().AsTask();
            while (physical.QueuedSendBytes != 3 * 64)
                await Task.Delay(1, guard.Token);
            Require(!normal.IsCompleted && !control.IsCompleted && !reply.IsCompleted && !fence.IsCompleted);
        }
        finally { gate.Release(); }
        foreach (var send in new[] { normal, control, reply, fence })
        {
            try { await send.WaitAsync(guard.Token); }
            catch (SharpLinkException) { continue; }
            throw new InvalidOperationException("A failed physical flush was reported as successful.");
        }
        Require(physical.QueuedSendBytes == 0 && reverse.QueuedSendBytes == 0);
        await output.Reader.CompleteAsync();
    }

    private static SharpLinkRuntimeContext Context(int budget)
        => new SharpLinkRuntimeContextBuilder().Configure(options =>
        {
            options.PerformanceProfile = SharpLinkPerformanceProfile.LowLatency;
            options.FlowControl.MaxSendQueueBytes = budget;
        }).Build(includeGeneratedAssemblyCatalog: false);

    private static RpcSession Physical(SharpLinkRuntimeContext context, PipeWriter output)
    {
        var transport = RpcSessionTestFixture.Transport("peer-send", PipeReader.Create(Stream.Null), output);
        var physical = new RpcSession(transport, RpcSessionTestFixture.ClientOptions(context));
        physical.OfferPeerRpc([]);
        RpcSessionTestFixture.CompleteHandshake(physical, ProtocolV2Capabilities.PeerBidirectionalRpc);
        return physical;
    }

    private static RpcSession Reverse(RpcSession physical, SharpLinkRuntimeContext context)
    {
        var reverse = new RpcSession(physical.OpenReverseTransport()!, RpcSessionTestFixture.ServerOptions(context));
        RpcSessionTestFixture.CompleteHandshake(reverse);
        return reverse;
    }

    private static IRpcByteBufferWriter Frame(SharpLinkRuntimeContext context, FrameType type, ulong id, int size = 64)
    {
        var writer = context.Buffers.Rent();
        using (writer.BeginPacketScope(type, ProtocolV2FrameFlags.None, id))
        {
            var length = size - ProtocolV3Constants.HeaderBytes;
            writer.GetSpan(length)[..length].Clear();
            writer.Advance(length);
        }
        return writer;
    }

    private static async Task<List<(FrameType, int)>> ReadAsync(PipeReader reader)
    {
        var read = await reader.ReadAsync().AsTask().WaitAsync(Limit);
        var bytes = read.Buffer.ToArray();
        reader.AdvanceTo(read.Buffer.End);
        var frames = new List<(FrameType, int)>();
        for (var offset = 0; offset < bytes.Length;)
        {
            frames.Add(((FrameType)bytes[offset + 1], (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset + 8))));
            offset += ProtocolV3Constants.HeaderBytes + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4));
        }
        return frames;
    }

    private static void Before(List<(FrameType, int)> sent, (FrameType, int) first, (FrameType, int) second)
        => Require(sent.IndexOf(first) >= 0 && sent.IndexOf(first) < sent.IndexOf(second));

    private static void Require(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? check = null)
    {
        if (!condition)
            throw new InvalidOperationException(check);
    }
}
