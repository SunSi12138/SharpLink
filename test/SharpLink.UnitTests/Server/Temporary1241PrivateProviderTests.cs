using Microsoft.Extensions.DependencyInjection;
using SharpLink.Server;

namespace SharpLink.UnitTests.Server;

public sealed class Temporary1241PrivateProviderTests
{
    [Test]
    public async Task PendingServiceAndScopeRetainOrderErrorsAndOriginalContext()
    {
        var ambient = new AsyncLocal<int> { Value = 17 };
        var service = new PendingDisposal(() => ambient.Value = 31);
        var readScopeAmbient = 0;
        var provider = new PendingScope(() => Volatile.Write(ref readScopeAmbient, ambient.Value));
        var lease = new ServiceLease(service, provider, disposeService: true);
        var completion = lease.DisposeForAwaitingCallAsync();
        Require(!completion.IsCompleted && service.Calls == 1 && provider.Gate.Calls == 0 &&
            ambient.Value == 17, "service cleanup happens first and does not leak its synchronous context");
        var first = new InvalidOperationException("service-first");
        var second = new InvalidOperationException("scope-second");
        service.Finish.SetException(first);
        await provider.Gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(!completion.IsCompleted && Volatile.Read(ref readScopeAmbient) == 31 && ambient.Value == 17,
            "provider release follows in the captured original disposal context");
        provider.Gate.Finish.SetException(second);
        AggregateException? issued = null;
        try { await completion; }
        catch (AggregateException fault) { issued = fault; }
        Require(issued is not null && issued.InnerExceptions.Count == 2 &&
            ReferenceEquals(issued.InnerExceptions[0], first) && ReferenceEquals(issued.InnerExceptions[1], second) &&
            service.Calls == 1 && provider.Gate.Calls == 1 && ambient.Value == 17,
            "error identity/order, unique disposal, and caller context are preserved");
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private sealed class PendingDisposal(Action action) : IAsyncDisposable
    {
        internal int Calls;
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Calls);
            action();
            Entered.TrySetResult();
            return new ValueTask(Finish.Task);
        }
    }

    private sealed class PendingScope(Action action) : IServiceScope, IAsyncDisposable
    {
        internal PendingDisposal Gate { get; } = new(action);
        public IServiceProvider ServiceProvider => throw new NotSupportedException();
        public void Dispose() => throw new InvalidOperationException("expected the asynchronous provider");
        public ValueTask DisposeAsync() => Gate.DisposeAsync();
    }
}
