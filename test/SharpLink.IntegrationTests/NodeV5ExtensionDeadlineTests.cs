using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    public async Task ServerDeadlineRepliesBeforeAnUncooperativeUnaryReleasesItsLease()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var limit = TimeSpan.FromMilliseconds(500);
        var clock = new ManualTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipe = "n5-late-" + Guid.NewGuid().ToString("N");
        var counter = new Counter(1)
        {
            Nested = (value, _) =>
            {
                if (value == 42) return new(value);
                entered.TrySetResult();
                return new(release.Task);
            }
        };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(new ManualTimeProvider())).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.ConnectAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var pending = proxy.Add(0, ct).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            clock.Advance(limit - TimeSpan.FromTicks(1));
            Check(!pending.IsCompleted, "The earlier server budget fired prematurely.");
            clock.Advance(TimeSpan.FromTicks(1));
            await ExpectAsync<SharpLinkException>(() => pending.WaitAsync(ct),
                e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            Check(server.AdmissionSnapshot.Active == 1, "The timed-out handler lost its physical lease.");
        }
        finally { release.TrySetResult(41); }
        while (server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        Check(await proxy.Add(41, ct) == 42 && peer.IsActive, "A late result displaced a subsequent reply.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResolverCancellationIsIsolatedFromThrowingAndBlockingCallbacks(bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(100);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock)).Build();
        await node.StartAsync(ct);
        await using var target = await node.CreateTargetAsync("test", new([]), ct);
        var update = target.RefreshAsync(async token =>
        {
            using var registration = token.Register(() =>
            {
                notified.TrySetResult();
                release.Wait(ct);
                throw new InvalidOperationException("Resolver callback failed.");
            });
            entered.TrySetResult();
            await notified.Task.WaitAsync(ct);
            release.Wait(ct);
            returned.TrySetResult();
            return new(1, new([]));
        }, limit, caller.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(ct);
            if (cancel)
            {
                caller.Cancel();
                await ExpectAsync<OperationCanceledException>(() => update.WaitAsync(ct),
                    e => e.CancellationToken == caller.Token);
            }
            else
            {
                clock.Advance(limit);
                await ExpectAsync<RpcChangeException>(() => update.WaitAsync(ct),
                    e => e.Code == RpcChangeCode.DeadlineExceeded);
            }
            await notified.Task.WaitAsync(ct);
            Check(!returned.Task.IsCompleted && target.Revision == 1, "A failed resolver published a new revision.");
        }
        finally { release.Set(); }
        await returned.Task.WaitAsync(ct);
        var change = await target.RemoveAsync(cancellationToken: ct);
        await change.Retirement.WhenReleased.WaitAsync(ct);
        Check(change.Revision == 2, "The late result raced target removal.");
    }

    [Test]
    public async Task DialDeadlineContainsThrowingTransportCallbacksAndReturnsHandshakeCapacity()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var dial = new FrozenTargetDialer();
        var limit = TimeSpan.FromSeconds(1);
        await using var node = SharpLinkNode.CreateBuilder().ConfigureRuntime(b => b.UseTimeProvider(clock))
            .Dial("api", () => dial).AllowAnonymous("api").UseLimits(new() { HandshakeTimeout = limit, MaxHandshakes = 1 }).Build();
        await node.StartAsync(ct);
        var first = node.OpenSessionAsync("api", ct);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var token = await dial.Started.Task.WaitAsync(ct);
            using var registration = token.Register(() =>
            {
                notified.TrySetResult();
                throw new InvalidOperationException("Transport cancellation callback failed.");
            });
            clock.Advance(limit);
            await notified.Task.WaitAsync(ct);
            await dial.Cancelled.Task.WaitAsync(ct);
        }
        finally { dial.Return.TrySetResult(); }
        await ExpectAsync<OperationCanceledException>(() => first.WaitAsync(ct), _ => !ct.IsCancellationRequested);
        using var stop = new CancellationTokenSource();
        var second = node.OpenSessionAsync("api", stop.Token);
        while (Volatile.Read(ref dial.Count) != 2) await Task.Delay(1, ct);
        stop.Cancel();
        await ExpectAsync<OperationCanceledException>(() => second.WaitAsync(ct), _ => !ct.IsCancellationRequested);
    }

    [Test]
    public Task RequestCompressorSeesTheRemainingBudgetBeforeAdmission() => CheckRequestCompressorBudget(0);

    [Test]
    public Task RequestCompressorIncludesTimerSetupInTheRemainingBudget() => CheckRequestCompressorBudget(100);

    private static async Task CheckRequestCompressorBudget(int setupMs)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new InboundBudgetClock();
        var setup = TimeSpan.FromMilliseconds(setupMs);
        var limit = TimeSpan.FromMilliseconds(500);
        var compressor = new BlockingRequestCompressor(ct);
        using var runtime = new SharpLinkRuntimeContextBuilder().UseTimeProvider(clock)
            .Configure(options => options.Compression.Providers.Add(compressor)).Build();
        using var serviceRuntime = new SharpLinkRuntimeContextBuilder()
            .Configure(options => options.Compression.Providers.Add(new TestCompressionProvider())).Build();
        var pipe = "n5-prewrite-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .UseRuntimeContext(serviceRuntime).Build();
        await using var registration = await server.CreateServiceAsync<ICompressionService>(
            new CompressionService(), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("dial", pipe).AllowAnonymous("dial")
            .UseRuntimeContext(runtime).UseLimits(new() { CallTimeout = limit }).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.ConnectAsync("dial", ct);
        var handle = peer.CreateProxy<ICompressionService>();
        await handle.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        clock.Creating = (_, _) => clock.Time.Advance(setup);
        var call = Task.Run(async () => await handle.Service.EchoBytesAsync(new byte[8192]), ct);
        var token = await compressor.Entered.Task.WaitAsync(ct);
        clock.Time.Advance(limit - setup - TimeSpan.FromTicks(1));
        Check(!token.IsCancellationRequested && !call.IsCompleted, "Compression deadline fired early.");
        clock.Time.Advance(TimeSpan.FromTicks(1));
        var expired = token.IsCancellationRequested;
        // Release the blocked compressor even if its timer was started late.
        if (!expired) clock.Time.Advance(setup);
        await compressor.Notified.Task.WaitAsync(ct);
        await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct),
            e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
        Check(expired, "Timer setup extended the request compressor's deadline.");
        Check(peer.IsActive && server.AdmissionSnapshot.Active == 0 && client.CompressionSnapshot == default,
            "An expired pre-submission compressor consumed admission or reported a successful write.");
        Check((await handle.Service.EchoBytesAsync([42])).Single() == 42, "Compression timeout closed the peer.");
    }

    private sealed class BlockingRequestCompressor(CancellationToken guard) : ISharpLinkCompressionProvider
    {
        public string WireProfile => new TestCompressionProvider().WireProfile;
        internal readonly TaskCompletionSource<CancellationToken> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Notified = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryCompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
        {
            using var registration = cancellationToken.Register(() =>
            {
                Notified.TrySetResult();
                throw new InvalidOperationException("Compression cancellation callback failed.");
            });
            Entered.TrySetResult(cancellationToken);
            Notified.Task.Wait(guard);
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        public void Decompress(ReadOnlySequence<byte> input, IBufferWriter<byte> output, int maxOutputBytes,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Unexpected compressed reply.");
    }
}
