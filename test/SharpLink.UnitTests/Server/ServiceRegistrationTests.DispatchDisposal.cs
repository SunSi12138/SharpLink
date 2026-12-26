using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public partial class ServiceRegistrationTests
{
    [Test]
    [Arguments("success")]
    [Arguments("service-cancel")]
    [Arguments("scope-cancel")]
    [Arguments("both-fail")]
    public async Task DispatchDisposalShouldOwnEachPendingReceiptOnce(string scenario)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = new OperationCanceledException(cancellation.Token);
        var first = new InvalidOperationException("service failed");
        var second = new InvalidOperationException("scope failed");
        var service = new DisposalGate();
        var scope = new DisposalGate();
        var lease = new ServiceLease(service, scope, disposeService: true);

        var receipt = lease.DisposeForDispatchAsync();
        await service.Registered.Task.WaitAsync(guard.Token);
        var completion = receipt.AsTask();
        Ensure(receipt == new ValueTask(completion), "only a Task-backed pending receipt may escape to dispatch");
        Ensure(!completion.IsCompleted && scope.Started == 0, "service holds the scope until consumption");
        service.Complete(scenario switch
        {
            "service-cancel" => cancelled,
            "both-fail" => first,
            _ => null
        });
        await scope.Registered.Task.WaitAsync(guard.Token);
        Ensure(service.Consumed == 1 && !completion.IsCompleted, "scope waits after service cleanup");
        scope.Complete(scenario switch
        {
            "scope-cancel" => cancelled,
            "both-fail" => second,
            _ => null
        });

        if (scenario == "success")
            await completion.WaitAsync(guard.Token);
        else
        {
            var failure = await CaptureAsync(() => completion.WaitAsync(guard.Token));
            if (scenario == "both-fail")
                Ensure(failure is AggregateException { InnerExceptions: [var a, var b] } &&
                    ReferenceEquals(first, a) && ReferenceEquals(second, b), "preserve service then scope failures");
            else
                Ensure(completion.IsCanceled && failure is OperationCanceledException error &&
                    error.CancellationToken == cancellation.Token, "preserve cancellation and its token");
        }
        Ensure(service.Started == 1 && service.Consumed == 1 && scope.Started == 1 && scope.Consumed == 1,
            "both physical owners must be disposed and consumed exactly once");
    }

    private sealed class DisposalGate : IServiceScope, IAsyncDisposable, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _receipt = new() { RunContinuationsAsynchronously = true };
        internal readonly TaskCompletionSource Registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Started;
        internal int Consumed;
        public IServiceProvider ServiceProvider { get; } = new EmptyServiceProvider();

        public void Dispose() => throw new InvalidOperationException("Expected async disposal.");

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Started);
            return new ValueTask(this, _receipt.Version);
        }

        internal void Complete(Exception? error)
        {
            if (error is null)
                _receipt.SetResult(true);
            else
                _receipt.SetException(error);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _receipt.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _receipt.OnCompleted(continuation, state, token, flags);
            Registered.SetResult();
        }

        public void GetResult(short token)
        {
            Interlocked.Increment(ref Consumed);
            _receipt.GetResult(token);
        }
    }
}
