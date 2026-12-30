using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class RuntimeAssemblyIntegrationTests
{
    [Test]
    [NotInParallel]
    [Arguments("deadline")]
    [Arguments("cancel")]
    [Arguments("blocked")]
    [Arguments("expired")]
    [Arguments("messages")]
    [Arguments("dispose-error")]
    [Arguments("move-error")]
    public async Task TypedOutputDisposalRespectsTheOriginalCallBoundary(string cut)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource();
        using var resume = new ManualResetEventSlim();
        var clock = new ManualTimeProvider();
        await using var harness = await DynamicHarness.CreateAsync(clientTimeProvider: clock);
        using var plugin = PluginBundle.Load("typed-output-disposal");
        await RegisterAllAsync(harness, plugin);
        var proxy = await PrepareGeneratedServiceAsync(harness.Client, plugin.ContractType);
        var module = GetDynamicModule(harness.Client, plugin.ContractAssembly);
        var output = new DisposingTypedOutput(cut, clock, resume);
        var registry = ((ISharpLinkTypedInterceptorRegistryProvider)harness.Client).TypedInterceptors;
        registry.Add(SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
            (_, _, _) => ValueTask.FromResult<IAsyncEnumerable<int>>(output)));
        if (cut == "messages")
            registry.Add(SharpLinkInterceptorRegistration.ResponseMessages<int>(static (item, _) => item));

        var cancel = cut == "cancel";
        var method = cancel ? "ServerStreamAsync" : "TimedServerStreamAsync";
        await using var reader = InvokeStream(proxy, plugin.ContractType, method, 1,
            cancel ? caller.Token : CancellationToken.None).GetAsyncEnumerator();
        // A broken implementation can block inside DisposeAsync before MoveNextAsync even returns.
        var move = Task.Run(async () => await reader.MoveNextAsync());
        try
        {
            await output.Disposing.Task.WaitAsync(guard.Token);
            var failure = cut is "move-error" or "dispose-error";
            if (failure)
                output.Release.TrySetResult();
            else if (cancel)
                caller.Cancel();
            else if (cut != "expired")
                clock.Advance(TimeSpan.FromSeconds(1));

            try
            {
                _ = await move.WaitAsync(TimeSpan.FromSeconds(5), guard.Token);
                throw new InvalidOperationException("A pending or failed disposal must not publish normal EOF.");
            }
            catch (SharpLinkException error) when (!failure && !cancel && error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
            catch (OperationCanceledException) when (caller.IsCancellationRequested && !guard.IsCancellationRequested) { }
            catch (InvalidOperationException error) when (failure &&
                ReferenceEquals(error, cut == "move-error" ? output.MoveFailure : output.DisposeFailure))
            { }

            Ensure(output.Disposals == 1 && ((ISharpLinkClientDrainInspector)harness.Client).ActiveCallCount == 0,
                "the logical call closes once without retrying disposal");
            if (!failure)
            {
                var before = await harness.Client.UnregisterAssemblyAsync(plugin.ContractAssembly, TimeSpan.Zero, guard.Token);
                Ensure(!before.ReferencesReleased && module.RemainingStreams == 1 && !output.Exited.Task.IsCompleted,
                    "logical completion cannot retire a module whose replacement stream is still disposing");
            }
        }
        finally
        {
            resume.Set();
            output.Release.TrySetResult();
            await ((Task)move).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await output.Exited.Task.WaitAsync(guard.Token);
        if (cut is "move-error" or "dispose-error")
            EnsureUnregisterReleased(await harness.Client.UnregisterAssemblyAsync(plugin.ContractAssembly,
                TimeSpan.FromSeconds(5), guard.Token), "failed replacement output");
        await module.WaitForDrainAsync().WaitAsync(guard.Token);
        Ensure(module.RemainingStreams == 0 && module.RemainingCalls == 0 && output.Disposals == 1,
            "the single physical disposal returned its module permit even after a late cleanup failure");
        EnsureUnregisterReleased(await harness.Server.UnregisterAssemblyAsync(plugin.ServiceAssembly,
            TimeSpan.FromSeconds(5), guard.Token), "unused server service");
        EnsureUnregisterReleased(await harness.Server.UnregisterAssemblyAsync(plugin.ContractAssembly,
            TimeSpan.FromSeconds(5), guard.Token), "unused server contract");
    }

    private sealed class DisposingTypedOutput(string cut, ManualTimeProvider clock, ManualResetEventSlim resume)
        : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal readonly TaskCompletionSource Disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly InvalidOperationException MoveFailure = new("replacement move failed");
        internal readonly InvalidOperationException DisposeFailure = new("replacement disposal failed");
        internal int Disposals;
        public int Current => 0;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            if (cut == "expired")
                clock.Advance(TimeSpan.FromSeconds(1));
            if (cut == "move-error")
                throw MoveFailure;
            return ValueTask.FromResult(false);
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            Disposing.TrySetResult();
            try
            {
                if (cut is "blocked" or "expired" or "messages")
                    Ensure(resume.Wait(TimeSpan.FromSeconds(15)), "release the synchronous disposal prefix");
                await Release.Task;
                throw DisposeFailure;
            }
            finally { Exited.TrySetResult(); }
        }
    }
}
