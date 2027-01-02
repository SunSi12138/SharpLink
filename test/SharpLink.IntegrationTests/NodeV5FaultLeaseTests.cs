using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    // A pipe may keep its final segment until both ends close. Record each physical
    // rental separately so two returns of one segment cannot hide another's leak.
    private sealed class SegmentLedger : MemoryPool<byte>
    {
        private sealed class Segment(int size) : IMemoryOwner<byte>
        {
            internal int Returns;
            public Memory<byte> Memory { get; } = new byte[size];
            public void Dispose() => Interlocked.Increment(ref Returns);
        }

        private readonly List<Segment> _rents = [];
        public override int MaxBufferSize => int.MaxValue;
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            var segment = new Segment(Math.Max(32, minBufferSize));
            lock (_rents) _rents.Add(segment);
            return segment;
        }

        internal void Verify()
        {
            lock (_rents)
            {
                Check(_rents.Count > 0, "The transport never borrowed a segment.");
                for (int i = 0; i < _rents.Count; ++i)
                    Check(_rents[i].Returns == 1, $"Segment {i} of {_rents.Count} returned {_rents[i].Returns} times.");
            }
        }

        protected override void Dispose(bool disposing) { }
    }

    [Test]
    [Arguments("handshake")]
    [Arguments("stream")]
    [Arguments("deadline")]
    public async Task SessionFaultReturnsEachTransportSegmentAndBusinessWriter(string fault)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var ingress = new SegmentLedger();
        using var egress = new SegmentLedger();
        var incoming = new Pipe(new PipeOptions(ingress, pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var outgoing = new Pipe(new PipeOptions(egress));
        var clock = new ManualTimeProvider();
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock).Build();
        var buffers = runtime.Buffers;
        await using (var remote = new DrainPipe(outgoing, incoming))
        {
            await using var node = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime)
                .UseLimits(new() { CallTimeout = TimeSpan.FromSeconds(2) })
                .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
            var wire = new WirePeer(remote, ct);
            var instance = new Counter(42);
            var activations = 0;
            await using var service = await node.CreateServiceAsync<INodeV5Counter>(_ =>
            {
                Interlocked.Increment(ref activations);
                return instance;
            }, RpcLifetime.Singleton, Expose.On("wire"), ct);
            var contract = node.ResolveContract(typeof(INodeV5Counter)).Contract;
            if (fault == "handshake")
            {
                await node.StartAsync(ct);
                var opening = node.OpenSessionAsync("wire", ct);
                byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0];
                (await wire.ReadAsync(0, 0, 0)).End(hello);
                await wire.WriteAsync(1, 0, 0, hello);
                (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
                await BindInboundAsync(wire, contract, nameof(INodeV5Counter.Count));
                // The route is provisional. Send the same valid request as the
                // stream case in place of the remote Ready control.
                await wire.WriteAsync(4, 1, 1, CountRequest());
                await ExpectAsync<SharpLinkException>(() => opening.WaitAsync(ct),
                    error => error.Code == SharpLinkErrorCode.ProtocolViolation);
                Check(activations == 0 && instance.Produced == 0 && node.RegisteredSessionCount == 0 &&
                    buffers.RetainedCountForTests == 0, "Negotiation dispatched work or rented a business writer.");
            }
            else
            {
                await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
                if (fault == "stream")
                {
                    await BindInboundAsync(wire, contract, nameof(INodeV5Counter.Count));
                    // Two rentals stay live for the input frame and reply sink.
                    // The item encoder must borrow a separate, short-lived third writer.
                    var first = buffers.Rent();
                    var second = buffers.Rent();
                    buffers.Return(first);
                    buffers.Return(second);
                    var request = CountRequest();
                    await wire.WriteAsync(4, 1, 1, request);
                    await wire.WriteAsync(9, 1, 1, [0, 0]);
                    (await wire.ReadAsync(7, 1, 1)).End([0, 0, .. I32(42)]);
                    Check(buffers.CountRetainedCopiesForTests(first) == 0 && buffers.CountRetainedCopiesForTests(second) == 0 &&
                        buffers.RetainedCountForTests == 1 && node.AdmissionSnapshot.Active == 1 && Buffered(peer) == request.Length,
                        "The stream released its input or response storage before cancellation.");
                    var item = buffers.Rent();
                    buffers.Return(item);
                    await wire.WriteAsync(6, 1, 1, []);
                    (await wire.ReadAsync(5, 1, 1)).End([.. I32((int)SharpLinkErrorCode.Cancelled), 0, 0, 0, 0]);
                    await (await service.RemoveServiceAsync(cancellationToken: ct)).Retirement.WaitAsync(ct);
                    Check(activations == 1 && instance.Produced == 1 && instance.Released == 1 &&
                        buffers.RetainedCountForTests == 3 && buffers.CountRetainedCopiesForTests(first) == 1 &&
                        buffers.CountRetainedCopiesForTests(second) == 1 && buffers.CountRetainedCopiesForTests(item) == 1,
                        "Early stream cancellation lost or duplicated a writer or resumed production.");
                }
                else
                {
                    var call = peer.GetProxy<IObservedRead>().Load(ct).AsTask();
                    await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IObservedRead)).Contract, 0x1000001);
                    await wire.ReadAsync(4, 0, 1);
                    clock.Advance(node.Limits.CallTimeout);
                    await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct),
                        error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
                    (await wire.ReadAsync(6, 0, 1)).End([]);
                    var late = buffers.Rent();
                    buffers.Return(late);
                    // One byte of the body must have been consumed before this
                    // flush resumes. The reader cannot yet return the writer.
                    const int size = PeerPayload.Threshold;
                    byte[] prefix = [0x8B, 5, 0, 1, .. I32(12 + size), .. I64(1), 0];
                    await remote.Output.WriteAsync(prefix, ct);
                    Check(buffers.RetainedCountForTests == 0 && late.WrittenCount == 0,
                        "A late partial frame did not retain its read lease.");
                    byte[] rest = [.. new byte[7], .. I32(size), .. new byte[size]];
                    await remote.Output.WriteAsync(rest, ct);
                    await wire.WriteAsync(14, 1, 2, [42]);
                    (await wire.ReadAsync(15, 1, 2)).End([42]);
                    Check(buffers.RetainedCountForTests == 1 && buffers.CountRetainedCopiesForTests(late) == 1,
                        "A retired call kept the late frame's read lease.");
                }
                Check(peer.IsActive && peer.ReservedStreamBytes == 0 && Buffered(peer) == 0,
                    "Fault handling abandoned session capacity.");
            }
            Check(node.AdmissionSnapshot.Active == 0 && node.RegisteredSessionCount == 0 &&
                Handshakes(node) == 0 && EndpointLeases(runtime) == 1,
                "The failed operation leaked work or changed runtime ownership.");
        }
        ingress.Verify();
        egress.Verify();
        Check(EndpointLeases(runtime) == 0, "Closing the session left an endpoint lease.");

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_buffered")]
        static extern ref long Buffered(PeerSession peer);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_handshakes")]
        static extern ref int Handshakes(SharpLinkNode node);

        static byte[] CountRequest() => PeerFrame.Encode(writer =>
        {
            writer.Write(0x1000001L);
            writer.Write(TimeSpan.TicksPerSecond * 10);
            writer.Write((ushort)1);
            writer.Write("tag");
            writer.Write(new string('x', PeerPayload.Threshold));
            writer.Write(2);
        });
    }
}
