namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DynamicOutputHasOneReaderEvenWhenClaimsRace(bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        await using var harness = await DynamicHarness.CreateAsync();
        using var plugin = PluginBundle.Load("dynamic-output-claim");
        await RegisterAllAsync(harness, plugin);
        var service = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        var client = GetDynamicModule(harness.Client, plugin.ContractAssembly);
        var server = GetDynamicModule(harness.Server, plugin.ServiceAssembly);
        var logical = (ISharpLinkClientDrainInspector)harness.Client;
        var producerStarts = 0;

        var output = NewOutput();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claims = Task.WhenAll(ClaimAsync(), ClaimAsync());
        start.SetResult();
        var readers = await claims.WaitAsync(ct);
        Ensure(readers.Count(reader => reader is not null) == 1,
            "Only one competing GetAsyncEnumerator may claim the dynamic RPC.");
        await using (var reader = readers[0] ?? readers[1]!)
        {
            Ensure(Idle() && Volatile.Read(ref producerStarts) == 0,
                "Claiming does not acquire module leases or start a duplex producer.");
            Ensure(await reader.MoveNextAsync().AsTask().WaitAsync(ct) && reader.Current == (duplex ? 42 : 0),
                "The winning reader receives the generated service result.");
            await RejectDynamicReplayAsync(output);
            Ensure(!await reader.MoveNextAsync().AsTask().WaitAsync(ct), "The winning reader reaches EOF.");
            await RejectDynamicReplayAsync(output);
        }
        await RejectDynamicReplayAsync(output);
        await WaitUntilAsync(Idle);
        Ensure(Volatile.Read(ref producerStarts) == (duplex ? 1 : 0),
            "A single logical call starts at most one input producer.");

        var fresh = await CollectAsync(NewOutput()).WaitAsync(ct);
        Ensure(fresh.SequenceEqual([duplex ? 42 : 0]), "A new generated call has its own claim.");
        await WaitUntilAsync(Idle);
        Ensure(Volatile.Read(ref producerStarts) == (duplex ? 2 : 0) &&
               plugin.GetStaticInt("InputItemsConsumed") == (duplex ? 2 : 0),
            "The service consumes each independent duplex input exactly once.");

        bool Idle() => logical.ActiveCallCount == 0 && client.RemainingCalls == 0 &&
            client.RemainingStreams == 0 && server.RemainingCalls == 0 && server.RemainingStreams == 0;

        async Task<IAsyncEnumerator<int>?> ClaimAsync()
        {
            await start.Task.ConfigureAwait(false);
            return TryClaimDynamicOutput(output, ct);
        }

        IAsyncEnumerable<int> NewOutput() => duplex
            ? InvokeStream(service, plugin.ContractType, "DuplexAsync", Input(), ct)
            : InvokeStream(service, plugin.ContractType, "ServerStreamAsync", 1, ct);

        async IAsyncEnumerable<int> Input()
        {
            Interlocked.Increment(ref producerStarts);
            await Task.Yield();
            yield return 21;
        }
    }

    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DynamicOutputRemainsClaimedAfterEarlyDisposeOrCancellation(bool duplex)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = budget.Token;
        await using var harness = await DynamicHarness.CreateAsync();
        using var plugin = PluginBundle.Load("dynamic-output-early-close");
        await RegisterAllAsync(harness, plugin);
        var service = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        var peer = ServerRegistryTestAccessor.ActiveConnections((SharpLinkServer)harness.Server).Values.Single();
        Ensure(await InvokeValueTaskAsync<int>(service, plugin.ContractType, "UnaryAsync", 2, ct) == 3,
            "Establish an initial request on the prepared connection.");
        var before = peer.LastAcceptedRequestId;
        var producerStarts = 0;

        var abandoned = NewOutput(ct, out var unusedInput);
        var unused = await CloseUnusedAsync(abandoned, ct);
        await RejectDynamicReplayAsync(abandoned);
        if (unusedInput is not null)
        {
            GC.Collect();
            Ensure(!unusedInput.IsAlive, "A closed duplex reader releases its unused input.");
            GC.KeepAlive(unused);
            GC.KeepAlive(abandoned);
        }

        foreach (var cancelCall in new[] { false, true })
        {
            using var early = new CancellationTokenSource();
            var output = NewOutput(cancelCall ? early.Token : ct, out _);
            await using (var reader = output.GetAsyncEnumerator(cancelCall ? ct : early.Token))
            {
                early.Cancel();
                try
                {
                    _ = await reader.MoveNextAsync().AsTask().WaitAsync(ct);
                    throw new InvalidOperationException("The first move must observe early cancellation.");
                }
                catch (OperationCanceledException canceled) when (canceled.CancellationToken == early.Token) { }
            }
            await RejectDynamicReplayAsync(output);
        }

        Ensure(await InvokeValueTaskAsync<int>(service, plugin.ContractType, "UnaryAsync", 7, ct) == 8,
            "A fresh request fences any earlier stream dispatch.");
        Ensure(Volatile.Read(ref producerStarts) == 0 && peer.LastAcceptedRequestId == before + 2,
            "No abandoned or pre-canceled output dispatched an RPC or started its input.");
        Ensure(((ISharpLinkClientDrainInspector)harness.Client).ActiveCallCount == 0,
            "Early exit releases logical ownership.");
        EnsureUnregisterReleased(await harness.Client.UnregisterAssemblyAsync(
            plugin.ContractAssembly, TimeSpan.Zero, ct), "early output close");

        // The first DisposeAsync ValueTask can reference the compiler iterator and its duplex input.
        // The JIT may keep the awaiter live until this frame returns. Collect in the caller with
        // both the public reader and the output still reachable.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task<IAsyncEnumerator<int>> CloseUnusedAsync(IAsyncEnumerable<int> output, CancellationToken token)
        {
            var reader = output.GetAsyncEnumerator(token);
            await reader.DisposeAsync();
            await reader.DisposeAsync();
            Ensure(!await reader.MoveNextAsync(), "An unused, closed reader cannot start the call.");
            return reader;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        IAsyncEnumerable<int> NewOutput(CancellationToken token, out WeakReference? captured)
        {
            captured = null;
            if (!duplex)
                return InvokeStream(service, plugin.ContractType, "ServerStreamAsync", 1, token);
            var input = Input();
            captured = new WeakReference(input);
            return InvokeStream(service, plugin.ContractType, "DuplexAsync", input, token);
        }

        async IAsyncEnumerable<int> Input()
        {
            Interlocked.Increment(ref producerStarts);
            await Task.Yield();
            yield return 21;
        }
    }

    private static IAsyncEnumerator<int>? TryClaimDynamicOutput(IAsyncEnumerable<int> stream, CancellationToken ct)
    {
        try { return stream.GetAsyncEnumerator(ct); }
        catch (InvalidOperationException failure) when (failure.Message == "A logical RPC stream can only be enumerated once.")
        {
            return null;
        }
    }

    private static async Task RejectDynamicReplayAsync(IAsyncEnumerable<int> stream)
    {
        if (TryClaimDynamicOutput(stream, default) is not { } second)
            return;
        await second.DisposeAsync();
        throw new InvalidOperationException("A second dynamic RPC enumeration must be rejected synchronously.");
    }
}
