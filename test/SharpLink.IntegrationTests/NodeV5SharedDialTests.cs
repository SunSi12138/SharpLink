namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class GatedSharedDialer(IOException failure) : IClientTransportFactory
    {
        internal readonly TaskCompletionSource<CancellationToken> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Attempts;

        public async ValueTask<ITransportConnection> ConnectAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Attempts);
            Entered.TrySetResult(cancellationToken);
            await Release.Task;
            throw failure;
        }

        public ValueTask DisposeAsync() => default;
    }

    [Test, NotInParallel]
    public async Task SharedDialObservesLateFailureAfterBothWaitersCancel()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var failure = new IOException("Abandoned shared dial.");
        var unobserved = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.InnerExceptions.Any(error => ReferenceEquals(error, failure)))
                Interlocked.Increment(ref unobserved);
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var dial = await AbandonAsync(failure, guard.Token);
            // Let the completing stack unwind. Require collection of this specific task
            // (including its exception holder's finalization) before declaring success.
            do
            {
                await Task.Delay(10, guard.Token);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            } while (dial.IsAlive);
            Check(Volatile.Read(ref unobserved) == 0, "The node left a shared dial failure unobserved.");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        static async Task<WeakReference> AbandonAsync(IOException failure, CancellationToken ct)
        {
            var factory = new GatedSharedDialer(failure);
            await using var node = SharpLinkNode.CreateBuilder().Dial("out", () => factory).AllowAnonymous("out").Build();
            await node.StartAsync(ct);
            using var first = new CancellationTokenSource();
            using var second = new CancellationTokenSource();
            Task<PeerSession> pending;
            try
            {
                var a = node.ConnectAsync("out", first.Token);
                var transport = await factory.Entered.Task.WaitAsync(ct);
                var b = node.ConnectAsync("out", second.Token);
                pending = Connecting(node)["out"];
                first.Cancel();
                await ExpectAsync<OperationCanceledException>(() => a.WaitAsync(ct), e => e.CancellationToken == first.Token);
                Check(!b.IsCompleted, "The first cancellation ended the second wait.");
                second.Cancel();
                await ExpectAsync<OperationCanceledException>(() => b.WaitAsync(ct), e => e.CancellationToken == second.Token);
                Check(!transport.IsCancellationRequested && !pending.IsCompleted, "A waiter cancelled the shared dial.");
            }
            finally { factory.Release.TrySetResult(); }

            // Wait for removal before Stop can join the dial, without observing its exception.
            await Task.WhenAny(pending).WaitAsync(ct);
            Check(pending.IsFaulted && factory.Attempts == 1 && Connecting(node).Count == 0,
                "Expected one failed dial removed before shutdown.");
            await node.StopAsync(TimeSpan.FromSeconds(5), ct);
            return new WeakReference(pending, trackResurrection: true);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_connecting")]
        static extern ref Dictionary<string, Task<PeerSession>> Connecting(SharpLinkNode node);
    }
}
