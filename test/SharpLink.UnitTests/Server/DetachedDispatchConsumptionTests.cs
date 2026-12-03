using System.Threading.Tasks.Sources;
using static SharpLink.UnitTests.Server.SharpLinkServerRequestScopeReviewTests;

namespace SharpLink.UnitTests.Server;

public class DetachedDispatchConsumptionTests
{
    [Test]
    public async Task CompletedSourcesAreConsumedExactlyOnceIncludingFaultAndCancellation()
    {
        using var loggerFactory = new ScopeCaptureLoggerFactory();
        var stub = new ControlledStub(StubBehavior.CompleteSynchronously, loggerFactory.CreateLogger("detached-dispatch"));
        await using var harness = new DispatchHarness(loggerFactory, stub);

        harness.Server.ObserveDetachedDispatch(ValueTask.CompletedTask);
        foreach (var error in new Exception?[] { null, new InvalidOperationException("fault"), new OperationCanceledException() })
        {
            var source = new Source();
            source.Publish(error);
            harness.Server.ObserveDetachedDispatch(source.AsValueTask());
            await source.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(source.GetResultCount).IsEqualTo(1);
            await Assert.That(source.RegistrationCount).IsEqualTo(0);
        }
    }

    [Test]
    public async Task PendingSourcesRemainIndependentAndAreConsumedOnceOnCompletion()
    {
        using var loggerFactory = new ScopeCaptureLoggerFactory();
        var stub = new ControlledStub(StubBehavior.CompleteSynchronously, loggerFactory.CreateLogger("detached-dispatch"));
        await using var harness = new DispatchHarness(loggerFactory, stub);

        // Exceed one stripe's retained capacity. Complete in reverse order and
        // repeat to exercise reuse, fallback allocation and cross-thread return.
        for (var round = 0; round < 4; round++)
        {
            var sources = new Source[33];
            for (var i = 0; i < sources.Length; i++)
            {
                var source = sources[i] = new Source();
                harness.Server.ObserveDetachedDispatch(source.AsValueTask());
                await Assert.That(source.GetResultCount).IsEqualTo(0);
                await Assert.That(source.RegistrationCount).IsEqualTo(1);
                await Assert.That(source.Flags).IsEqualTo(ValueTaskSourceOnCompletedFlags.None);
            }

            await Task.Run(() =>
            {
                for (var i = sources.Length - 1; i >= 0; i--)
                    sources[i].Publish(i % 3 == 0 ? new InvalidOperationException("fault") :
                        i % 3 == 1 ? new OperationCanceledException() : null);
            });

            foreach (var source in sources)
            {
                await source.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
                await Assert.That(source.GetResultCount).IsEqualTo(1);
                await Assert.That(source.RegistrationCount).IsEqualTo(1);
            }
        }
    }

    [Test]
    public async Task CompletionRacingRegistrationIsStillConsumedOnce()
    {
        using var loggerFactory = new ScopeCaptureLoggerFactory();
        var stub = new ControlledStub(StubBehavior.CompleteSynchronously, loggerFactory.CreateLogger("detached-dispatch"));
        await using var harness = new DispatchHarness(loggerFactory, stub);

        for (var i = 0; i < 256; i++)
        {
            var source = new Source();
            var publisher = Task.Run(() => source.Publish(null));
            harness.Server.ObserveDetachedDispatch(source.AsValueTask());
            await publisher;
            await source.Consumed.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(source.GetResultCount).IsEqualTo(1);
            await Assert.That(source.RegistrationCount <= 1).IsTrue();
        }
    }

    private sealed class Source : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private readonly TaskCompletionSource _consumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _getResultCount;
        private int _registrationCount;

        internal Task Consumed => _consumed.Task;
        internal int GetResultCount => Volatile.Read(ref _getResultCount);
        internal int RegistrationCount => Volatile.Read(ref _registrationCount);
        internal ValueTaskSourceOnCompletedFlags Flags { get; private set; }
        internal ValueTask AsValueTask() => new(this, _core.Version);

        internal void Publish(Exception? error)
        {
            if (error is null)
                _core.SetResult(true);
            else
                _core.SetException(error);
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            Flags = flags;
            Interlocked.Increment(ref _registrationCount);
            _core.OnCompleted(continuation, state, token, flags);
        }

        public void GetResult(short token)
        {
            try
            {
                if (Interlocked.Increment(ref _getResultCount) != 1)
                    throw new InvalidOperationException("The dispatch result was consumed more than once.");
                _core.GetResult(token);
            }
            finally
            {
                _consumed.TrySetResult();
            }
        }
    }
}
