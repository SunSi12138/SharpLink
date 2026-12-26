namespace SharpLink.IntegrationTests;

public sealed class StaticOutputEnumerationTests
{
    [Test]
    [NotInParallel]
    [Arguments("tcp", false)]
    [Arguments("tcp", true)]
    [Arguments("shared-memory", false)]
    [Arguments("shared-memory", true)]
    public async Task GeneratedOutputIsSingleUseAndDoesNotStartBeforeFirstMove(string transport, bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var calls = new CallCounter();
        var serverBuilder = SharpLinkServerBuilder.Create().AddInterceptor(calls);
        var clientBuilder = SharpClientBuilder.Create().DisableRequestTimeout();
        if (transport == "tcp")
        {
            serverBuilder.UseTcp(0, IPAddress.Loopback);
            clientBuilder.UseTcp(IPAddress.Loopback.ToString(),
                ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port);
        }
        else
        {
            var name = $"sharplink-output-enumeration-{Guid.NewGuid():N}";
            serverBuilder.UseSharedMemory(name);
            clientBuilder.UseSharedMemory(name);
        }
        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<ICompressionService>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var logical = (ISharpLinkClientDrainInspector)client;
        var producerStarts = 0;

        var stream = NewCall();
        await using (var reader = stream.GetAsyncEnumerator(ct))
        {
            await RejectSecondEnumerator(stream, ct);
            Ensure(calls.Count == 0 && Volatile.Read(ref producerStarts) == 0 && logical.ActiveCallCount == 0,
                "Creating the result and taking its only enumerator must not start the RPC or input producer.");
            await ReadOne(reader);
        }
        await RejectSecondEnumerator(stream, ct);
        Ensure(calls.Count == 1 && Volatile.Read(ref producerStarts) == (duplex ? 1 : 0) && logical.ActiveCallCount == 0,
            "Completing the only enumeration dispatches once and releases the logical call.");

        var abandoned = NewCall();
        var unused = abandoned.GetAsyncEnumerator(ct);
        await unused.DisposeAsync();
        Ensure(!await unused.MoveNextAsync().AsTask().WaitAsync(ct),
            "Disposing before the first move must prevent the call from starting.");
        await RejectSecondEnumerator(abandoned, ct);
        Ensure(calls.Count == 1 && Volatile.Read(ref producerStarts) == (duplex ? 1 : 0),
            "Even when disposed unused, the first enumerator consumes the claim without starting a call.");

        await using (var reader = NewCall().GetAsyncEnumerator(ct))
            await ReadOne(reader);
        Ensure(calls.Count == 2 && Volatile.Read(ref producerStarts) == (duplex ? 2 : 0) && logical.ActiveCallCount == 0,
            "Calling the generated method again creates a new, independent stream.");

        IAsyncEnumerable<byte[]> NewCall() => duplex
            ? proxy.Service.DuplexBytesAsync(Input())
            : proxy.Service.DownloadBytesAsync(1, 1);

        async IAsyncEnumerable<byte[]> Input()
        {
            Interlocked.Increment(ref producerStarts);
            await Task.Yield();
            yield return [42];
        }

        async Task ReadOne(IAsyncEnumerator<byte[]> reader)
        {
            Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current is [42],
                "The first enumerator receives the expected output.");
            Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct), "The stream reaches normal EOF.");
        }
    }

    [Test]
    [NotInParallel]
    public async Task UntimedOutputKeepsItsOriginalPreparationAndMetadataUntilFirstMove()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var calls = new CallCounter();
        await using var harness = await InterceptorHarness.CreateAsync(serverInterceptor: calls, prepare: false);
        var unprepared = harness.Service.OptionalNullStreamAsync();
        await harness.Proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        await using (var reader = unprepared.GetAsyncEnumerator(ct))
        {
            try
            {
                await reader.MoveNextAsync().AsTask().WaitAsync(ct);
                throw new InvalidOperationException("A later Prepare must not supply a route to an earlier stream.");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { }
        }
        Ensure(calls.Count == 0, "The unprepared stream stayed local.");

        var tagged = harness.Client.CreateProxy<IInterceptorTestService>(new RpcProxyOptions
        {
            Metadata = new SharpLinkMetadata(new KeyValuePair<string, string>("label", "first"))
        });
        await tagged.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var first = tagged.Service.OptionalNullStreamAsync();
        var second = harness.Service.OptionalNullStreamAsync();
        await ReadAsync(second);
        Ensure(calls.Count == 1 && calls.LastLabel is null, "The second call has no metadata.");
        await ReadAsync(first);
        Ensure(calls.Count == 2 && calls.LastLabel == "first", "The first call retained its own metadata.");

        async Task ReadAsync(IAsyncEnumerable<string?> stream)
        {
            await using var reader = stream.GetAsyncEnumerator(ct);
            Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current is null &&
                   !await reader.MoveNextAsync().AsTask().WaitAsync(ct), "Expected one nullable response.");
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExpiredDeadlineFirstMoveNextShouldReturnFaultedValueTaskWithoutSynchronousThrow(bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var clock = new SharpLink.UnitTests.Runtime.ManualTimeProvider();
        var serverBuilder = SharpLinkServerBuilder.Create();
        serverBuilder.UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        var clientBuilder = SharpClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseTimeProvider(clock)
            .DisableRequestTimeout();

        await using var server = serverBuilder.Build();
        await using var client = clientBuilder.Build();
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<ICallShapeService>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var logical = (ISharpLinkClientDrainInspector)client;

        var stream = duplex
            ? proxy.Service.DuplexTimeoutNoPayloadAsync(EmptyInput())
            : proxy.Service.ServerStreamTimeoutNoPayloadAsync();

        // Advance the client clock past the method's captured timeout before starting enumeration.
        clock.Advance(TimeSpan.FromMinutes(5));

        await using var reader = stream.GetAsyncEnumerator(ct);
        await RejectSecondEnumerator(stream, ct);

        ValueTask<bool> firstMove;
        try
        {
            firstMove = reader.MoveNextAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"First MoveNextAsync must return a faulted ValueTask instead of throwing synchronously ({ex.GetType().Name}).",
                ex);
        }

        Ensure(firstMove.IsFaulted, "Expired deadline first MoveNextAsync must return a faulted ValueTask.");
        var sawDeadlineExceeded = false;
        try
        {
            await firstMove;
        }
        catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.DeadlineExceeded)
        {
            sawDeadlineExceeded = true;
        }
        Ensure(sawDeadlineExceeded, "Awaiting the faulted first MoveNextAsync must throw DeadlineExceeded.");
        Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct), "A failed start must be terminal.");
        Ensure(logical.ActiveCallCount == 0, "Failed first MoveNextAsync must not leak logical call count.");

        static async IAsyncEnumerable<int> EmptyInput()
        {
            await Task.Yield();
            yield break;
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SynchronousOperationCanceledExceptionInFirstMoveNextShouldReturnCanceledValueTask(bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        using var canceledCts = new CancellationTokenSource();
        var clock = new ThrowingTimestampTimeProvider();
        var serverBuilder = SharpLinkServerBuilder.Create();
        serverBuilder.UseTcp(0, IPAddress.Loopback);
        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = serverBuilder.Build();
        await using var client = SharpClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseTimeProvider(clock)
            .DisableRequestTimeout()
            .Build();
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<ICallShapeService>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), ct);
        var logical = (ISharpLinkClientDrainInspector)client;

        var stream = duplex
            ? proxy.Service.DuplexTimeoutNoPayloadAsync(EmptyInput())
            : proxy.Service.ServerStreamTimeoutNoPayloadAsync();

        await using var reader = stream.GetAsyncEnumerator(ct);
        canceledCts.Cancel();
        var canceledThrown = new OperationCanceledException("canceled-token-message", canceledCts.Token);
        clock.ThrowOnNextTimestamp = canceledThrown;

        ValueTask<bool> firstMove;
        try
        {
            firstMove = reader.MoveNextAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"First MoveNextAsync must return a canceled ValueTask instead of throwing synchronously ({ex.GetType().Name}).",
                ex);
        }

        Ensure(firstMove.IsCanceled && !firstMove.IsFaulted,
            "Synchronous OperationCanceledException must produce a canceled (not faulted) ValueTask.");
        var sawCanceled = false;
        try
        {
            await firstMove;
        }
        catch (OperationCanceledException ex) when (ReferenceEquals(ex, canceledThrown) &&
                                                    ex.CancellationToken == canceledCts.Token &&
                                                    ex.Message == "canceled-token-message")
        {
            sawCanceled = true;
        }
        Ensure(sawCanceled, "Awaiting canceled ValueTask must preserve the exact OperationCanceledException instance, message, and token.");
        Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct), "A canceled start must be terminal.");
        Ensure(logical.ActiveCallCount == 0, "Canceled first MoveNextAsync must not leak logical call count.");

        // Also verify synchronous OperationCanceledException with a live (non-canceled) token preserves
        // IsCanceled status, exact exception instance, message, and original non-canceled token (N-05).
        using var liveCts = new CancellationTokenSource();
        var liveStream = duplex
            ? proxy.Service.DuplexTimeoutNoPayloadAsync(EmptyInput())
            : proxy.Service.ServerStreamTimeoutNoPayloadAsync();
        await using var liveReader = liveStream.GetAsyncEnumerator(ct);
        var liveThrown = new OperationCanceledException("live-token-message", liveCts.Token);
        clock.ThrowOnNextTimestamp = liveThrown;

        var liveMove = liveReader.MoveNextAsync();
        Ensure(liveMove.IsCanceled && !liveMove.IsFaulted,
            "Synchronous OperationCanceledException with live token must still produce a canceled ValueTask.");
        var sawLive = false;
        try
        {
            await liveMove;
        }
        catch (OperationCanceledException ex) when (ReferenceEquals(ex, liveThrown) &&
                                                    ex.CancellationToken == liveCts.Token &&
                                                    !ex.CancellationToken.IsCancellationRequested &&
                                                    ex.Message == "live-token-message")
        {
            sawLive = true;
        }
        Ensure(sawLive, "Awaiting live-token OperationCanceledException must preserve original instance, message, and non-canceled token.");
        Ensure(logical.ActiveCallCount == 0, "Live-token canceled MoveNextAsync must not leak logical call count.");

        static async IAsyncEnumerable<int> EmptyInput()
        {
            await Task.Yield();
            yield break;
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClosingStaticOutputCannotStartAnotherCallWhileDisposalIsPending(bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var interceptor = new HeldOutput();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: interceptor);
        var logical = (ISharpLinkClientDrainInspector)harness.Client;
        var stream = duplex
            ? harness.Service.FailDuplexAsync(AsyncEnumerable.Empty<int>(), ct)
            : harness.Service.FailStreamAsync();
        var reader = stream.GetAsyncEnumerator(ct);
        Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current == 7,
            "The interceptor must produce one item before disposal.");

        var closing = reader.DisposeAsync();
        try
        {
            Ensure(!closing.IsCompleted && logical.ActiveCallCount == 1,
                "Logical ownership must survive the pending physical close.");
            await RejectSecondEnumerator(stream, ct);
            await reader.DisposeAsync().AsTask().WaitAsync(ct);
            Ensure(logical.ActiveCallCount == 1, "A second close must not release the pending call.");
            Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct),
                "A move after close must not open a new stream.");
            Ensure(interceptor.Calls == 1 && logical.ActiveCallCount == 1,
                "Only the first close owns the logical call.");
        }
        finally
        {
            interceptor.Release.TrySetResult();
            await closing.AsTask().WaitAsync(ct);
        }

        Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct) && interceptor.Calls == 1,
            "A completed close must not permit another call.");
        Ensure(logical.ActiveCallCount == 0, "The completed close releases logical ownership once.");
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ReentrantCloseDuringStaticOutputStartupPreservesFirstMove(bool duplex, bool fail)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var interceptor = new HeldOutput();
        interceptor.Release.TrySetResult();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: interceptor);
        var logical = (ISharpLinkClientDrainInspector)harness.Client;
        var stream = duplex
            ? harness.Service.FailDuplexAsync(AsyncEnumerable.Empty<int>(), ct)
            : harness.Service.FailStreamAsync();
        await using var reader = stream.GetAsyncEnumerator(ct);

        var sentinel = new InvalidOperationException("interceptor failed after reentrant close");
        Task? close = null;
        interceptor.OnFirstCall = () =>
        {
            close = reader.DisposeAsync().AsTask();
            if (fail)
                throw sentinel;
        };

        if (fail)
        {
            try
            {
                await reader.MoveNextAsync().AsTask().WaitAsync(ct);
                throw new InvalidOperationException("The first move swallowed the interceptor failure.");
            }
            catch (InvalidOperationException error) when (ReferenceEquals(error, sentinel)) { }
            Ensure(logical.ActiveCallCount == 0, "The failed move must release the logical call.");
        }
        else
        {
            Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current == 7,
                "A rejected close must preserve the first item.");
            Ensure(logical.ActiveCallCount == 1, "The consumer still owns the active stream.");
        }
        await AssertStartupCloseRejected(close);
        await reader.DisposeAsync().AsTask().WaitAsync(ct);
        Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct) && interceptor.Calls == 1,
            "A subsequent normal close must prevent a second invocation.");
        Ensure(logical.ActiveCallCount == 0, "Normal close must release ownership exactly once.");
    }

    [Test]
    [NotInParallel]
    public async Task ReentrantCloseAfterNextKeepsThePhysicalStreamAvailableForNormalDisposal()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var implementation = new StaticCancellationService();
        var interceptor = new CloseAfterNext();
        var builder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .ReplaceService<IStaticCancellationService>(implementation);
        var port = ((IPEndPoint)builder.Transport!.LocalEndPoint!).Port;
        await using var server = builder.Build();
        await using var client = SharpClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .DisableRequestTimeout()
            .AddInterceptor(interceptor)
            .Build();
        var drain = (ISharpLinkClientDrainInspector)client;
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var service = await client.PrepareTestServiceAsync<IStaticCancellationService>();
        try
        {
            // The watchdog only bounds the test. Neither the RPC nor its reader has a cancellation token.
            var reader = service.ReadAsync(CancellationToken.None).GetAsyncEnumerator();
            try
            {
                interceptor.Reader = reader;
                Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current == 42,
                    "Reentrant disposal after next must not discard the live transport.");
                await AssertStartupCloseRejected(interceptor.Close);
                await implementation.Waiting.Task.WaitAsync(ct);
                Ensure(drain.ActiveCallCount == 1 && drain.ActiveStreamCount == 1,
                    "The reader must still own one logical call and one physical stream.");
            }
            finally { await reader.DisposeAsync().AsTask().WaitAsync(ct); }

            await implementation.Disposed.Task.WaitAsync(ct);
            Ensure(implementation.CancellationObserved == 1 && implementation.MoveNextCompleted == 1 &&
                implementation.DisposeCount == 1 && implementation.DisposeOverlap == 0,
                "Normal close must cancel and unwind the pending producer before disposing it once.");
            while (drain.ActiveStreamCount != 0)
                await Task.Delay(10, ct);
            Ensure(drain.ActiveCallCount == 0, "The completed close must release the logical call.");
        }
        finally
        {
            implementation.Release.TrySetResult();
        }
    }

    private static async Task AssertStartupCloseRejected(Task? close)
    {
        if (close is not { IsFaulted: true })
            throw new InvalidOperationException("Reentrant DisposeAsync must return a faulted task.");
        try { await close; }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected reentrant disposal to be rejected.");
    }

    private sealed class CloseAfterNext : ISharpLinkClientInterceptor
    {
        internal IAsyncEnumerator<int>? Reader;
        internal Task? Close;

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            var invocation = next(context);
            if (Reader is { } reader)
                Close = reader.DisposeAsync().AsTask();
            return invocation;
        }
    }

    private sealed class HeldOutput : ISharpLinkClientInterceptor
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Action? OnFirstCall;
        internal int Calls;

        public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
            SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
        {
            if (Interlocked.Increment(ref Calls) == 1)
                OnFirstCall?.Invoke();
            return ValueTask.FromResult(new SharpLinkClientInvocationResult(Items()));
        }

        private async IAsyncEnumerable<int> Items()
        {
            try { yield return 7; }
            finally { await Release.Task; }
        }
    }

    private sealed class ThrowingTimestampTimeProvider : TimeProvider
    {
        internal Exception? ThrowOnNextTimestamp { get; set; }

        public override long GetTimestamp()
        {
            var ex = ThrowOnNextTimestamp;
            if (ex is not null)
            {
                ThrowOnNextTimestamp = null;
                throw ex;
            }
            return base.GetTimestamp();
        }
    }

    private static async Task RejectSecondEnumerator<T>(IAsyncEnumerable<T> stream, CancellationToken ct)
    {
        IAsyncEnumerator<T> unexpected;
        try { unexpected = stream.GetAsyncEnumerator(ct); }
        catch (InvalidOperationException error) when (error.Message == "A logical RPC stream can only be enumerated once.")
        {
            return;
        }
        await unexpected.DisposeAsync();
        throw new InvalidOperationException("A second GetAsyncEnumerator must fail synchronously.");
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class CallCounter : ISharpLinkServerInterceptor
    {
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        internal string? LastLabel { get; private set; }

        public ValueTask InvokeAsync(SharpLinkServerInvocationContext context, SharpLinkServerInvocationDelegate next)
        {
            LastLabel = context.Metadata?.FirstOrDefault(entry => entry.Key == "label").Value;
            Interlocked.Increment(ref _count);
            return next(context);
        }
    }
}
