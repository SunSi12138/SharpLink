using System.Threading.Tasks.Sources;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.IntegrationTests;

public sealed partial class GlobalUnaryInterceptorTests
{
    [Test]
    [NotInParallel]
    [Arguments("sync")]
    [Arguments("failure")]
    [Arguments("deadline")]
    [Arguments("cancel")]
    [Arguments("early")]
    public async Task StaticReplacementConsumesItsSingleDisposalWithinTheCallBudget(string mode)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = new CancellationTokenSource();
        var clock = new ManualTimeProvider();
        var output = new StaticDisposalSource();
        var sb = SharpLinkServerBuilder.Create();
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseTimeProvider(clock)
            .AddInterceptor(output)
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(static (item, _) => item + 1));
        ConnectTransports(sb, cb, sharedMemory: false);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<IInterceptorTestService>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        var logical = (ISharpLinkClientDrainInspector)client;
        var timed = mode is "sync" or "deadline" or "failure";
        var stream = timed ? proxy.Service.WaitStreamAsync(caller.Token)
            : proxy.Service.FailDuplexAsync(Items(1), caller.Token);
        await using var reader = stream.GetAsyncEnumerator();
        var first = reader.MoveNextAsync();
        Check(first.IsCompletedSuccessfully && first.Result && reader.Current == 8, "synchronous transformed item");

        if (mode is "sync" or "failure")
        {
            output.Complete(fault: mode == "failure");
            var thread = Environment.CurrentManagedThreadId;
            var eof = reader.MoveNextAsync();
            var inline = eof.IsCompleted;
            try
            {
                Check(!await eof && mode == "sync", "normal synchronous EOF");
            }
            catch (InvalidOperationException error) when (mode == "failure" && ReferenceEquals(error, output.Failure)) { }
            Check(inline && output.DisposalThread == thread && output.Registrations == 0,
                "completed disposal stays on the caller without a continuation");
        }
        else
        {
            if (timed)
                clock.Advance(TimeSpan.FromMilliseconds(100)); // Spend part of WaitStreamAsync's 150 ms before EOF.
            Task close = mode == "early" ? reader.DisposeAsync().AsTask() : reader.MoveNextAsync().AsTask();
            try
            {
                await output.Registered.Task.WaitAsync(guard.Token);
                Check(!close.IsCompleted && logical.ActiveCallCount == 1, "the logical call owns a pending disposal");
                if (timed)
                    clock.Advance(TimeSpan.FromMilliseconds(51));
                else
                    caller.Cancel();
                try
                {
                    await close.WaitAsync(guard.Token);
                    throw new InvalidOperationException("Pending disposal swallowed the call terminal.");
                }
                catch (SharpLinkException error) when (timed && error.Code == SharpLinkErrorCode.DeadlineExceeded) { }
                catch (OperationCanceledException error) when (!timed && error.CancellationToken == caller.Token) { }
                Check(logical.ActiveCallCount == 0 && output.Consumptions == 0 && output.Registrations == 1,
                    "the logical call exits before its single physical receipt");
            }
            finally
            {
                output.Complete(fault: true);
                await close.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        await output.Consumed.Task.WaitAsync(guard.Token);
        await reader.DisposeAsync();
        Check(output.Disposals == 1 && output.Consumptions == 1 && logical.ActiveCallCount == 0,
            "the physical disposal and its receipt each have one owner");
    }

    private sealed class StaticDisposalSource : ISharpLinkInterceptor, IAsyncEnumerable<int>, IAsyncEnumerator<int>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _receipt = new() { RunContinuationsAsynchronously = true };
        private int _moves;
        internal int Disposals;
        internal int Consumptions;
        internal int Registrations;
        internal int DisposalThread;
        internal readonly InvalidOperationException Failure = new("static disposal failed");
        internal readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Consumed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(TRequest request, SharpLinkUnaryCallContext context,
            SharpLinkUnaryNext<TRequest, TResponse> next) => ValueTask.FromResult((TResponse)(object)this);

        public int Current => 7;
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;
        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(_moves++ == 0);
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            DisposalThread = Environment.CurrentManagedThreadId;
            return new ValueTask(this, _receipt.Version);
        }

        internal void Complete(bool fault)
        {
            if (fault) _receipt.SetException(Failure);
            else _receipt.SetResult(true);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _receipt.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Interlocked.Increment(ref Registrations);
            _receipt.OnCompleted(continuation, state, token, flags);
            Registered.TrySetResult();
        }
        public void GetResult(short token)
        {
            Interlocked.Increment(ref Consumptions);
            try { _receipt.GetResult(token); }
            finally { Consumed.TrySetResult(); }
        }
    }
}
