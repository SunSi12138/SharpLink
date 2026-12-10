using System.Diagnostics;
using System.Threading.Tasks.Sources;

namespace SharpLink.Benchmarks;

// Persistent workers; no per-RPC probe in the CPU path. QPC is checked once
// per 32 replies. In-flight work at the cut is consumed, never withdrawn.
internal sealed class RpcAllocationBaselineWorkers : IAsyncDisposable
{
    internal const int Batch = 32;
    private readonly CountdownEvent _parked;
    private readonly Worker[] _workers;
    private bool _atBoundary = true;

    internal RpcAllocationBaselineWorkers(IRpcAllocationBaseline rpc, int concurrency)
    {
        _parked = new(concurrency);
        _workers = new Worker[concurrency];
        for (var index = 0; index < concurrency; index++)
            _workers[index] = new Worker(rpc, index, _parked);
    }

    internal Result RunFixed(int perWorker, bool tails = false) => Run(perWorker, 0, tails);
    internal Result RunTimed(long durationTicks, bool tails) => Run(0, durationTicks, tails);

    private Result Run(int fixedCalls, long durationTicks, bool tails)
    {
        _atBoundary = false;
        _parked.Reset(_workers.Length);
        if (tails)
            foreach (var worker in _workers)
                Array.Clear(worker.Histogram);
        long start = Stopwatch.GetTimestamp();
        long deadline = durationTicks == 0 ? 0 : checked(start + durationTicks);
        foreach (var worker in _workers)
            worker.Start(fixedCalls, deadline, tails);
        if (!_parked.Wait(TimeSpan.FromSeconds(45)))
            throw new TimeoutException("closed-loop workers never returned to their physical boundary");
        long done = Stopwatch.GetTimestamp();
        _atBoundary = true;

        int total = 0, min = int.MaxValue;
        Exception? failure = null;
        foreach (var worker in _workers)
        {
            total = checked(total + worker.Completed);
            min = Math.Min(worker.Completed, min);
            failure ??= worker.Error;
        }
        return new(total, min, start, deadline, done, failure);
    }

    internal int[] CollectHistogram()
    {
        if (!_atBoundary)
            throw new InvalidOperationException("cannot read histograms while workers are issuing");
        var sum = new int[LatencyHistogram.BucketCount];
        foreach (var worker in _workers)
            for (var i = 0; i < sum.Length; i++)
                sum[i] = checked(sum[i] + worker.Histogram[i]);
        return sum;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_atBoundary) return;
        foreach (var worker in _workers)
            worker.Stop();
        foreach (var worker in _workers)
            await worker.Completion.ConfigureAwait(false);
        _parked.Dispose();
    }

    internal readonly record struct Result(int Completed, int MinPerWorker, long StartQpc, long DeadlineQpc, long EndQpc,
        Exception? Error);

    private sealed class Worker
    {
        private readonly WorkerSignal _signal;
        private int _fixedCalls;
        private long _deadline;
        private bool _tails;
        internal int[] Histogram { get; } = new int[LatencyHistogram.BucketCount];
        internal int Completed;
        internal Exception? Error;
        internal Task Completion { get; }

        internal Worker(IRpcAllocationBaseline rpc, int slot, CountdownEvent parked)
        {
            _signal = new(parked);
            Completion = WorkAsync(rpc, slot);
        }

        internal void Start(int fixedCalls, long deadline, bool tails)
        {
            (_fixedCalls, _deadline, _tails) = (fixedCalls, deadline, tails);
            _signal.Release(true);
        }

        internal void Stop() => _signal.Release(false);

        private async Task WorkAsync(IRpcAllocationBaseline rpc, int slot)
        {
            while (await _signal.WaitAsync().ConfigureAwait(false))
            {
                Completed = 0;
                Error = null;
                try
                {
                    if (_deadline == 0)
                    {
                        for (int i = 0; i < _fixedCalls; i++)
                        {
                            var issued = _tails ? Stopwatch.GetTimestamp() : 0;
                            var result = await rpc.AddAsync(slot, i).ConfigureAwait(false);
                            var ticks = _tails ? Stopwatch.GetTimestamp() - issued : 0;
                            if (result != slot + i)
                                throw new InvalidOperationException("wrong SHM Unary result");
                            if (_tails)
                                Histogram[LatencyHistogram.Index(ticks)]++;
                            Completed++;
                        }
                    }
                    else if (_tails)
                    {
                        while (Stopwatch.GetTimestamp() < _deadline)
                        {
                            int end = Completed + Batch;
                            while (Completed < end)
                            {
                                int payload = Completed & 0xffff;
                                long issued = Stopwatch.GetTimestamp();
                                int result = await rpc.AddAsync(slot, payload).ConfigureAwait(false);
                                long ticks = Stopwatch.GetTimestamp() - issued;
                                if (result != slot + payload)
                                    throw new InvalidOperationException("wrong SHM Unary tail result");
                                Histogram[LatencyHistogram.Index(ticks)]++;
                                Completed++;
                            }
                        }
                    }
                    else
                    {
                        while (Stopwatch.GetTimestamp() < _deadline)
                        {
                            int end = Completed + Batch;
                            while (Completed < end)
                            {
                                int payload = Completed & 0xffff;
                                if (await rpc.AddAsync(slot, payload).ConfigureAwait(false) != slot + payload)
                                    throw new InvalidOperationException("wrong SHM Unary result");
                                Completed++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Error = ex;
                }
            }
        }
    }

    private sealed class WorkerSignal(CountdownEvent parked) : IValueTaskSource<bool>
    {
        private readonly Lock _gate = new();
        private ManualResetValueTaskSourceCore<bool> _source = new() { RunContinuationsAsynchronously = true };

        internal ValueTask<bool> WaitAsync()
        {
            lock (_gate)
            {
                _source.Reset();
                return new(this, _source.Version);
            }
        }

        internal void Release(bool work)
        {
            lock (_gate)
                _source.SetResult(work);
        }

        public bool GetResult(short token)
        {
            lock (_gate)
                return _source.GetResult(token);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            lock (_gate)
                return _source.GetStatus(token);
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            lock (_gate)
            {
                _source.OnCompleted(continuation, state, token, flags);
                parked.Signal();
            }
        }
    }
}
