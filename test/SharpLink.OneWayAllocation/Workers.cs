using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

// M01's persistent/countdown worker protocol; only the generated call chosen by each
// worker varies. Completing the last RPC is not sufficient: its next wait must register.
internal sealed class Workers : IAsyncDisposable
{
    private readonly CountdownEvent _parked;
    private readonly Worker[] _workers;
    private bool _atBoundary = true;
    internal Workers(Shape shape, IRpcAllocationBaseline? plain, ILocalModes? modes)
    {
        _parked = new(shape.Concurrency);
        _workers = new Worker[shape.Concurrency];
        for (var i = 0; i < _workers.Length; i++)
            _workers[i] = new Worker(shape, plain, modes, i, _parked);
    }

    internal readonly record struct Outcomes(int Completed, int Success, int Deadline, int CallerCancel,
        int ClientPending, int Items, Exception? Error);

    internal Outcomes Run(int count, bool invoke, bool latency)
    {
        _atBoundary = false;
        _parked.Reset(_workers.Length);
        foreach (var worker in _workers) worker.Start(count, invoke, latency);
        if (!_parked.Wait(TimeSpan.FromSeconds(65)))
            throw new TimeoutException("Worker did not return to its logical boundary.");
        _atBoundary = true;
        var result = new Outcomes();
        foreach (var w in _workers)
            result = new(result.Completed + w.Completed, result.Success + w.Success, result.Deadline + w.Deadline,
                result.CallerCancel + w.CallerCancel, result.ClientPending + w.ClientPending, result.Items + w.Items,
                result.Error ?? w.Error);
        return result;
    }

    internal int[] Histogram()
    {
        var result = new int[LatencyHistogram.BucketCount];
        foreach (var w in _workers)
            for (var i = 0; i < result.Length; i++)
                result[i] += w.Histogram[i];
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_atBoundary) return;
        foreach (var w in _workers) w.Stop();
        foreach (var w in _workers) await w.Completion.ConfigureAwait(false);
        _parked.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Inject(int size) => GC.KeepAlive(new byte[size]);

    private sealed class Worker
    {
        private static readonly string s_payload = new('p', 1024);
        private readonly WorkerSignal _signal;
        private int _iterations;
        private bool _invoke, _latency;
        internal int Completed, Success, Deadline, CallerCancel, ClientPending, Items;
        internal Exception? Error;
        internal int[] Histogram { get; } = new int[LatencyHistogram.BucketCount];
        internal Task Completion { get; }

        internal Worker(Shape shape, IRpcAllocationBaseline? plain, ILocalModes? modes, int slot, CountdownEvent parked)
        {
            _signal = new(parked);
            Completion = WorkAsync(shape, plain, modes, slot);
        }

        internal void Start(int iterations, bool invoke, bool latency)
        {
            (_iterations, _invoke, _latency) = (iterations, invoke, latency);
            if (latency) Array.Clear(Histogram);
            _signal.Release(true);
        }
        internal void Stop() => _signal.Release(false);

        private async Task WorkAsync(Shape shape, IRpcAllocationBaseline? plain, ILocalModes? modes, int slot)
        {
            while (await _signal.WaitAsync().ConfigureAwait(false))
            {
                Completed = Success = Deadline = CallerCancel = ClientPending = Items = 0;
                Error = null;
                try
                {
                    for (var i = 0; i < _iterations; i++)
                    {
                        if (!_invoke)
                        {
                            GC.KeepAlive(_signal);
                            Completed++;
                            continue;
                        }
                        var t = _latency ? Stopwatch.GetTimestamp() : 0;
                        if (shape.IsExpiry)
                        {
                            try
                            {
                                var wait = modes!.ExpireAsync(slot);
                                if (!wait.IsCompleted) ClientPending++;
                                _ = await wait.ConfigureAwait(false);
                                throw new InvalidOperationException("A real deadline was expected.");
                            }
                            catch (SharpLinkException ex) when (ex.Code == SharpLinkErrorCode.DeadlineExceeded) { Deadline++; }
                        }
                        else if (shape.IsCancel)
                        {
                            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));
                            try
                            {
                                var wait = modes!.CancelAsync(slot, cts.Token);
                                if (!wait.IsCompleted) ClientPending++;
                                _ = await wait.ConfigureAwait(false);
                                throw new InvalidOperationException("Caller cancellation was expected.");
                            }
                            catch (OperationCanceledException ex) when (cts.IsCancellationRequested && ex.CancellationToken == cts.Token)
                            { CallerCancel++; }
                        }
                        else if (shape.IsStream)
                        {
                            var items = 0;
                            await foreach (var item in modes!.DownloadAsync(shape.ItemCount).ConfigureAwait(false))
                            {
                                if (item != items++) throw new InvalidOperationException("stream item order");
                            }
                            if (items != shape.ItemCount) throw new InvalidOperationException("stream item count");
                            Items += items;
                            Success++;
                        }
                        else if (shape.IsPayload)
                        {
                            var response = modes!.EchoAsync(s_payload);
                            if (!response.IsCompleted) ClientPending++;
                            if (!string.Equals(await response.ConfigureAwait(false), s_payload, StringComparison.Ordinal))
                                throw new InvalidOperationException("payload did not roundtrip");
                            Success++;
                        }
                        else if (shape.Spill)
                        {
                            var response = modes!.SendSpillAsync(new(i));
                            if (!response.IsCompleted) ClientPending++;
                            if (await response.ConfigureAwait(false) != i)
                                throw new InvalidOperationException("spill payload did not roundtrip");
                            Success++;
                        }
                        else if (shape.OneWay)
                        {
                            var emission = shape.Timed ? modes!.PublishTimedValueAsync(i) : modes!.PublishValueAsync(i);
                            if (!emission.IsCompleted) ClientPending++;
                            await emission.ConfigureAwait(false);
                            Success++;
                        }
                        else
                        {
                            var response = plain is not null ? plain.AddAsync(slot, i) :
                                shape.IsRetry ? modes!.RetryAsync(slot, i) : modes!.ExplicitAsync(slot, i);
                            if (!response.IsCompleted) ClientPending++;
                            if (await response.ConfigureAwait(false) != slot + i)
                                throw new InvalidOperationException("wrong integer result");
                            Success++;
                        }
                        if (_latency) Histogram[LatencyHistogram.Index(Stopwatch.GetTimestamp() - t)]++;
                        Completed++;
                    }
                }
                catch (Exception e) { Error = e; }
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
        internal void Release(bool work) { lock (_gate) _core.SetResult(work); }
        public bool GetResult(short token) { lock (_gate) return _core.GetResult(token); }
        public ValueTaskSourceStatus GetStatus(short token) { lock (_gate) return _core.GetStatus(token); }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            lock (_gate)
            {
                _core.OnCompleted(continuation, state, token, flags);
                parked.Signal();
            }
        }
    }
}
