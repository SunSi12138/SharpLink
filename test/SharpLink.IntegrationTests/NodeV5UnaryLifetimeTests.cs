using System.IO.Pipelines;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments("caller")]
    [Arguments("deadline")]
    [Arguments("invalid")]
    [Arguments("success")]
    public async Task UnaryTerminalReturnsLargeRepliesWhileTheRequestFlushIsPending(string terminal)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .ConfigureBufferPool(options => options.MaxPooledWriters = 1).Build();
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        var limits = new NodeLimits { MaxCalls = 1, CallTimeout = TimeSpan.FromSeconds(2) };
        await using var node = SharpLinkNode.CreateBuilder().UseRuntimeContext(runtime).UseLimits(limits)
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing)))
            .AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenBudgetPeerAsync(node, wire, ct);
        var proxy = peer.GetProxy<IObservedRead>();
        var pending = proxy.Load(caller.Token).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IObservedRead)).Contract, 0x1000001);

        // Hold the request in FlushAsync even after the peer has seen its complete header and body.
        var read = await outgoing.Reader.ReadAtLeastAsync(34, ct);
        try
        {
            var bytes = read.Buffer.ToArray();
            Check(bytes[1] == 4 && BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8)) == 1 &&
                bytes.Length == 16 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)),
                "The complete first request was not submitted.");
            var retired = (await node.ReplaceInterceptorsAsync([], outbound: true, cancellationToken: ct)).Retirement;
            Check(retired.RemainingCalls == 1, "The pending unary lost its outbound pipeline.");

            // Only the response reader uses this private, single-slot pool between the two rents.
            var probe = runtime.Buffers.Rent();
            runtime.Buffers.Return(probe);
            const int size = PeerPayload.Threshold;
            byte[] reply = [.. new byte[8], .. I32(size), .. new byte[size]];
            reply[^1] = 42;
            if (terminal == "caller") await caller.CancelAsync();
            else if (terminal == "deadline") clock.Advance(limits.CallTimeout);
            else
            {
                if (terminal == "invalid") reply[6] = 129; // Exceeds the response metadata count limit.
                await wire.WriteAsync(5, 0, 1, reply);
            }
            await retired.WaitAsync(ct);

            // The first waiter is gone, but the attempt is still registered until the flush settles.
            // A following invalidation is a reader barrier independent of the blocked writer.
            var processed = peer.SchemaCatalogChanged;
            reply[6] = 0;
            reply[^1] = 99;
            await wire.WriteAsync(5, 0, 1, reply);
            await wire.WriteAsync(13, 0, 0, new byte[8]);
            await processed.WaitAsync(ct);
            Check(peer.IsActive, "A late reply closed the session.");
            var returned = runtime.Buffers.Rent();
            try { Check(ReferenceEquals(probe, returned), "A terminal or late response retained its read lease."); }
            finally { runtime.Buffers.Return(returned); }
            await ExpectAsync<SharpLinkException>(() => proxy.Load(ct).AsTask().WaitAsync(ct),
                error => error.Code == SharpLinkErrorCode.ResourceExhausted);

            if (terminal is "success" or "invalid")
            {
                outgoing.Writer.CancelPendingFlush();
                await peer.Completion.WaitAsync(ct);
                if (terminal == "invalid")
                    await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                        error => error.Code == SharpLinkErrorCode.ProtocolViolation);
                else
                {
                    var data = await pending.WaitAsync(ct);
                    Check(data.Length == size && data[^1] == 42, "A duplicate or failed flush changed the reply.");
                }
                return;
            }
            if (terminal == "caller")
                await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                    error => error.CancellationToken == caller.Token);
            else
                await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                    error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
        }
        finally { outgoing.Reader.AdvanceTo(read.Buffer.End); }

        (await wire.ReadAsync(6, 0, 1)).End([]);
        await wire.WriteAsync(14, 1, 2, [7]);
        (await wire.ReadAsync(15, 1, 2)).End([7]);
    }
}
