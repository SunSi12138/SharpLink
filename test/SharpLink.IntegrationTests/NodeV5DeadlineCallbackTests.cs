using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class NodeV5Tests
{
    [Test]
    [NotInParallel]
    [Arguments("service", false)]
    [Arguments("service", true)]
    [Arguments("upload", false)]
    [Arguments("upload", true)]
    [Arguments("oneway", false)]
    [Arguments("oneway", true)]
    [Arguments("interceptor", false)]
    [Arguments("interceptor", true)]
    public async Task ThrowingCancellationCallbackCannotEscapeOrChangeTheRpcTerminal(string stage, bool cancel)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = guard.Token;
        using var caller = new CancellationTokenSource();
        var limit = TimeSpan.FromMilliseconds(100);
        // Advance just the side under test. A simultaneous remote timeout must
        // not conceal the client timer path or vice versa.
        var serverClock = new ManualTimeProvider();
        var clientClock = new ManualTimeProvider();
        var clock = stage == "service" ? serverClock : clientClock;
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var callbacks = 0;

        async ValueTask<int> HoldAsync(CancellationToken token)
        {
            using var registration = token.Register(() =>
            {
                Interlocked.Increment(ref callbacks);
                notified.TrySetResult();
                // Even if this callback blocks, the outbound interceptor's
                // logical waiter must finish without waiting for user code.
                if (stage is "interceptor" or "oneway" or "upload") release.Wait(ct);
                throw new InvalidOperationException("Application cancellation callback failed.");
            });
            entered.TrySetResult(token);
            try
            {
                await notified.Task.WaitAsync(ct);
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Callback ran without cancellation.");
            }
            finally { exited.TrySetResult(); }
        }

        async IAsyncEnumerable<int> Upload([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return await HoldAsync(token);
        }

        var pipe = "n5-callback-" + Guid.NewGuid().ToString("N");
        await using var server = SharpLinkNode.CreateBuilder().ListenPipe("api", pipe).AllowAnonymous("api")
            .ConfigureRuntime(b => b.UseTimeProvider(serverClock)).UseLimits(new() { CallTimeout = limit }).Build();
        var instance = new Counter(2)
        {
            Nested = (value, token) => value == 42 ? new ValueTask<int>(value) : HoldAsync(token)
        };
        await using var registration = await server.CreateServiceAsync<INodeV5Counter>(instance, Expose.On("api"), ct);
        await using var uploadService = await server.CreateServiceAsync<IEmitV5>(new EmitV5Service(), Expose.On("api"), ct);
        await using var client = SharpLinkNode.CreateBuilder().DialPipe("hub", pipe).AllowAnonymous("hub")
            .ConfigureRuntime(b => b.UseTimeProvider(clientClock)).UseLimits(new() { CallTimeout = limit }).Build();
        if (stage == "interceptor")
            await client.ReplaceInterceptorsAsync([SharpLinkInterceptorRegistration.Around<int, int>(
                (_, context, _) => HoldAsync(context.CancellationToken))], outbound: true, cancellationToken: ct);
        await Task.WhenAll(server.StartAsync(ct), client.StartAsync(ct));
        var session = await client.ConnectAsync("hub", ct);
        var proxy = session.GetProxy<INodeV5Counter>();
        using var samples = stage == "oneway" ? new FailureSamples() : null;
        Task call = stage == "oneway" ? session.GetProxy<IEmitV5>().PostAsync(Upload(), caller.Token).AsTask()
            : stage == "upload" ? proxy.Sum(Upload(), instance.Count(0, ct), caller.Token).AsTask()
            : proxy.Add(39, caller.Token).AsTask();
        try
        {
            var business = await entered.Task.WaitAsync(ct);
            clock.Advance(limit - TimeSpan.FromTicks(1));
            Check(!business.IsCancellationRequested && !call.IsCompleted, "Premature cancellation.");
            if (cancel)
            {
                caller.Cancel();
                await ExpectAsync<OperationCanceledException>(() => call.WaitAsync(ct),
                    error => error.CancellationToken == caller.Token);
            }
            else
            {
                // ManualTimeProvider invokes timers inline. Any callback
                // exception escaping that boundary fails this test directly.
                clock.Advance(TimeSpan.FromTicks(1));
                await ExpectAsync<SharpLinkException>(() => call.WaitAsync(ct),
                    error => error.Code == SharpLinkErrorCode.DeadlineExceeded);
            }
            if (samples != null)
                CheckFailureEvent(samples.Calls.Single(),
                    cancel ? SharpLinkErrorCode.Cancelled : SharpLinkErrorCode.DeadlineExceeded,
                    "Upload", cancel ? "caller" : "deadline", true);
            await notified.Task.WaitAsync(ct);
            Check(business.IsCancellationRequested && !ct.IsCancellationRequested, "Wrong token cancelled.");
        }
        finally { release.Set(); }
        await exited.Task.WaitAsync(ct);
        if (stage == "interceptor")
        {
            var change = await client.ReplaceInterceptorsAsync([], outbound: true, cancellationToken: ct);
            await change.Retirement.WaitAsync(ct);
        }
        while (server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
        Check(session.IsActive && await proxy.Add(40, ct) == 42, "Cancellation poisoned the session.");
        Check(callbacks == 1, "The registration did not run exactly once.");
    }
}
