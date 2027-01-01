using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task ReplenishingRepliesAtEveryFlushPreservesByteFairnessAndPhysicalOwnership()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var limits = new NodeLimits { SendBytes = 8192, ControlReserve = 128, ResponseReserve = 128 };
        var writer = new PeerWriter(pipe.Writer, limits, 128);
        var pool = new CountingPayloadPool();
        PeerOp[] kinds = [PeerOp.Ping, PeerOp.Response, PeerOp.Request, PeerOp.Item];
        int[] sizes = [24, 32, 128, 64];
        // One fresh control per batch. Keep all three business lanes runnable
        // even if the entire next batch were taken from just one of them.
        int[] depth = [1, 31, 16, 16];
        Queue<Task>[] pending = [new(), new(), new(), new()];
        var issued = new int[4];
        var seen = new int[4];
        var served = new int[4];
        var last = new int[4];
        var longest = new int[4];
        int resident = 0, position = 0, maxLead = 0;
        const int total = 100_000;
        int leftToIssue = total;

        void QueueFrame(int lane)
        {
            var id = ++issued[lane];
            var body = sizes[lane] - 16;
            if (lane == 2)
            {
                var buffer = pool.Rent(body - 18);
                buffer.GetSpan(body - 18)[..(body - 18)].Fill((byte)id);
                buffer.Advance(body - 18);
                using var owner = new PeerPayload(pool, buffer);
                pending[lane].Enqueue(writer.Send(new(kinds[lane], 0, id, new byte[18], owner)));
            }
            else pending[lane].Enqueue(writer.Send(new(kinds[lane], 0, id, new byte[body])));
            resident += sizes[lane];
            --leftToIssue;
        }

        Task? pump = null;
        SequencePosition? held = null;
        var receipts = new List<Task>(16);
        try
        {
            for (int lane = 0; lane < depth.Length; ++lane)
                for (int i = 0; i < depth[lane]; ++i) QueueFrame(lane);
            pump = writer.RunAsync(ct);
            while (position < total)
            {
                var read = await pipe.Reader.ReadAsync(ct);
                held = read.Buffer.End;
                var bytes = read.Buffer.ToArray();
                Check(writer.ResidentBytes == resident && pool.Returns == seen[2],
                    "A pending flush lost its reservation or returned a request lease early.");
                var returned = seen[2];
                bool replenish = leftToIssue != 0;
                receipts.Clear();
                for (int offset = 0; offset < bytes.Length;)
                {
                    int lane = bytes[offset + 3];
                    int size = 16 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4));
                    long id = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset + 8));
                    Check(bytes[offset + 1] == (byte)kinds[lane] && size == sizes[lane] && id == ++seen[lane],
                        "A lane changed size, lost a frame or violated FIFO.");
                    if (lane == 2)
                        Check(!bytes.AsSpan(offset + 34, size - 34).ContainsAnyExcept((byte)id), "A lease changed in flight.");
                    receipts.Add(pending[lane].Dequeue());
                    ++position;
                    if (replenish)
                    {
                        longest[lane] = Math.Max(longest[lane], position - last[lane]);
                        last[lane] = position;
                        served[lane] += size;
                        int lead = Math.Max(served[1], Math.Max(served[2], served[3])) -
                            Math.Min(served[1], Math.Min(served[2], served[3]));
                        Check(lead <= 128, "Sustained replies displaced more than one maximum-size frame.");
                        maxLead = Math.Max(maxLead, lead);
                        QueueFrame(lane);
                    }
                    offset += size;
                }
                Check(receipts.Count == 16 && receipts.All(t => !t.IsCompleted) && writer.ResidentBytes == resident &&
                    pool.Returns == returned,
                    "A blocked batch released its receipts, charge or leases.");
                pipe.Reader.AdvanceTo(read.Buffer.End);
                held = null;
                foreach (var receipt in receipts) await receipt.WaitAsync(ct);
                resident -= bytes.Length;
                Check(writer.ResidentBytes == resident && pool.Returns == seen[2],
                    "Flush completion disagreed with the byte or lease ledger.");
            }

            // At equal byte service, a 128-byte request can be passed by at
            // most five 32-byte replies and three 64-byte items (including ties).
            // The same calculation for either smaller lane permits four passes.
            // Each interval can additionally include one control frame.
            Check(longest[0] == 16 && longest[1] is > 0 and <= 6 && longest[2] is > 0 and <= 10 &&
                longest[3] is > 0 and <= 6, $"Longest gaps between lane turns: {string.Join(",", longest)}.");
            Check(position == total && issued.SequenceEqual(seen) && resident == 0 &&
                pending.All(queue => queue.Count == 0), "The writer did not drain exactly the submitted workload.");
            Console.WriteLine($"RFC511 replenished frames={position} maxBusinessLeadBytes={maxLead} " +
                $"maxFrameGaps(Ping,Response,Request,Item)={string.Join(",", longest)} " +
                $"returnedRequestLeases={pool.Returns} residentBytes={writer.ResidentBytes}");
            await guard.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(TimeSpan.FromSeconds(5)), _ => true);
        }
        finally
        {
            await DrainWriterAsync(writer, pipe, guard, pump, held, receipts.Concat(pending.SelectMany(queue => queue)));
        }
    }

    private static async Task DrainWriterAsync(PeerWriter writer, Pipe pipe, CancellationTokenSource guard,
        Task? pump, SequencePosition? held, IEnumerable<Task> receipts)
    {
        await guard.CancelAsync();
        // A failure while filling the first batch still needs the pump's FailPending.
        pump ??= writer.RunAsync(guard.Token);
        if (held is { } end) pipe.Reader.AdvanceTo(end);
        await pipe.Reader.CompleteAsync();
        await ObserveAfterCancellationAsync(receipts.Prepend(pump));
        await pipe.Writer.CompleteAsync();
    }

    private static async Task ObserveAfterCancellationAsync(IEnumerable<Task> pending)
    {
        // Observe each fault independently, even if a regression strands another
        // receipt. Bound teardown without replacing the original test failure.
        await Task.WhenAll(pending.Select(ObserveAsync)).WaitAsync(TimeSpan.FromSeconds(5))
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        static async Task ObserveAsync(Task task) => await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StopBetweenReservationAndPublicationFailsNewWaitQueuesAndRefundsLateReply(bool observerFails)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        using var resume = new ManualResetEventSlim();
        var ct = guard.Token;
        var reserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipe = new Pipe();
        var writer = new PeerWriter(pipe.Writer, ReplyLimits(), 4096);
        var pump = writer.RunAsync(stop.Token);
        var failure = new InvalidOperationException("Observer failed.");
        var publishing = Task.Run(() => writer.SendReply(new(PeerOp.Response, 1, 1, new byte[112]), () =>
        {
            reserved.SetResult();
            resume.Wait(ct);
            if (observerFails) throw failure;
        }), ct);
        int encoded = 0;
        byte[] Encode()
        {
            Interlocked.Increment(ref encoded);
            return new byte[112];
        }

        Task reply = Task.CompletedTask, control = Task.CompletedTask, late = Task.CompletedTask;
        SequencePosition? held = null;
        try
        {
            await reserved.Task.WaitAsync(ct);
            // The unpublished response owns the entire response allowance.
            // Both recipes must wait even though the physical writer is idle.
            reply = writer.SendWhenReady(PeerOp.Response, 1, 2, 112, Encode);
            control = writer.SendWhenReady(PeerOp.Pong, 1, 3, 112, Encode);
            Check(writer.ResidentBytes == 128 && !reply.IsCompleted && !control.IsCompleted,
                "An unpublished response lost capacity to a waiting recipe.");
            await stop.CancelAsync();
            await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            foreach (var waiter in new[] { reply, control })
                await ExpectAsync<RpcDeliveryException>(() => waiter.WaitAsync(ct), error => !error.OutcomeUnknown);
            Check(encoded == 0 && !publishing.IsCompleted, "Stopping an idle pump ran a deferred encoder.");
            resume.Set();

            if (observerFails)
                await ExpectAsync<InvalidOperationException>(() => publishing.WaitAsync(ct), error => ReferenceEquals(error, failure));
            else
                await ExpectAsync<SharpLinkException>(() => publishing.WaitAsync(ct), error => error.Code == SharpLinkErrorCode.Unavailable);
            await ExpectAsync<SharpLinkException>(() =>
            {
                late = writer.Send(new(PeerOp.Ping, 0, 4, []));
                return late.WaitAsync(ct);
            }, error => error.Code == SharpLinkErrorCode.Unavailable);
            if (pipe.Reader.TryRead(out var read)) held = read.Buffer.End;
            Check(writer.ResidentBytes == 0 && held is null, "A late reply leaked or revived the stopped writer.");
        }
        finally
        {
            resume.Set();
            await DrainWriterAsync(writer, pipe, stop, pump, held, [publishing, reply, control, late]);
        }
    }
}
