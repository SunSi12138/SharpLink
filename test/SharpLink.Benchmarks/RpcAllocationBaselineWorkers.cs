using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace SharpLink.Benchmarks;

// One state machine per worker lives for the whole profile, prepared and parked before any
// precise count. No delegate, task conversion or adapter is created per invocation.
internal sealed class RpcAllocationBaselineWorkers : IAsyncDisposable
{
    private static readonly TimeSpan s_windowTimeout = TimeSpan.FromMinutes(2);
    private readonly CountdownEvent _parked;
    private readonly Worker[] _workers;
    private bool _atBoundary;

    internal RpcAllocationBaselineWorkers(IRpcAllocationBaseline rpc, int concurrency)
    {
        _parked = new(concurrency);
        _workers = new Worker[concurrency];
        for (var index = 0; index < concurrency; index++)
            _workers[index] = new Worker(rpc, index, _parked);
        _atBoundary = true; // The first incomplete await registers before WorkAsync returns.
    }

    internal WorkerResult RunWindow(int perWorker, bool invokeRpc)
    {
        _atBoundary = false;
        _parked.Reset(_workers.Length);
        foreach (var worker in _workers)
            worker.Start(perWorker, invokeRpc);
        if (!_parked.Wait(s_windowTimeout))
            throw new TimeoutException("Allocation workers did not return to the sample boundary.");
        _atBoundary = true;

        int operations = 0, pending = 0;
        Exception? failure = null;
        foreach (var worker in _workers)
        {
            operations += worker.Completed;
            pending += worker.PendingObserved;
            failure ??= worker.Error;
        }
        return new(operations, pending, failure);
    }

    public async ValueTask DisposeAsync()
    {
        // A stuck worker owns its signal and may still observe the countdown. The report fails
        // and the process exits; do not stop or dispose a signal that is still in use.
        if (!_atBoundary)
            return;
        foreach (var worker in _workers)
            worker.Stop();
        foreach (var worker in _workers)
            await worker.Completion.ConfigureAwait(false);
        _parked.Dispose();
    }

    internal readonly record struct WorkerResult(int Completed, int ClientPendingObserved, Exception? Error);

    private sealed class Worker
    {
        private readonly WorkerSignal _signal;
        private int _iterations;
        private bool _invokeRpc;

        internal int Completed { get; private set; }
        internal int PendingObserved { get; private set; }
        internal Exception? Error { get; private set; }
        internal Task Completion { get; }

        internal Worker(IRpcAllocationBaseline rpc, int slot, CountdownEvent parked)
        {
            _signal = new(parked);
            Completion = WorkAsync(rpc, slot);
        }

        internal void Start(int iterations, bool invokeRpc)
        {
            (_iterations, _invokeRpc) = (iterations, invokeRpc);
            _signal.Release(continueWorking: true);
        }

        internal void Stop() => _signal.Release(continueWorking: false);

        private async Task WorkAsync(IRpcAllocationBaseline rpc, int slot)
        {
            while (await _signal.WaitAsync().ConfigureAwait(false))
            {
                Completed = 0;
                PendingObserved = 0;
                Error = null;
                try
                {
                    for (var i = 0; i < _iterations; i++)
                    {
                        if (_invokeRpc)
                        {
                            var result = rpc.AddAsync(slot, i);
                            if (!result.IsCompleted)
                                PendingObserved++;
                            if (await result.ConfigureAwait(false) != slot + i)
                                throw new InvalidOperationException("The generated call returned an incorrect result.");
                        }
                        else
                        {
                            GC.KeepAlive(_signal); // Same workers/countdown, no transport or payload.
                        }
                        Completed++;
                    }
                }
                catch (Exception error)
                {
                    Error = error;
                }
            }
        }
    }

    private sealed class WorkerSignal(CountdownEvent parked) : IValueTaskSource<bool>
    {
        private readonly Lock _gate = new();
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };

        internal ValueTask<bool> WaitAsync()
        {
            lock (_gate)
            {
                _core.Reset();
                return new(this, _core.Version);
            }
        }

        internal void Release(bool continueWorking)
        {
            lock (_gate)
                _core.SetResult(continueWorking);
        }

        public bool GetResult(short token)
        {
            lock (_gate)
                return _core.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            lock (_gate)
                return _core.GetStatus(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            lock (_gate)
            {
                _core.OnCompleted(continuation, state, token, flags);
                // The worker has consumed any last result, completed this round and registered
                // its next wait before exposing the logical window boundary to the coordinator.
                parked.Signal();
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void InjectTailAllocation(int bytes) => GC.KeepAlive(new byte[bytes]);
}
