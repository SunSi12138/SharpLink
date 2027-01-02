using System.IO.Pipelines;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private static async Task<PeerSession> OpenCompressedWireAsync(SharpLinkNode node, WirePeer wire, CancellationToken ct)
    {
        await node.StartAsync(ct);
        var opening = node.OpenSessionAsync("wire", ct);
        byte[] hello = [.. WireHello(3), 1, 0, 0, 0, 0, 0, 2, 0, 12, 0, 0, 0, 11, .. "test.rle/v1"u8];
        (await wire.ReadAsync(0, 0, 0)).End(hello);
        await wire.WriteAsync(1, 0, 0, hello);
        (await wire.ReadAsync(16, 0, 0)).End([3, 0, 0, 0, 0, 0]);
        await wire.QueryAsync(1, 0, 3, []);
        return await opening.WaitAsync(ct);
    }

    [Test]
    [Arguments("unary")]
    [Arguments("upload")]
    [Arguments("cancel")]
    [Arguments("caller")]
    [Arguments("upload-caller")]
    public async Task CompressedReplyOwnsInputBeforeItsWaiterResumes(string shape)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var provider = new DownloadCompressionProbe();
        byte[] Reply(byte[] raw)
        {
            var encoded = new ArrayBufferWriter<byte>();
            Check(provider.TryCompress(new ReadOnlySequence<byte>(raw), encoded, 64, ct), "Expected an RLE reply.");
            return [.. new byte[6], 1, 0, 1, 97, 1, 98, 1, .. I32(raw.Length), .. encoded.WrittenSpan];
        }

        var data = Enumerable.Repeat((byte)42, 4096).ToArray();
        var reply = Reply([.. I32(data.Length), .. data]);
        var upload = shape is "upload" or "upload-caller";
        using var firstCaller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = upload ? Reply(I32(42)) : reply;
        // Twelve bytes of result and headers, then a five-byte envelope.
        var held = new NodeCompressionSnapshot(0, first.Length - 17, 0, 0, 0, 0);
        Check(reply.Length - 17 == 48, "Unexpected RLE representation.");
        var incoming = new Pipe();
        var outgoing = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .UseLimits(new() { MaxCompressedBytes = upload ? 48 : 64, MaxIdempotentAttempts = 3 })
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(provider)))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenCompressedWireAsync(node, wire, ct);
        var handle = peer.CreateProxy<IObservedRead>();
        var preparing = handle.PrepareAsync(TimeSpan.FromSeconds(5), ct).AsTask();
        await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IObservedRead)).Contract, 0x1000001);
        await preparing.WaitAsync(ct);
        var proxy = handle.Service;

        // Only the first invocation carries this context. Arm the barrier
        // after submission, before sending its response. The blocked request
        // flush keeps the upload producer from starting, but cannot by itself
        // prevent either kind of reply waiter from running.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int armed = 0;
        var marker = new AsyncLocal<bool>(change =>
        {
            if (!change.ThreadContextChanged || !change.CurrentValue || Interlocked.Exchange(ref armed, 0) == 0) return;
            entered.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(20));
        });
        static async IAsyncEnumerable<int> Empty() { await Task.Yield(); yield break; }
        marker.Value = true;
        var load = upload ? null : proxy.Load(firstCaller.Token).AsTask();
        var skip = upload ? proxy.Skip(Empty(), firstCaller.Token).AsTask() : null;
        marker.Value = false;
        try
        {
            var request = await outgoing.Reader.ReadAsync(ct);
            outgoing.Reader.AdvanceTo(request.Buffer.Start);
            Volatile.Write(ref armed, 1);
            await wire.WriteAsync(5, 0, 1, first);
            await entered.Task.WaitAsync(ct);
            await wire.ReadAsync(4, 0, 1);
            await wire.WriteAsync(5, 0, 1, first);
            if (shape == "cancel") await wire.WriteAsync(6, 0, 1, []);
            if (shape is "caller" or "upload-caller") await firstCaller.CancelAsync();
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
            Check(node.CompressionSnapshot == held && provider.Decoded == 0,
                $"A pending reply must hold its input exactly once. Got {node.CompressionSnapshot}.");

            var stage = new ProbeHeaders();
            await node.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around(stage)], outbound: true,
                cancellationToken: ct);
            var rejected = proxy.Load(ct).AsTask();
            await wire.ReadAsync(4, 0, 2);
            await wire.WriteAsync(5, 0, 2, reply);
            await ExpectAsync<SharpLinkException>(() => rejected.WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.ResourceExhausted &&
                    e.DetailCode == SharpLinkErrorDetails.ResourceExhausted.ServerRetainedCompressedBytes && !e.FromPeerResult);
            Check(stage.Observation?.ResponseHeaders?[0].Value == "b" && node.CompressionSnapshot == held &&
                provider.Decoded == 0, "A local refusal lost the headers, decoded the result or disturbed the first reply.");
        }
        finally { release.TrySetResult(); }

        // A delayed decoder must use the same first-terminal rule as a raw
        // reply. The above cancellation followed the successful response.
        if (upload) Check(await skip!.WaitAsync(ct) == 42, "Lost the early upload response.");
        else Check((await load!.WaitAsync(ct)).SequenceEqual(data), "Corrupt compressed reply.");
        Check(node.CompressionSnapshot == default && provider.Decoded == 1,
            "The first reply leaked a reservation or decoded more than once.");
        var next = proxy.Load(ct).AsTask();
        await wire.ReadAsync(4, 0, 3);
        await wire.WriteAsync(5, 0, 3, reply);
        Check((await next.WaitAsync(ct)).SequenceEqual(data) && node.CompressionSnapshot == default && peer.IsActive,
            "A rejected idempotent reply was replayed or exhausted the session.");
        if (shape == "cancel")
        {
            // In the opposite order cancellation must win. The late response
            // must neither acquire the input budget nor reach the decoder.
            var cancelled = proxy.Load(ct).AsTask();
            await wire.ReadAsync(4, 0, 4);
            await wire.WriteAsync(6, 0, 4, []);
            await wire.WriteAsync(5, 0, 4, reply);
            await ExpectAsync<OperationCanceledException>(() => cancelled.WaitAsync(ct), _ => !ct.IsCancellationRequested);
            (await wire.ReadAsync(6, 0, 4)).End([]);
            await wire.WriteAsync(14, 1, 2, [43]);
            (await wire.ReadAsync(15, 1, 2)).End([43]);
            Check(node.CompressionSnapshot == default && provider.Decoded == 2 && peer.IsActive,
                "The late compressed response survived cancellation.");
        }
        peer.Abort();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PausedDownloadReleasesCompressedTerminalOnReadOrDisposal(bool abandon)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var provider = new DownloadCompressionProbe();
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder().UseLimits(new() { MaxCompressedBytes = 12 })
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(provider)))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenCompressedWireAsync(node, wire, ct);
        var output = peer.GetProxy<ICompressionService>().DownloadBytesAsync(1, 1);
        await using (var reader = output.GetAsyncEnumerator(ct))
        {
            var next = reader.MoveNextAsync().AsTask();
            await wire.GrantAsync(0, 1, node.ResolveContract(typeof(ICompressionService)).Contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            (await wire.ReadAsync(9, 0, 1)).End([0, 0]);
            await wire.WriteAsync(7, 0, 1, [0, 0, 0, .. I32(1), 42]);
            Check(await next.WaitAsync(ct) && reader.Current is [42], "Missing download item.");
            await wire.WriteAsync(8, 0, 1, [0, 0]);
            // A terminal must expand to an empty value. Even a bad terminal
            // retained behind the paused consumer must not bypass the budget.
            var compressed = new ArrayBufferWriter<byte>();
            Check(provider.TryCompress(new ReadOnlySequence<byte>(I32(42)), compressed, 12, ct), "Expected two runs.");
            await wire.WriteAsync(5, 0, 1, [.. new byte[8], 1, .. I32(4), .. compressed.WrittenSpan]);
            await wire.WriteAsync(14, 1, 1, [42]);
            (await wire.ReadAsync(15, 1, 1)).End([42]);
            Check(node.CompressionSnapshot == new NodeCompressionSnapshot(0, 12, 0, 0, 0, 0) && provider.Decoded == 0,
                "A paused terminal escaped accounting or ran a decoder on the reader.");
            if (!abandon)
                await ExpectAsync<SharpLinkException>(() => reader.MoveNextAsync().AsTask().WaitAsync(ct),
                    e => e.Code == SharpLinkErrorCode.ProtocolViolation);
        }
        Check(peer.IsActive && node.CompressionSnapshot == default && provider.Decoded == (abandon ? 0 : 1),
            "A terminal leaked input or decoded after abandonment.");
        peer.Abort();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public Task RemoteCancelDuringDecodePreservesSuccessfulCompressedReply(bool upload, bool cancelLocally)
        => CheckActiveReplyDecodeAsync(upload, cancelLocally);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task BlockedCallerCallbackCannotMaskCancellationDuringReplyDecode(bool upload)
        => CheckActiveReplyDecodeAsync(upload, cancelLocally: true, blockCaller: true);

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public Task DisconnectDuringDecodePreservesSuccessfulCompressedReply(bool upload, bool cancelLocally)
        => CheckActiveReplyDecodeAsync(upload, cancelLocally, disconnect: true);

    private static async Task CheckActiveReplyDecodeAsync(bool upload, bool cancelLocally,
        bool blockCaller = false, bool disconnect = false)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var release = new ManualResetEventSlim();
        var decoder = new PausedUnaryDecoder(release, ct);
        var incoming = new Pipe();
        var outgoing = new Pipe();
        await using var remote = new DrainPipe(outgoing, incoming);
        await using var node = SharpLinkNode.CreateBuilder()
            .ConfigureRuntime(b => b.Configure(o => o.Compression.Providers.Add(decoder)))
            .Dial("wire", () => new DrainPipeFactory(new DrainPipe(incoming, outgoing))).AllowAnonymous("wire").Build();
        var wire = new WirePeer(remote, ct);
        await using var peer = await OpenCompressedWireAsync(node, wire, ct);
        var proxy = peer.GetProxy<IObservedRead>();
        var pending = upload ? proxy.Skip(AsyncEnumerable.Empty<int>(), caller.Token).AsTask() : proxy.Read([], caller.Token).AsTask();
        using var resumeCaller = new ManualResetEventSlim();
        CancellationTokenRegistration registration = default;
        var cancellation = Task.CompletedTask;
        try
        {
            await wire.GrantAsync(0, 1, node.ResolveContract(typeof(IObservedRead)).Contract, 0x1000001);
            await wire.ReadAsync(4, 0, 1);
            if (upload)
            {
                await wire.WriteAsync(9, 0, 1, [1, 0]);
                (await wire.ReadAsync(8, 0, 1)).End([1, 0]);
            }

            var encoded = new ArrayBufferWriter<byte>();
            Check(decoder.TryCompress(new ReadOnlySequence<byte>(I32(42)), encoded, 12, ct), "Expected two runs.");
            var held = new NodeCompressionSnapshot(1, encoded.WrittenCount, sizeof(int), 0, 0, 0);
            await wire.WriteAsync(5, 0, 1, [.. new byte[8], 1, .. I32(sizeof(int)), .. encoded.WrittenSpan]);
            var token = await decoder.Started.Task.WaitAsync(ct);
            Check(node.CompressionSnapshot == held, "The running decoder did not hold both byte reservations.");
            if (disconnect)
            {
                peer.Abort();
                await peer.Completion.WaitAsync(ct);
                Check(!token.IsCancellationRequested && !pending.IsCompleted && node.CompressionSnapshot == held,
                    "Disconnect interrupted the accepted response or released its buffers.");
            }
            else
            {
                await wire.WriteAsync(6, 0, 1, []);
                // The Pong confirms that the reader passed Cancel while the provider was still blocked.
                await wire.WriteAsync(14, 1, 1, [42]);
                (await wire.ReadAsync(15, 1, 1)).End([42]);
                Check(!token.IsCancellationRequested && !pending.IsCompleted && node.CompressionSnapshot == held,
                    "A late remote Cancel interrupted the accepted response or released its buffers.");
            }
            if (cancelLocally)
            {
                Check(token.CanBeCanceled, "A remote terminal disabled active local decode cancellation.");
                if (blockCaller)
                {
                    // Register last so this callback blocks propagation to the framework.
                    // The caller's original token is already cancelled when the decoder returns.
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    registration = caller.Token.Register(() =>
                    {
                        entered.TrySetResult();
                        resumeCaller.Wait(ct);
                    });
                    cancellation = caller.CancelAsync();
                    await entered.Task.WaitAsync(ct);
                    Check(caller.IsCancellationRequested && !cancellation.IsCompleted &&
                        !pending.IsCompleted && node.CompressionSnapshot == held,
                        "The caller callback did not overlap the active decoder.");
                }
                else
                {
                    await caller.CancelAsync();
                    await decoder.Cancelled.Task.WaitAsync(ct);
                    Check(token.IsCancellationRequested && node.CompressionSnapshot == held,
                        "An active local cancellation must keep both buffers until the provider returns.");
                }
            }

            release.Set();
            if (cancelLocally)
                await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            else
                Check(await pending.WaitAsync(ct) == 42, disconnect
                    ? "The accepted response did not survive disconnect."
                    : "The accepted response did not survive a late remote Cancel.");
            if (blockCaller) Check(!cancellation.IsCompleted, "Decode waited for the caller callback.");
            if (disconnect)
                Check(!peer.IsActive && node.CompressionSnapshot == default, "Disconnect left decode reservations.");
            else
                Check(peer.IsActive && node.CompressionSnapshot == default, "Decode leaked capacity or closed the session.");
        }
        finally
        {
            release.Set();
            resumeCaller.Set();
            peer.Abort();
            await registration.DisposeAsync();
            await cancellation;
            await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
