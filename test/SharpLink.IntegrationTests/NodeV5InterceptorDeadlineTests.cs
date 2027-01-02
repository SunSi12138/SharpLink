using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OutboundInterceptorCannotReplayTheStreamReturnedByNext(bool concurrent)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-intercept-reader-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        int rejected = 0;
        var counter = new Counter(42);
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(counter, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
            async (value, _, next) => Probe(await next.InvokeAsync(value)))], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        var results = new List<int>();
        await foreach (var item in proxy.Count(1, ct)) results.Add(item);

        Check(counter.Produced == 1, "One invocation of next replayed a non-idempotent server stream.");
        Check(rejected == 1, "The source did not reject exactly one reader.");
        Check(results is [42], "The interceptor did not preserve the winning reader's item.");

        async IAsyncEnumerable<int> Probe(IAsyncEnumerable<int> source)
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = ReadAsync();
            var second = concurrent ? ReadAsync() : null;
            start.SetResult();
            var left = await first;
            var right = await (second ?? ReadAsync());
            if (left.HasValue) yield return left.Value;
            if (right.HasValue) yield return right.Value;

            async Task<int?> ReadAsync()
            {
                await start.Task;
                IAsyncEnumerator<int> reader;
                try { reader = source.GetAsyncEnumerator(ct); }
                catch (InvalidOperationException) { Interlocked.Increment(ref rejected); return null; }
                await using (reader)
                {
                    Check(await reader.MoveNextAsync(), "Missing stream item.");
                    var value = reader.Current;
                    Check(!await reader.MoveNextAsync(), "Unexpected extra stream item.");
                    return value;
                }
            }
        }
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task OutboundInterceptorCannotExtendDeadlineOrSendAfterCancellation(bool synchronous, bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        using var blocked = new ManualResetEventSlim();
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(100);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocations = 0;
        var serverInstance = new Counter(2)
        {
            Nested = (value, _) =>
            {
                Interlocked.Increment(ref invocations);
                return new(value);
            }
        };

        async ValueTask<int> Hold(int value, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<int, int> next)
        {
            entered.TrySetResult(context.CancellationToken);
            if (synchronous) blocked.Wait(guard.Token);
            else await resume.Task;
            return await next.InvokeAsync(value);
        }

        var pipe = "n5-interceptor-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var service = await server.CreateServiceAsync<INodeV5Counter>(serverInstance, Expose.On("api"), guard.Token);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>(Hold)], outbound: true);
        await Task.WhenAll(server.StartAsync(guard.Token), client.StartAsync(guard.Token));
        var proxy = (await client.ConnectAsync("hub", guard.Token)).GetProxy<INodeV5Counter>();
        var call = proxy.Add(40, caller.Token).AsTask();
        ChangeReceipt changed;
        try
        {
            var stage = await entered.Task.WaitAsync(guard.Token);
            clock.Advance(limit - TimeSpan.FromTicks(1));
            Check(!call.IsCompleted && !stage.IsCancellationRequested, "The call expired before its assigned deadline.");
            if (cancel)
            {
                await caller.CancelAsync();
                await ExpectAsync<OperationCanceledException>(() => call.WaitAsync(guard.Token),
                    error => error.CancellationToken == caller.Token);
            }
            else
            {
                clock.Advance(TimeSpan.FromTicks(1));
                await ExpectAsync<SharpLinkException>(() => call.WaitAsync(guard.Token),
                    error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
            }
            Check(stage.IsCancellationRequested, "The interceptor did not observe the terminal cancellation.");
            changed = await client.ReplaceInterceptorsAsync([], outbound: true);
            Check(changed.Retirement.RemainingCalls == 1 && !changed.Retirement.ReferencesReleased,
                "The interceptor lost its physical lease at the caller deadline.");
        }
        finally
        {
            blocked.Set();
            resume.TrySetResult();
        }
        await changed.Retirement.WaitAsync(guard.Token);
        Check(changed.Retirement.RemainingCalls == 0 && invocations == 0, "Late next issued business work.");
        Check(await proxy.Add(40, guard.Token) == 42 && invocations == 1, "New calls reused the retired chain.");
    }

    [Test]
    public async Task DeadlineDetachesABlockedReplacementStreamAndSerializesItsCleanup()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(100);
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposals = 0;
        async IAsyncEnumerable<int> Replaced([EnumeratorCancellation] CancellationToken token = default)
        {
            try
            {
                yield return 42;
                entered.TrySetResult(token);
                await resume.Task;
                yield return 43;
            }
            finally
            {
                Interlocked.Increment(ref disposals);
                closing.TrySetResult();
                await release.Task;
            }
        }

        var pipe = "n5-intercept-stream-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
            (_, _, _) => ValueTask.FromResult(Replaced()))], outbound: true);
        await Task.WhenAll(server.StartAsync(guard.Token), client.StartAsync(guard.Token));
        var proxy = (await client.ConnectAsync("hub", guard.Token)).GetProxy<INodeV5Counter>();
        await using var stream = proxy.Count(2, guard.Token).GetAsyncEnumerator(guard.Token);
        ChangeReceipt changed;
        try
        {
            Check(await stream.MoveNextAsync() && stream.Current == 42, "Replacement did not supply its first item.");
            var second = stream.MoveNextAsync().AsTask();
            var stage = await entered.Task.WaitAsync(guard.Token);
            clock.Advance(limit);
            await ExpectAsync<SharpLinkException>(() => second.WaitAsync(guard.Token),
                error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
            await stream.DisposeAsync().AsTask().WaitAsync(guard.Token);
            changed = await client.ReplaceInterceptorsAsync([], outbound: true);
            Check(stage.IsCancellationRequested && !closing.Task.IsCompleted && changed.Retirement.RemainingStreams == 1,
                "Stream cleanup overlapped the delayed MoveNext or lost ownership.");
            resume.TrySetResult();
            await closing.Task.WaitAsync(guard.Token);
            Check(!changed.Retirement.ReferencesReleased, "The chain was released before physical disposal.");
        }
        finally
        {
            resume.TrySetResult();
            release.TrySetResult();
        }
        await changed.Retirement.WaitAsync(guard.Token);
        Check(disposals == 1 && changed.Retirement.RemainingStreams == 0, "Late disposal did not finish exactly once.");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReplacedStreamHonorsItemNullabilityWithoutRelyingOnMessageHooks(bool installHook)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var pipe = "n5-replaced-null-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").Build();
        var hooks = new List<SharpLinkInterceptorRegistration>
        {
            SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<string>>(
                static (_, _, _) => ValueTask.FromResult(Items()))
        };
        if (installHook) hooks.Add(SharpLinkInterceptorRegistration.ResponseMessages<string>(static (item, _) => item));
        await client.ReplaceInterceptorsAsync(hooks, outbound: true, cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<ITestService>();
        await using var reader = proxy.DownloadAsync(2).GetAsyncEnumerator(ct);
        Check(await reader.MoveNextAsync() && reader.Current == "first", "The replacement stream was not selected.");
        await ExpectAsync<SharpLinkException>(() => reader.MoveNextAsync().AsTask().WaitAsync(ct),
            error => error.Code == SharpLinkErrorCode.Internal);
        Check(reader.Current == "first", "The rejected null item was made visible.");

        static async IAsyncEnumerable<string> Items()
        {
            await Task.Yield();
            yield return "first";
            yield return null!;
        }
    }

    private sealed class BlockedOutputCurrent(ManualResetEventSlim resume, CancellationToken guard, bool blockMove)
        : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal readonly TaskCompletionSource<CancellationToken> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Reads, Disposals;
        private CancellationToken _token;
        private int _position;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _token = cancellationToken;
            return this;
        }

        public ValueTask<bool> MoveNextAsync()
        {
            if (++_position == 2 && blockMove) Pause();
            return new(_position <= 2);
        }

        private void Pause()
        {
            Entered.TrySetResult(_token);
            resume.Wait(guard);
        }

        public int Current
        {
            get
            {
                Interlocked.Increment(ref Reads);
                if (_position == 1) return 41;
                if (!blockMove) Pause();
                return 42;
            }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return default;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task ReplacementStreamCurrentSharesTheOriginalCallBudget(bool cancel)
        => CheckReplacementReadBudget(cancel, blockMove: false);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task LateReplacementReadCannotEnterCurrentAfterCancellationOrDeadline(bool cancel)
        => CheckReplacementReadBudget(cancel, blockMove: true);

    private static async Task CheckReplacementReadBudget(bool cancel, bool blockMove)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var ct = guard.Token;
        var source = new BlockedOutputCurrent(resume, ct, blockMove);
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(100);
        var pipe = "n5-intercept-current-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
            (_, _, _) => ValueTask.FromResult<IAsyncEnumerable<int>>(source))], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        await using var stream = proxy.Count(2, caller.Token).GetAsyncEnumerator();
        ChangeReceipt change;
        try
        {
            Check(await stream.MoveNextAsync() && stream.Current == 41, "Missing first replacement item.");
            clock.Advance(limit - TimeSpan.FromTicks(1));
            // Both the synchronous part of MoveNext and the getter can block.
            var read = Task.Run(async () => await stream.MoveNextAsync());
            var token = await source.Entered.Task.WaitAsync(ct);
            Check(!read.IsCompleted && !token.IsCancellationRequested, "The replacement expired early.");
            if (cancel)
            {
                await caller.CancelAsync();
                await ExpectAsync<OperationCanceledException>(() => read.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            }
            else
            {
                clock.Advance(TimeSpan.FromTicks(1));
                await ExpectAsync<SharpLinkException>(() => read.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            }
            await stream.DisposeAsync().AsTask().WaitAsync(ct);
            change = await client.ReplaceInterceptorsAsync([], outbound: true);
            Check(token.IsCancellationRequested && source.Disposals == 0 && change.Retirement.RemainingStreams == 1,
                "A blocked reader lost its lease or overlapped disposal.");
        }
        finally { resume.Set(); }
        await change.Retirement.WaitAsync(ct);
        Check(source.Reads == (blockMove ? 1 : 2) && source.Disposals == 1 && stream.Current == 41,
            "The late item escaped or the reader was accessed more than once per item.");
    }

    private sealed class DelayedReplacementOpening(bool blockFactory, ManualResetEventSlim resume, CancellationToken guard)
        : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal readonly TaskCompletionSource<CancellationToken> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Factories, Moves, Disposals;

        internal ValueTask<IAsyncEnumerable<int>> Open(int value, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<int, IAsyncEnumerable<int>> next)
        {
            if (!blockFactory) Pause(context.CancellationToken);
            return new(this);
        }

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Factories);
            if (blockFactory) Pause(cancellationToken);
            return this;
        }

        private void Pause(CancellationToken token)
        {
            Entered.TrySetResult(token);
            resume.Wait(guard);
        }

        public int Current => 42;

        public ValueTask<bool> MoveNextAsync()
        {
            Interlocked.Increment(ref Moves);
            return new(true);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            throw new InvalidOperationException("Late replacement cleanup failed.");
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task LateReplacementOpeningCannotStartNewWork(bool blockFactory, bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var ct = guard.Token;
        var source = new DelayedReplacementOpening(blockFactory, resume, ct);
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(100);
        var pipe = "n5-intercept-opening-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        await client.ReplaceInterceptorsAsync([
            SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(source.Open),
            SharpLinkInterceptorRegistration.ResponseMessages<int>(static (item, _) => item)
        ], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        await using var stream = proxy.Count(2, caller.Token).GetAsyncEnumerator();
        ChangeReceipt change;
        try
        {
            var read = Task.Run(async () => await stream.MoveNextAsync());
            var token = await source.Entered.Task.WaitAsync(ct);
            Check(!read.IsCompleted && !token.IsCancellationRequested, "The opening stopped before cancellation.");
            if (cancel)
            {
                await caller.CancelAsync();
                await ExpectAsync<OperationCanceledException>(() => read.WaitAsync(ct), e => e.CancellationToken == caller.Token);
            }
            else
            {
                clock.Advance(limit);
                await ExpectAsync<SharpLinkException>(() => read.WaitAsync(ct), e => e.Code == SharpLinkErrorCode.DeadlineExceeded);
            }
            await stream.DisposeAsync().AsTask().WaitAsync(ct);
            change = await client.ReplaceInterceptorsAsync([], outbound: true);
            Check(token.IsCancellationRequested && source.Disposals == 0 && change.Retirement.RemainingStreams == 1,
                "The blocked opening lost its lease or overlapped disposal.");
        }
        finally { resume.Set(); }
        await change.Retirement.WaitAsync(ct);
        Check(source.Factories == (blockFactory ? 1 : 0) && source.Moves == 0 && source.Disposals == source.Factories,
            "The cancelled opening started new work or failed to release the acquired reader exactly once.");
    }
}
