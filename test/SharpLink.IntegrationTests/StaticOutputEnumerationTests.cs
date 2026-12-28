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
        var clientBuilder = SharpLinkClientBuilder.Create().DisableRequestTimeout();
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

        var stream = NewCall(out _);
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

        var abandoned = NewCall(out var unusedInput);
        var unused = abandoned.GetAsyncEnumerator(ct);
        await unused.DisposeAsync();
        Ensure(!await unused.MoveNextAsync().AsTask().WaitAsync(ct),
            "Disposing before the first move must prevent the call from starting.");
        await RejectSecondEnumerator(abandoned, ct);
        Ensure(calls.Count == 1 && Volatile.Read(ref producerStarts) == (duplex ? 1 : 0),
            "Even when disposed unused, the first enumerator consumes the claim without starting a call.");

        if (unusedInput is not null)
        {
            // Keep the closed reader reachable while checking that its unused input can be collected.
            GC.Collect();
            Ensure(!unusedInput.IsAlive, "Closing an unused duplex reader must release its input.");
        }

        var next = NewCall(out _);
        await unused.DisposeAsync();
        await RejectSecondEnumerator(abandoned, ct);
        await using (var reader = next.GetAsyncEnumerator(ct))
            await ReadOne(reader);
        Ensure(calls.Count == 2 && Volatile.Read(ref producerStarts) == (duplex ? 2 : 0) && logical.ActiveCallCount == 0,
            "Calling the generated method again creates a new, independent stream.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        IAsyncEnumerable<byte[]> NewCall(out WeakReference? capturedInput)
        {
            if (!duplex)
            {
                capturedInput = null;
                return proxy.Service.DownloadBytesAsync(1, 1);
            }

            var input = Input();
            capturedInput = new WeakReference(input);
            return proxy.Service.DuplexBytesAsync(input);
        }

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
        var clientBuilder = SharpLinkClientBuilder.Create()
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
        await using var client = SharpLinkClientBuilder.Create()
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
        using var caller = new CancellationTokenSource();
        var stream = duplex
            ? harness.Service.FailDuplexAsync(AsyncEnumerable.Empty<int>(), caller.Token)
            : harness.Service.FailStreamAsync();
        var reader = stream.GetAsyncEnumerator(ct);
        Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current == 7,
            "The interceptor must produce one item before disposal.");

        IAsyncEnumerable<int>? deferred = null;
        var closing = reader.DisposeAsync();
        try
        {
            if (duplex)
                deferred = harness.Service.FailDuplexAsync(AsyncEnumerable.Empty<int>(), ct);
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

        if (deferred is not null)
        {
            // The second call was captured while the old close still owned its logical call.
            caller.Cancel();
            await using (var next = deferred.GetAsyncEnumerator(ct))
            {
                Ensure(await next.MoveNextAsync().AsTask().WaitAsync(ct) && next.Current == 7 &&
                    interceptor.LastCancellation == ct && interceptor.Calls == 2,
                    "A later duplex call must keep its own token and dispatch exactly once.");
                await reader.DisposeAsync();
                Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct) && logical.ActiveCallCount == 1,
                    "A stale close or move must not affect the next reader.");
            }
            Ensure(logical.ActiveCallCount == 0, "The next reader releases its own logical call.");
        }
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
        await AssertReentrantCloseRejected(close);
        await reader.DisposeAsync().AsTask().WaitAsync(ct);
        Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct) && interceptor.Calls == 1,
            "A subsequent normal close must prevent a second invocation.");
        Ensure(logical.ActiveCallCount == 0, "Normal close must release ownership exactly once.");
    }

    [Test]
    [NotInParallel]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task StaticReadCannotEnterAnotherDispatcherLease(bool duplex, bool readCurrent)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var interceptor = new HeldOutput();
        interceptor.Release.TrySetResult();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: interceptor);
        var stream = duplex
            ? harness.Service.FailDuplexAsync(AsyncEnumerable.Empty<int>(), ct)
            : harness.Service.FailStreamAsync();
        await using var reader = stream.GetAsyncEnumerator(ct);
        Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct), "Expected an active reader.");

        var codec = new ItemCodec();
        var first = PooledAsyncStreamDispatcher<int>.Rent(default, codec);
        var inner = first.GetAsyncEnumerator();
        await first.DispatchAsync(new ReadOnlySequence<byte>(new byte[] { 41 }));
        await first.DispatchAsync(new ReadOnlySequence<byte>(new byte[] { 42 }));
        first.Complete(null);
        Ensure(await inner.MoveNextAsync() && inner.Current == 41, "Expected the first lease to have another item.");

        Task? close = null;
        PooledAsyncStreamDispatcher<int>? next = null;
        // Insert a gate after the outer reader has selected its inner enumerator but before
        // that enumerator can sample the dispatcher generation. No timing or pool hooks needed.
        await using var original = ReplaceInner(reader, new ReadGate(inner, CloseAndRent));
        try
        {
            if (readCurrent)
                Ensure(reader.Current == 41, "The old reader exposed another lease's Current.");
            else
                Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current == 42,
                    "The old move must consume only its own item.");
            await AssertReentrantCloseRejected(close);
            Ensure(next is not null && !ReferenceEquals(first, next),
                "The selected dispatcher must be unavailable to a new consumer during a read.");
            await reader.DisposeAsync().AsTask().WaitAsync(ct);
            Ensure(!await reader.MoveNextAsync() && reader.Current == default,
                "A later ordinary close must detach the reader.");
        }
        finally
        {
            if (next is not null)
                await next.DisposeAsync();
        }

        void CloseAndRent()
        {
            if (close is not null)
                return;
            close = reader.DisposeAsync().AsTask();
            next = PooledAsyncStreamDispatcher<int>.Rent(default, codec);
            next.GetAsyncEnumerator();
            next.Complete(new InvalidOperationException("The stale move observed the next lease's terminal error."));
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StaticReaderCanStillCloseWhileDispatcherMoveIsSuspended(bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var interceptor = new HeldOutput();
        interceptor.Release.TrySetResult();
        await using var harness = await InterceptorHarness.CreateAsync(clientInterceptor: interceptor);
        var stream = duplex
            ? harness.Service.FailDuplexAsync(AsyncEnumerable.Empty<int>(), ct)
            : harness.Service.FailStreamAsync();
        await using var reader = stream.GetAsyncEnumerator(ct);
        Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct), "Expected an active reader.");

        var dispatcher = PooledAsyncStreamDispatcher<int>.Rent(default, new ItemCodec());
        // Server streaming places logical ownership on the original inner reader.
        await ReplaceInner(reader, dispatcher.GetAsyncEnumerator()).DisposeAsync().AsTask().WaitAsync(ct);
        var pending = reader.MoveNextAsync().AsTask();
        Ensure(!pending.IsCompleted, "The dispatcher must wait on an empty stream.");
        await reader.DisposeAsync().AsTask().WaitAsync(ct);
        try
        {
            await pending.WaitAsync(ct);
            throw new InvalidOperationException("Disposal must cancel the outstanding dispatcher read.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        Ensure(((ISharpLinkClientDrainInspector)harness.Client).ActiveCallCount == 0,
            "The pending move and close must release logical ownership exactly once.");
    }

    private static IAsyncEnumerator<int> ReplaceInner(IAsyncEnumerator<int> reader, IAsyncEnumerator<int> replacement)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance;
        var field = reader.GetType().GetField("_output", flags)!;
        var output = field.GetValue(reader)!;
        var inner = output.GetType().GetField("_enumerator", flags)!;
        var original = (IAsyncEnumerator<int>)inner.GetValue(output)!;
        inner.SetValue(output, replacement);
        field.SetValue(reader, output);
        return original;
    }

    private sealed class ItemCodec : IRpcCodec<int>
    {
        public int Deserialize(in ReadOnlySequence<byte> buffer) => buffer.FirstSpan[0];
        public void Serialize(in int value, IBufferWriter<byte> buffer) => throw new NotSupportedException();
    }

    private sealed class ReadGate(IAsyncEnumerator<int> inner, Action enter) : IAsyncEnumerator<int>
    {
        public int Current
        {
            get
            {
                enter();
                return inner.Current;
            }
        }

        public ValueTask<bool> MoveNextAsync()
        {
            enter();
            return inner.MoveNextAsync();
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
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
        await using var client = SharpLinkClientBuilder.Create()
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
                await AssertReentrantCloseRejected(interceptor.Close);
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

    private static async Task AssertReentrantCloseRejected(Task? close)
    {
        if (close is not { IsFaulted: true })
            throw new InvalidOperationException("Reentrant DisposeAsync must return a faulted task.");
        try { await close; }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected reentrant disposal to be rejected.");
    }

    private sealed class CloseAfterNext : ISharpLinkInterceptor
    {
        internal IAsyncEnumerator<int>? Reader;
        internal Task? Close;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            var invocation = next.InvokeAsync(request);
            if (Reader is { } reader)
                Close = reader.DisposeAsync().AsTask();
            return invocation;
        }
    }

    private sealed class HeldOutput : ISharpLinkInterceptor
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Action? OnFirstCall;
        internal CancellationToken LastCancellation;
        internal int Calls;

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            LastCancellation = context.CancellationToken;
            if (Interlocked.Increment(ref Calls) == 1)
                OnFirstCall?.Invoke();
            return ValueTask.FromResult((TResponse)(object)Items());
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

    private sealed class CallCounter : ISharpLinkInterceptor
    {
        private int _count;
        internal int Count => Volatile.Read(ref _count);
        internal string? LastLabel { get; private set; }

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
            TRequest request, SharpLinkUnaryCallContext context, SharpLinkUnaryNext<TRequest, TResponse> next)
        {
            LastLabel = context.Call.Metadata?.FirstOrDefault(entry => entry.Key == "label").Value;
            Interlocked.Increment(ref _count);
            return next.InvokeAsync(request);
        }
    }
}
