using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    private sealed class ReplacementCleanupException : Exception { }

    private sealed class ReplacementCleanupTrace : TraceListener
    {
        internal readonly TaskCompletionSource Reported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? message) => Write(message);
        public override void Write(string? message)
        {
            if (message?.Contains(nameof(ReplacementCleanupException), StringComparison.Ordinal) == true)
                Reported.TrySetResult();
        }
    }

    private sealed class FailingReplacement(string failure) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        internal readonly SharpLinkException ReadError = new(SharpLinkErrorCode.InvalidArgument, 321, "read");
        internal readonly ReplacementCleanupException CleanupError = new();
        internal readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Disposals;
        private int _position;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public int Current => _position == 2 && failure == "current" ? throw ReadError : _position;

        public ValueTask<bool> MoveNextAsync()
        {
            if (++_position == 1) return new(true);
            if (failure == "move") return ValueTask.FromException<bool>(ReadError);
            return new(_position == 2 && failure != "eof");
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            Closing.TrySetResult();
            if (failure == "current") throw CleanupError;
            return new(Resume.Task);
        }
    }

    [Test]
    [NotInParallel]
    [Arguments("move", false, false)]
    [Arguments("current", false, false)]
    [Arguments("move", true, false)]
    [Arguments("current", true, false)]
    [Arguments("hook", true, false)]
    [Arguments("move", true, true)]
    [Arguments("eof", false, false)]
    [Arguments("eof", true, false)]
    [Arguments("abandon", true, false)]
    public async Task ReplacementCleanupPreservesTheFirstStreamFailure(string failure, bool hooks, bool expireDuringCleanup)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var clock = new ManualTimeProvider();
        var limit = TimeSpan.FromMilliseconds(100);
        var pipe = "n5-intercept-cleanup-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api").Build();
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(clock)).UseLimits(new() { CallTimeout = limit }).Build();
        var source = new FailingReplacement(failure);
        var replace = SharpLinkInterceptorRegistration.Around<int, IAsyncEnumerable<int>>(
            (_, _, _) => ValueTask.FromResult<IAsyncEnumerable<int>>(source));
        var add = SharpLinkInterceptorRegistration.ResponseMessages<int>(static (value, _) => value + 1);
        var scale = SharpLinkInterceptorRegistration.ResponseMessages<int>((value, _) =>
            failure == "hook" && value == 2 ? throw source.ReadError : value * 10);
        await client.ReplaceInterceptorsAsync(hooks ? [replace, add, scale] : [replace], outbound: true);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var proxy = (await client.ConnectAsync("hub", ct)).GetProxy<INodeV5Counter>();
        using var samples = new FailureSamples();
        using var listener = new ReplacementCleanupTrace();
        Trace.Listeners.Add(listener);
        try
        {
            var reader = proxy.Count(2, ct).GetAsyncEnumerator();
            Check(await reader.MoveNextAsync() && reader.Current == (hooks ? 11 : 1), "Lost the transformed prefix.");
            Task terminal = failure == "abandon" ? reader.DisposeAsync().AsTask() : reader.MoveNextAsync().AsTask();
            await source.Closing.Task.WaitAsync(ct);
            var change = await client.ReplaceInterceptorsAsync([], outbound: true);
            if (expireDuringCleanup)
            {
                clock.Advance(limit);
                await ExpectAsync<SharpLinkException>(() => terminal.WaitAsync(ct), e => ReferenceEquals(e, source.ReadError));
                Check(change.Retirement.RemainingStreams == 1, "The late disposal lost its stream lease.");
            }
            if (failure != "current") source.Resume.SetException(source.CleanupError);
            bool readFailed = failure is "move" or "current" or "hook";
            Exception expected = readFailed ? source.ReadError : source.CleanupError;
            await ExpectAsync<Exception>(() => terminal.WaitAsync(ct), e => ReferenceEquals(e, expected));
            if (failure != "abandon") await reader.DisposeAsync();
            await change.Retirement.WaitAsync(ct);
            if (readFailed) await listener.Reported.Task.WaitAsync(ct);
            Check(source.Disposals == 1 && samples.Attempts.Length == 0, "Unexpected cleanup or transport work.");
            CheckFailureEvent(samples.Calls.Single(), readFailed ? source.ReadError.Code : SharpLinkErrorCode.Internal,
                "Interceptor", "application", false, readFailed ? 321 : 0, 0, false);
        }
        finally
        {
            source.Resume.TrySetResult();
            Trace.Listeners.Remove(listener);
        }
    }
}
