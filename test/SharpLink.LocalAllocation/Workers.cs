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

    internal Outcomes Run(int count, bool invoke, LatencyBlocks? latency = null)
    {
        if (latency is not null && (_workers.Length != 1 || !invoke || count != latency.RpcCount))
            throw new ArgumentException("a tail window must be one complete c1 RPC sequence", nameof(latency));
        _atBoundary = false;
        _parked.Reset(_workers.Length);
        foreach (var worker in _workers) worker.Start(count, invoke, latency);
        var watchdog = TimeSpan.FromSeconds(latency is null ? 65 : LatencyBlocks.WatchdogSeconds);
        if (!_parked.Wait(watchdog))
        {
            var completed = 0;
            foreach (var worker in _workers)
                completed += Volatile.Read(ref worker.Completed);
            throw new TimeoutException($"Worker did not return to its logical boundary (completed {completed}/{checked(count * _workers.Length)} within {watchdog.TotalSeconds}s).");
        }
        _atBoundary = true;
        var result = new Outcomes();
        foreach (var w in _workers)
            result = new(result.Completed + w.Completed, result.Success + w.Success, result.Deadline + w.Deadline,
                result.CallerCancel + w.CallerCancel, result.ClientPending + w.ClientPending, result.Items + w.Items,
                result.Error ?? w.Error);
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
        private bool _invoke;
        private LatencyBlocks? _latency;
        internal int Completed, Success, Deadline, CallerCancel, ClientPending, Items;
        internal Exception? Error;
        internal Task Completion { get; }

        internal Worker(Shape shape, IRpcAllocationBaseline? plain, ILocalModes? modes, int slot, CountdownEvent parked)
        {
            _signal = new(parked);
            Completion = WorkAsync(shape, plain, modes, slot);
        }

        internal void Start(int iterations, bool invoke, LatencyBlocks? latency)
        {
            (_iterations, _invoke, _latency) = (iterations, invoke, latency);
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
                    var latency = _latency;
                    var recorder = latency?.StartRecording() ?? default;
                    for (var i = 0; i < _iterations; i++)
                    {
                        if (!_invoke)
                        {
                            GC.KeepAlive(_signal);
                            Completed++;
                            continue;
                        }
                        var t = latency is not null ? Stopwatch.GetTimestamp() : 0;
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
                        else
                        {
                            var response = plain is not null ? plain.AddAsync(slot, i) :
                                shape.IsRetry ? modes!.RetryAsync(slot, i) : modes!.ExplicitAsync(slot, i);
                            if (!response.IsCompleted) ClientPending++;
                            if (await response.ConfigureAwait(false) != slot + i)
                                throw new InvalidOperationException("wrong integer result");
                            Success++;
                        }
                        if (latency is not null) recorder.Record(Stopwatch.GetTimestamp() - t);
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
