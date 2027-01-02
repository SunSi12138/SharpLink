namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class PausedInput(bool block, bool partialBatch, Func<long> reserved, CancellationToken guard)
        : INodeV5Counter
    {
        internal bool Stopped, OriginalToken;
        internal long Remaining;

        public async ValueTask<int> Sum(IAsyncEnumerable<int> first, IAsyncEnumerable<int> second,
            CancellationToken cancellationToken = default)
        {
            using var quit = new CancellationTokenSource();
            await using var reader = first.GetAsyncEnumerator(quit.Token);
            Check(await reader.MoveNextAsync() && reader.Current == 0, "Missing initial named input.");
            if (partialBatch)
                Check(await reader.MoveNextAsync() && reader.Current == 1 && reserved() > 0,
                    "The named input did not leave a partial batch.");

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            await using var registration = quit.Token.Register(() =>
            {
                entered.TrySetResult();
                if (block) release.Wait(guard);
            });
            var cancelled = quit.CancelAsync();
            try
            {
                await (block ? entered.Task : cancelled).WaitAsync(guard);
                await reader.MoveNextAsync();
            }
            catch (OperationCanceledException error) when (!guard.IsCancellationRequested)
            {
                Stopped = true;
                OriginalToken = error.CancellationToken == quit.Token;
            }
            finally
            {
                Remaining = reserved();
                release.Set();
                await cancelled.WaitAsync(guard);
            }
            cancellationToken.ThrowIfCancellationRequested();
            int sum = 0;
            await foreach (int value in second.WithCancellation(cancellationToken)) sum += value;
            return sum;
        }

        public ValueTask<int> Add(int value, CancellationToken cancellationToken = default) => ValueTask.FromResult(value);
        public ValueTask Observe(int value) => throw new NotSupportedException();
        public IAsyncEnumerable<int> Count(int count, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public IAsyncEnumerable<int> Map(IAsyncEnumerable<int> items, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    [Test, MatrixDataSource, NotInParallel]
    public async Task PausedNamedInputStopsWithItsOwnEnumerationToken(
        [Matrix(false, true)] bool block, [Matrix(false, true)] bool partialBatch)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        var pipe = "n5-local-input-" + Guid.NewGuid().ToString("N");
        var limits = new NodeLimits { MaxPayloadBytes = 4096, ReceiveBytes = 8192 };
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe)
            .UseLimits(limits).AllowAnonymous("api").Build();
        var service = new PausedInput(block, partialBatch, () => server.Peers.Sessions.Single().ReservedStreamBytes, ct);
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(service, Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub").UseLimits(limits).Build();
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var peer = await client.OpenSessionAsync("hub", ct);
        var proxy = peer.GetProxy<INodeV5Counter>();
        var source = new Counter(0);
        Check(await proxy.Sum(source.Count(100, ct), source.Count(6, ct), ct) == 15,
            "Cancelling one enumeration stopped its sibling.");
        Check(service.Stopped, "A named input consumed another item after local cancellation.");
        Check(service.OriginalToken, "A named input exposed a private linked cancellation token.");
        Check(service.Remaining == 0 && peer.ReservedStreamBytes == 0 && server.Peers.Sessions.Single().ReservedStreamBytes == 0,
            "The cancelled input held credit across a sibling read.");
        Check(await proxy.Add(42, ct) == 42, "Enumerating the cancelled input broke the session.");
    }
}
