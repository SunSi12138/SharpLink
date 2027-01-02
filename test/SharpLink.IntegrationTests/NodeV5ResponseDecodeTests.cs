using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnaryResponseExpansionObservesCancellationAndKeepsPhysicalReservations(bool reverse, bool expire)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromSeconds(2);
        using var release = new ManualResetEventSlim();
        var decoder = new PausedUnaryDecoder(release, ct);
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Configure(o => o.Compression.Providers.Add(decoder)).Build();
        var limits = new NodeLimits { CallTimeout = limit, MaxDecoders = 1, MaxIdempotentAttempts = 3 };
        var pipe = "n5-response-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in")
            .UseLimits(limits).UseRuntimeContext(runtime)
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .UseLimits(limits).UseRuntimeContext(runtime).Build();
        var handler = new ObservedRead();
        var receiver = reverse ? server : client;
        var sender = reverse ? client : server;
        await using var service = await sender.CreateServiceAsync<IObservedRead>(
            handler, Expose.On(reverse ? "out" : "in"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var outbound = await client.OpenSessionAsync("out", ct);
        var peer = reverse ? await accepted.Task.WaitAsync(ct) : outbound;
        var proxy = peer.GetProxy<IObservedRead>();
        var pending = Task.Run(async () => await proxy.Load(caller.Token), ct);
        try
        {
            var token = await decoder.Started.Task.WaitAsync(ct);
            Check(token.CanBeCanceled, "The decoder cannot observe the call deadline or caller cancellation.");
            var held = receiver.CompressionSnapshot;
            Check(held is { ActiveDecoders: 1, CompressedBytes: > 0, ExpandedBytes: >= 4096 },
                "The active decoder did not hold both byte reservations.");
            // A control round-trip must make progress independently of the provider.
            Check(await peer.SetResponseCompressionAsync(false, ct) == 1, "Decode blocked control traffic.");
            clock.Advance(limit - TimeSpan.FromTicks(1));
            Check(!token.IsCancellationRequested && !pending.IsCompleted, "Decode was interrupted too early.");
            if (expire) clock.Advance(TimeSpan.FromTicks(1));
            else caller.Cancel();
            await decoder.Cancelled.Task.WaitAsync(ct);
            Check(token.IsCancellationRequested && receiver.CompressionSnapshot == held,
                "Cancellation reclaimed capacity while the decoder still owned the bytes.");
        }
        finally { release.Set(); }

        if (expire)
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        else
            await ExpectAsync<OperationCanceledException>(() => pending.WaitAsync(ct),
                e => e.CancellationToken == caller.Token);
        Check(receiver.CompressionSnapshot == default && handler.Executions == 1,
            "An interrupted local decode leaked its lease or replayed a completed remote call.");
        Check((await proxy.Load(ct)).Length == 4096 && handler.Executions == 2 && peer.IsActive,
            "A cancelled decoder damaged a subsequent raw response.");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task StoppingUnaryDecoderReleasesBothBudgetsWithoutReplayingTheCall(bool reverse, bool response)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var stop = new ManualResetEventSlim();
        var decoder = new PausedUnaryDecoder(stop, ct, stopDuringDecode: true);
        using var runtime = new SharpLinkRuntimeContextBuilder()
            .Configure(o => o.Compression.Providers.Add(decoder)).Build();
        var limits = new NodeLimits { MaxDecoders = 1, MaxIdempotentAttempts = 3 };
        var pipe = "n5-stopped-decoder-" + Guid.NewGuid().ToString("N");
        var accepted = new TaskCompletionSource<PeerSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("in", pipe).AllowAnonymous("in")
            .UseLimits(limits).UseRuntimeContext(runtime)
            .OnPeerConnected(peer => { accepted.TrySetResult(peer); return default; }).Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("out", pipe).AllowAnonymous("out")
            .UseLimits(limits).UseRuntimeContext(runtime).Build();
        var caller = reverse ? server : client;
        var callee = reverse ? client : server;
        var receiver = response ? caller : callee;
        var sender = response ? callee : caller;
        await using var counter = new Counter(0);
        var handler = new ObservedRead { Callback = counter };
        await using var service = await callee.CreateServiceAsync<IObservedRead>(
            handler, Expose.On(reverse ? "out" : "in"), ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var outbound = await client.OpenSessionAsync("out", ct);
        var peer = reverse ? await accepted.Task.WaitAsync(ct) : outbound;
        var proxy = peer.GetProxy<IObservedRead>();
        async Task<int> InvokeAsync() => response ? (await proxy.Load(ct)).Length : await proxy.Read(new byte[4096], ct);

        var pending = Task.Run(InvokeAsync, ct);
        try
        {
            await decoder.Started.Task.WaitAsync(ct);
            var held = receiver.CompressionSnapshot;
            Check(held is { ActiveDecoders: 1, CompressedBytes: > 0, ExpandedBytes: >= 4096 },
                "The provider did not hold both byte reservations.");
            if (response) await peer.SetResponseCompressionAsync(false, ct);
            else await caller.UpdateCompressionAsync(new() { Enabled = false }, cancellationToken: ct);
            Check(!pending.IsCompleted && receiver.CompressionSnapshot == held,
                "A policy update released the running decoder's buffers.");
        }
        finally { stop.Set(); }

        await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.DataLoss && (!response || e.InnerException is ObjectDisposedException));
        int executions = response ? 1 : 0;
        var totals = sender.CompressionSnapshot;
        Check(receiver.CompressionSnapshot == default && handler.Executions == executions &&
            totals is { ActiveDecoders: 0, CompressedBytes: 0, ExpandedBytes: 0 } &&
            totals.CompressedRequests == (response ? 0 : 1) && totals.CompressedResponses == (response ? 1 : 0),
            "The stopped decoder retained capacity or caused a second attempt.");
        Check(await InvokeAsync().WaitAsync(ct) == 4096 && handler.Executions == executions + 1 && peer.IsActive &&
            receiver.CompressionSnapshot == default && sender.CompressionSnapshot == totals,
            "The next raw call could not use the same session after the decoder stopped.");
    }

    private sealed class PausedUnaryDecoder(ManualResetEventSlim release, CancellationToken guard,
        bool stopDuringDecode = false)
        : ISharpLinkCompressionProvider
    {
        private readonly TestCompressionProvider _codec = new();
        public string WireProfile => _codec.WireProfile;
        internal readonly TaskCompletionSource<CancellationToken> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
            => _codec.TryCompress(input, output, maxOutputBytes, cancellationToken);

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            if (stopDuringDecode) output.Write(new byte[maxOutputBytes / 2]);
            Started.TrySetResult(cancellationToken);
            release.Wait(guard);
            ObjectDisposedException.ThrowIf(stopDuringDecode, this);
            // Returning a valid result late must not undo the cancellation.
            _codec.Decompress(input, output, maxOutputBytes);
        }
    }
}
