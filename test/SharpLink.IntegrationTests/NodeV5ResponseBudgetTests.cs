using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static NodeLimits ReplyLimits() => new()
    {
        SendBytes = 192,
        ControlReserve = 64,
        ResponseReserve = 64,
        MaxPayloadBytes = 4096,
        MaxRoutes = 5
    };

    private static async Task<PeerSession> OpenBudgetPeerAsync(SharpLinkNode node, WirePeer wire, CancellationToken ct)
    {
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(18), node.Limits.MaxPayloadBytes);
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(1, 0, 0, hello);
        (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(1, 0, 3, []);
        return await opening.WaitAsync(ct);
    }

    [Test]
    public async Task OversizedBindingAndSchemaRepliesLeaveRoutesAndSessionUsable()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe();
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(ReplyLimits())
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies)))
            .AllowAnonymous("wire").AllowDiscovery("wire").Build();
        var probe = new QuotaProbe();
        probe.Resume[3].SetResult();
        await using var large = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        await using var small = await node.CreateServiceAsync<IJsonQuotaProbe>(probe, Expose.On("wire"), ct);
        await using var gateway = await node.CreateServiceAsync<IJsonGateway>(new JsonGateway(), Expose.On("wire"), ct);
        await using var output = await node.CreateServiceAsync<INodeV5OutputLifecycle>(new OutputLifecycle(), Expose.On("wire"), ct);
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var counter = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var contract = node.ResolveContract(typeof(IJsonQuotaProbe)).Contract;
        var method = contract.Methods.Single();
        // The five-method reply is 16 + 8 + 5*24 = 144, above B-C = 128.
        byte[] capacity = [9, 0, 0, 0, 9, 0, 0, 0];
        await wire.WriteAsync(2, 1, 1, WireView(counter.ContractId, counter.Methods.ToArray()));
        (await wire.ReadAsync(3, 1, 1)).End(capacity);
        const long schema = 0x01304D4843534C53;
        foreach (byte operation in new byte[] { 8, 9 })
        {
            await wire.QueryAsync(1, operation, operation, [.. I64(schema), .. I64(operation == 8 ? 0 : contract.ContractId)]);
            (await wire.ReadAsync(16, 1, operation)).End([operation, 0, 8, 0, 0, 0, .. capacity]);
        }
        // Exact first slot, first generation. Even allocating and recycling
        // the failed grant would change this value.
        await wire.WriteAsync(2, 1, 2, WireView(contract.ContractId, method));
        (await wire.ReadAsync(3, 1, 2)).End([.. new byte[8], .. MethodBytes(method), .. I64(0x1000001)]);
        await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(3)]);
        (await wire.ReadAsync(5, 1, 1)).End([.. new byte[8], .. I32(3)]);
        await wire.WriteAsync(14, 1, 3, [42]);
        (await wire.ReadAsync(15, 1, 3)).End([42]);
        Check(peer.IsActive && probe.Started[3].Task.IsCompletedSuccessfully, "The small contract did not execute.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FullWriterKeepsReadingAndFlushesAcceptedRepliesBeforeDrained(bool drain)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var requests = new Pipe();
        var replies = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(replies, requests);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(ReplyLimits())
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(requests, replies))).AllowAnonymous("wire").Build();
        await using var service = await node.CreateServiceAsync<INodeV5Counter>(new Counter(1), Expose.On("wire"), ct);
        var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
        var add = contract.Methods.Single(m => m.Name == "Add");
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var reverse = peer.SetResponseCompressionAsync(false, ct).AsTask();
        (await wire.ReadAsync(16, 0, 1)).End([6, 0, 9, 0, 0, 0, .. I64(1), 0]);
        byte[] challenge = Enumerable.Range(0, 176).Select(i => (byte)i).ToArray();
        await wire.WriteAsync(14, 1, 1, challenge);
        var held = await remote.Input.ReadAtLeastAsync(192, ct);
        const int count = 33;
        try
        {
            Check(held.Buffer.Length == 192, "Expected one blocked Pong holding the entire write budget.");
            if (drain)
            {
                for (int id = 1; id <= count; id++)
                    await wire.WriteAsync(4, 1, id, I64(0x1000001));
            }
            else await wire.WriteAsync(2, 1, 1, WireView(contract.ContractId, add));
            await wire.WriteAsync(14, 1, 2, [42, 0, 255]);
            await wire.QueryAsync(0, 1, 6, [.. new byte[8], .. I64(1)]);
            Check(await reverse.WaitAsync(ct) == 1 && peer.IsActive, "Waiting for send capacity blocked the reader.");
            if (drain)
            {
                await wire.WriteAsync(10, 0, 0, I64(0));
                while (peer.State == PeerSessionState.Active) await Task.Delay(1, ct);
                Check(peer.State == PeerSessionState.Draining, "The blocked writer closed a draining session.");
            }
        }
        finally { remote.Input.AdvanceTo(held.Buffer.Start); }
        (await wire.ReadAsync(15, 1, 1)).End(challenge);
        (await wire.ReadAsync(15, 1, 2)).End([42, 0, 255]);
        if (!drain)
        {
            (await wire.ReadAsync(3, 1, 1)).End([.. new byte[8], .. MethodBytes(add), .. I64(0x1000001)]);
            await wire.WriteAsync(4, 1, 1, [.. I64(0x1000001), .. I64(100_000_000), 0, 0, .. I32(41)]);
            (await wire.ReadAsync(5, 1, 1)).End([.. new byte[8], .. I32(42)]);
            return;
        }
        var closing = peer.InitiateGoAwayAsync(ct).AsTask();
        int rejected = 0;
        bool boundary = false;
        while (!boundary || rejected != count)
        {
            var packet = await remote.Input.ReadAtLeastAsync(16, ct);
            byte kind = packet.Buffer.Slice(1, 1).FirstSpan[0];
            remote.Input.AdvanceTo(packet.Buffer.Start);
            if (kind == 10 && !boundary)
            {
                (await wire.ReadAsync(10, 1, 0)).End(I64(count));
                boundary = true;
            }
            else (await wire.ReadAsync(5, 1, ++rejected)).End([22, 0, 0, 0, 0, 0, 0, 0]);
        }
        (await wire.ReadAsync(11, 1, 0)).End([]);
        await wire.WriteAsync(11, 0, 0, []);
        await closing.WaitAsync(ct);
    }

    [Test]
    public async Task DelayedEncodingRespectsTheHardLimitAndControlBurst()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var writer = new PeerWriter(pipe.Writer, ReplyLimits(), 4096);
        var full = writer.Send(new(PeerOp.Ping, 0, 1, new byte[176]));
        var pump = writer.RunAsync(ct);
        var held = await pipe.Reader.ReadAtLeastAsync(192, ct);
        int encoded = 0;
        byte[] Encode()
        {
            Interlocked.Increment(ref encoded);
            return new byte[112];
        }
        await ExpectAsync<SharpLinkException>(() => writer.SendWhenReady(PeerOp.Response, 1, 2, 113, Encode),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted && e.DetailCode == 9);
        var reply = writer.SendWhenReady(PeerOp.Response, 1, 2, 112, Encode);
        var refusal = writer.SendError(1, 3, new SharpLinkException(SharpLinkErrorCode.ResourceExhausted,
            SharpLinkErrorDetails.ResourceExhausted.AdmissionRate, "Busy."), admission: true);
        var cancelled = writer.SendControl(PeerFrame.Credit(1, 4, 1, 2), new CancellationToken(true));
        var controls = Enumerable.Range(1, 48).Select(id => writer.SendControl(new(PeerOp.Cancel, 0, id, []))).ToArray();
        Check(writer.ResidentBytes == 192 && encoded == 0 && !reply.IsCompleted,
            "A deferred message was materialized before it could fit.");
        pipe.Reader.AdvanceTo(held.Buffer.End);
        await full.WaitAsync(ct);
        int seen = 0;
        for (int i = 0; i < controls.Length + 2; i++)
        {
            var packet = await pipe.Reader.ReadAtLeastAsync(16, ct);
            Check(writer.ResidentBytes <= 192, "Admitting a waiter exceeded the byte limit.");
            if (packet.Buffer.Slice(1, 1).FirstSpan[0] == (byte)PeerOp.Response && encoded == 1 && !reply.IsCompleted)
                Check(writer.ResidentBytes >= 128, "The blocked full-size reply lost its reservation.");
            pipe.Reader.AdvanceTo(packet.Buffer.Start);
            var frame = await PeerFrame.ReadAsync(pipe.Reader, 4096, ct);
            if (frame.Kind == PeerOp.Cancel) Check(frame.Id == ++seen, "Control FIFO was lost.");
            else if (frame.Id == 2)
                Check(frame.Kind == PeerOp.Response && frame.Size == 128 && seen is > 0 and <= 32,
                    "Sustained controls starved an eligible reply.");
            else Check(frame.Id == 3 && frame.Kind == PeerOp.Response && PeerFrame.IsAdmissionRefusal(frame.Body),
                "The admission marker was lost while waiting.");
        }
        await Task.WhenAll(controls.Append(reply).Append(refusal)).WaitAsync(ct);
        await ExpectAsync<OperationCanceledException>(() => cancelled.WaitAsync(ct), _ => !ct.IsCancellationRequested);
        Check(encoded == 1 && writer.ResidentBytes == 0 && seen == controls.Length, "The writer leaked capacity.");
        await guard.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump, _ => true);
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShutdownFailsBoundedWaitersWithoutEncodingOrChargingThem(bool timeout)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limits = ReplyLimits();
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var writer = new PeerWriter(pipe.Writer, limits, 4096, clock);
        var full = writer.Send(new(PeerOp.Ping, 0, 1, new byte[176]));
        var pump = writer.RunAsync(stop.Token);
        var held = await pipe.Reader.ReadAtLeastAsync(192, ct);
        int encoded = 0;
        Task Queue(int id) => writer.SendWhenReady(PeerOp.Response, 1, id, 8, () =>
        {
            Interlocked.Increment(ref encoded);
            return new byte[8];
        });
        var replies = Enumerable.Range(1, PeerWriter.MaxProgressWaitersPerLane).Select(Queue).ToArray();
        await ExpectAsync<SharpLinkException>(() => Queue(replies.Length + 1),
            e => e.Code == SharpLinkErrorCode.ResourceExhausted && e.DetailCode == 9);
        var control = writer.SendControl(new(PeerOp.Drained, 1, 0, []));
        Check(!control.IsCompleted && writer.ResidentBytes == limits.SendBytes,
            "Response pressure exhausted control waiters or overran the budget.");
        if (timeout)
        {
            while (!clock.HasActiveTimerAt(limits.SendTimeout.Ticks)) await Task.Delay(1, ct);
            clock.Advance(limits.SendTimeout);
        }
        else await stop.CancelAsync();
        await ExpectAsync<OperationCanceledException>(() => pump.WaitAsync(ct), _ => !ct.IsCancellationRequested);
        await ExpectAsync<RpcDeliveryException>(() => full.WaitAsync(ct), e => e.OutcomeUnknown);
        await ExpectAsync<RpcDeliveryException>(() => Task.WhenAll(replies.Append(control)).WaitAsync(ct),
            e => !e.OutcomeUnknown);
        Check(replies.Append(control).All(t => t.Exception?.InnerException is RpcDeliveryException { OutcomeUnknown: false })
            && encoded == 0 && writer.ResidentBytes == 0, "A waiter survived shutdown or reached the pipe.");
        await ExpectAsync<SharpLinkException>(() => Queue(1), e => e.Code == SharpLinkErrorCode.Unavailable);
        pipe.Reader.AdvanceTo(held.Buffer.End);
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }
}
