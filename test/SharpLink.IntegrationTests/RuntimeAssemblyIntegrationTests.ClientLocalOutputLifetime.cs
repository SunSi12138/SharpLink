using System.Reflection;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DynamicLocalOutputKeepsModuleUntilIteratorDisposalCompletes(bool mixed)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var weak = await ExerciseLocalOutputDisposalAsync(mixed, budget.Token)
            .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        for (var attempt = 0; weak.IsAlive && attempt < 24; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            if (weak.IsAlive)
                await Task.Delay(25, budget.Token).ConfigureAwait(false);
        }
        Ensure(!weak.IsAlive, "the old Client module can collect after its local output is disposed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseLocalOutputDisposalAsync(bool mixed, CancellationToken ct)
    {
        var clock = new ManualTimeProvider();
        await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: clock);
        var directory = GetProjectOutputDirectory("SharpLink.CodecPublicationDrainProvider");
        var path = Path.Combine(directory, "SharpLink.CodecPublicationDrainProvider.dll");
        var serverLoad = new PluginLoadContext("local-output-server", directory);
        var clientLoad = new PluginLoadContext("local-output-client", directory);
        try
        {
            var serverAssembly = serverLoad.LoadFromAssemblyPath(path);
            var clientAssembly = clientLoad.LoadFromAssemblyPath(path);
            Ensure(harness.Server.RegisterAssembly(serverAssembly).Succeeded &&
                   harness.Client.RegisterAssembly(clientAssembly).Succeeded, "generated duplex contract registers");
            const string fixture = "SharpLink.CodecPublicationDrainProvider.";
            var contract = clientAssembly.GetType(fixture + "ILeaseDuplexProbe", true)!;
            var payload = clientAssembly.GetType(fixture + "FeedReading", true)!;
            await WaitForRemoteContractManifestAsync(harness.Client, contract);
            var proxy = await PrepareGeneratedServiceAsync(harness.Client, contract);
            var binding = clientAssembly.GetType(fixture + "ILeaseDuplexProbeSharpLinkMethods", true)!
                .GetProperty("ExchangeAsync", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
            var exercise = typeof(RuntimeAssemblyIntegrationTests)
                .GetMethod(nameof(CheckLocalOutputDisposalAsync), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(binding.GetType().GetGenericArguments()[0], payload);
            await ((Task)exercise.Invoke(null, [
                harness.Client, clientAssembly, binding, proxy, contract, clock, mixed, ct
            ])!).ConfigureAwait(false);
            return new WeakReference(clientLoad);
        }
        finally
        {
            harness.Client.ReplaceInterceptors([]);
            clientLoad.Unload();
            serverLoad.Unload();
        }
    }

    private static async Task CheckLocalOutputDisposalAsync<TRequest, TReading>(ISharpLinkClient client,
        Assembly assembly, SharpLinkTypedMethod<TRequest, IAsyncEnumerable<TReading>> binding, object proxy,
        Type contract, ManualTimeProvider clock, bool mixed, CancellationToken ct)
    {
        var module = GetDynamicModule(client, assembly);
        var local = client.GetLocalContract(assembly, binding.Descriptor.ContractId);
        var logical = (ISharpLinkClientDrainInspector)client;
        var output = new HeldLocalOutput<TReading>();
        var legacy = new DuplexLeaseLegacyStage();
        if (mixed)
            client.ReplaceInterceptors([legacy]);
        Ensure(client.TryReplaceTypedInterceptors(local, binding, [new LocalOutputStage<TRequest, TReading>(output)]).Succeeded,
            "local typed output is configured");
        var producerStarts = 0;
        var stream = (IAsyncEnumerable<TReading>)contract.GetMethod("ExchangeAsync")!.Invoke(proxy, [Input(), ct])!;
        await using var reader = stream.GetAsyncEnumerator(ct);
        try
        {
            var move = reader.MoveNextAsync().AsTask();
            await output.InMove.Task.WaitAsync(ct);
            Ensure(!move.IsCompleted && logical.ActiveCallCount == 1 && module.RemainingStreams > 0,
                "the local iterator is active under its original module");
            clock.Advance(TimeSpan.FromSeconds(13));
            try
            {
                _ = await move.WaitAsync(ct);
                throw new InvalidOperationException("the local output deadline was not published");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.DeadlineExceeded) { }

            Ensure(logical.ActiveCallCount == 0 && !output.InDispose.Task.IsCompleted && module.RemainingStreams > 0,
                "the public result is terminal while the local MoveNext is still leaving");
            output.EndMove.TrySetResult(false);
            await output.InDispose.Task.WaitAsync(ct);
            Ensure(module.RemainingStreams > 0 && Volatile.Read(ref producerStarts) == 0 && legacy.Calls == (mixed ? 1 : 0),
                "local disposal retains the module without entering the transport producer");

            var retirement = client.UnregisterAssemblyAsync(assembly, TimeSpan.FromSeconds(12), ct).AsTask();
            await WaitForNStudyAsync(() => module.State != SharpLinkDynamicModuleState.Running || retirement.IsCompleted, ct);
            Ensure(!retirement.IsCompleted && !output.Disposed.Task.IsCompleted && module.RemainingStreams > 0,
                "normal retirement waits for the iterator's asynchronous disposal");

            output.EndDispose.TrySetResult();
            await output.Disposed.Task.WaitAsync(ct);
            var retired = await retirement.WaitAsync(ct);
            Ensure(retired.ReferencesReleased && output.Disposals == 1 && module.RemainingStreams == 0 &&
                   !GetClientAssemblyRegistry(client).DynamicModules.ContainsKey(assembly),
                "only completed iterator disposal releases the module; cleanup ran once");
        }
        finally
        {
            output.EndMove.TrySetResult(false);
            output.EndDispose.TrySetResult();
        }

        async IAsyncEnumerable<TReading> Input()
        {
            Interlocked.Increment(ref producerStarts);
            await Task.Yield();
            yield break;
        }
    }

    private sealed class LocalOutputStage<TRequest, T>(IAsyncEnumerable<T> output)
        : ISharpLinkTypedInterceptor<TRequest, IAsyncEnumerable<T>>
    {
        public ValueTask<IAsyncEnumerable<T>> InvokeAsync(
            SharpLinkTypedInvocation<TRequest, IAsyncEnumerable<T>> invocation,
            SharpLinkTypedNext<TRequest, IAsyncEnumerable<T>> next)
            => ValueTask.FromResult(output);
    }

    private sealed class HeldLocalOutput<T> : IAsyncEnumerable<T>, IAsyncEnumerator<T>
    {
        internal TaskCompletionSource InMove { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> EndMove { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource InDispose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource EndDispose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals => Volatile.Read(ref _disposals);
        private int _disposals;

        public T Current => throw new InvalidOperationException("The local stream finishes without an item.");
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            InMove.SetResult();
            return new(EndMove.Task);
        }

        public async ValueTask DisposeAsync()
        {
            Ensure(EndMove.Task.IsCompleted && Interlocked.Increment(ref _disposals) == 1,
                "MoveNext exits before one local disposal");
            InDispose.SetResult();
            await EndDispose.Task.ConfigureAwait(false);
            Disposed.SetResult();
        }
    }
}
