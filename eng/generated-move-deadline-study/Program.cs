global using System;
global using System.Collections.Generic;
global using System.Threading;
global using System.Threading.Tasks;

using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;

namespace SharpLink.GeneratedMoveDeadlineStudy;

// Source-linked attribution probe. This is deliberately separate from the stock
// allocation gates and does not qualify generated TCP, throughput, or tail latency.
internal static class Program
{
    private static async Task Main(string[] args)
    {
        if (args.Length != 6)
            throw new ArgumentException("Expected: output.json streams items task|source pending|completed timed|untimed");
        var streams = int.Parse(args[1]);
        var items = int.Parse(args[2]);
        if (streams <= 0 || items < 0)
            throw new ArgumentOutOfRangeException(nameof(args));
        var sourceBacked = args[3] == "source";
        var pending = args[4] == "pending";
        var timed = args[5] == "timed";
        var driver = new SourceDriver(sourceBacked);
        var provider = new CountingTimeProvider();

        await RunAsync(driver, provider, Math.Min(streams, 128), items, pending, timed).ConfigureAwait(false);
        driver.AssertDrained();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var timersBefore = provider.TimerCreates;
        var consumedBefore = driver.Consumptions;
        var readsBefore = driver.SourceGetResultCalls;
        var registrationsBefore = driver.ConsumerRegistrations;
        var bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
        var timedPending = await RunAsync(driver, provider, streams, items, pending, timed).ConfigureAwait(false);
        driver.AssertDrained();
        var allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - bytesBefore;
        var timers = provider.TimerCreates - timersBefore;
        var consumed = driver.Consumptions - consumedBefore;
        var reads = driver.SourceGetResultCalls - readsBefore;
        var registrations = driver.ConsumerRegistrations - registrationsBefore;
        var operations = checked((long)streams * items);

        if (timedPending != (pending && timed ? operations : 0))
            throw new InvalidOperationException("The actual pending path count differs from the requested profile.");
#if CANDIDATE
        var expectedTimers = pending && timed && items > 0 ? streams : 0;
#else
        var expectedTimers = pending && timed ? operations : 0;
#endif
        if (timers != expectedTimers || consumed != operations)
            throw new InvalidOperationException("Timer/source-consumption oracle failed.");
        if (registrations != (pending ? operations : 0) || reads != (sourceBacked ? operations : 0))
            throw new InvalidOperationException("Consumer-registration or single-GetResult oracle failed.");

        var result = new
        {
            kind = "source-linked-component-attribution",
            scope = "successful generated-MoveNext wait organization; no transport or send",
            runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            serverGC = GCSettings.IsServerGC,
            tieredCompilation = false,
            streams,
            itemsPerStream = items,
            operations,
            source = sourceBacked ? "IValueTaskSource<bool>" : "Task<bool>",
            pending,
            timed,
            actualTimedPendingWaits = timedPending,
            timerCreates = timers,
            physicalOperationsRetired = consumed,
            sourceGetResultCalls = sourceBacked ? (long?)reads : null,
            consumerRegistrations = registrations,
            allocatedBytes,
            bytesPerItem = operations == 0 ? (double?)null : (double)allocatedBytes / operations,
            bytesPerStream = (double)allocatedBytes / streams,
            includes = "all process allocations during the batch, per-stream CTS/scope and lifetime cancellation, physical source/adapters, producer scheduling, and the common post-registration-release awaiter harness",
            excluded = "warmup, one-time driver/provider setup, JSON serialization and process startup",
            generatedTcp = "NOT_RUN",
            throughputAndLatencyQualification = "NOT_RUN",
            consumerAdaptation = "The common awaiter releases the producer after continuation registration; its cached Action is not identical to a generated pump's direct IAsyncStateMachineBox await.",
        };
        await System.IO.File.WriteAllTextAsync(args[0],
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
        var perItem = operations == 0 ? "n/a" : ((double)allocatedBytes / operations).ToString("F4");
        Console.WriteLine($"operations={operations}; pending={timedPending}; timers={timers}; bytes={allocatedBytes}; B/item={perItem}");
    }

    private static async Task<long> RunAsync(
        SourceDriver driver, CountingTimeProvider provider, int streams, int items, bool pending, bool timed)
    {
        long timedPending = 0;
        for (var stream = 0; stream < streams; stream++)
        {
            using var lifetime = new CancellationTokenSource();
            var deadline = RpcDeadline.Create(TimeSpan.FromMinutes(5), provider);
#if CANDIDATE
            GeneratedMoveDeadlineScope? scope = null;
#endif
            try
            {
                for (var item = 0; item < items; item++)
                {
                    var operation = driver.Begin(completed: !pending);
                    bool result;
                    if (!timed || operation.IsCompletedSuccessfully)
                    {
                        if (pending)
                            result = await new PendingResult(operation, driver);
                        else
                            result = await operation.ConfigureAwait(false);
                    }
                    else
                    {
                        // Just as in the pump, AsTask is called exactly once. Both
                        // logical waiting and the final result use this same Task.
                        var source = operation.AsTask();
#if CANDIDATE
                        scope ??= new GeneratedMoveDeadlineScope(deadline, provider, lifetime.Token);
#if REUSABLE
                        var readiness = scope.WaitForReadyAsync(source);
                        if (readiness.IsCompleted)
                            throw new InvalidOperationException("Expected a genuinely suspended readiness wait.");
                        timedPending++;
                        await new PendingReadiness(readiness, driver);
                        if (!scope.Claim(source))
                            throw new InvalidOperationException("Unexpected deadline during success probe.");
#else
                        var wait = scope.WaitAsync(source);
                        if (wait.IsCompleted)
                            throw new InvalidOperationException("Expected a genuinely suspended shared wait.");
                        timedPending++;
                        if (!await new PendingResult(wait, driver))
                            throw new InvalidOperationException("Unexpected deadline during success probe.");
#endif
#else
                        var wait = SharpLinkTimer.WaitForGeneratedMoveAsync(source, deadline, provider, lifetime.Token);
                        if (wait.IsCompleted)
                            throw new InvalidOperationException("Expected a genuinely suspended baseline wait.");
                        timedPending++;
                        if (!await new PendingResult(wait, driver))
                            throw new InvalidOperationException("Unexpected deadline during success probe.");
#endif
                        result = await source.ConfigureAwait(false);
                    }
                    if (!result)
                        throw new InvalidOperationException("Wrong source result.");
                    driver.Finish();
                }
            }
            finally
            {
                // The real pump cancels its lifetime on successful close too.
                // Include that required shared-registration cleanup in the window.
#if CANDIDATE && EARLY_CLOSE
                try { scope?.Dispose(); }
                finally { lifetime.Cancel(); }
#else
                lifetime.Cancel();
#if CANDIDATE
                scope?.Dispose();
#endif
#endif
            }
        }
        return timedPending;
    }

    // These struct awaiters make the producer eligible only after the actual
    // consumer continuation was registered. They are identical harness work in
    // all arms; no per-item async wrapper, closure, Task, or arbitrary subtraction.
    private readonly struct PendingResult(ValueTask<bool> wait, SourceDriver driver)
    {
        public Awaiter GetAwaiter() => new(wait.ConfigureAwait(false).GetAwaiter(), driver);
        internal readonly struct Awaiter(
            ConfiguredValueTaskAwaitable<bool>.ConfiguredValueTaskAwaiter inner,
            SourceDriver producer) : ICriticalNotifyCompletion
        {
            public bool IsCompleted => inner.IsCompleted;
            public bool GetResult() => inner.GetResult();
            public void OnCompleted(Action continuation)
            {
                inner.OnCompleted(continuation);
                producer.QueueAfterConsumerRegistration();
            }
            public void UnsafeOnCompleted(Action continuation)
            {
                inner.UnsafeOnCompleted(continuation);
                producer.QueueAfterConsumerRegistration();
            }
        }
    }

    private readonly struct PendingReadiness(ValueTask wait, SourceDriver driver)
    {
        public Awaiter GetAwaiter() => new(wait.ConfigureAwait(false).GetAwaiter(), driver);
        internal readonly struct Awaiter(
            ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter inner,
            SourceDriver producer) : ICriticalNotifyCompletion
        {
            public bool IsCompleted => inner.IsCompleted;
            public void GetResult() => inner.GetResult();
            public void OnCompleted(Action continuation)
            {
                inner.OnCompleted(continuation);
                producer.QueueAfterConsumerRegistration();
            }
            public void UnsafeOnCompleted(Action continuation)
            {
                inner.UnsafeOnCompleted(continuation);
                producer.QueueAfterConsumerRegistration();
            }
        }
    }

    private sealed class CountingTimeProvider : TimeProvider
    {
        private long _timerCreates;
        internal long TimerCreates => Interlocked.Read(ref _timerCreates);
        public override long TimestampFrequency => TimeProvider.System.TimestampFrequency;
        public override long GetTimestamp() => TimeProvider.System.GetTimestamp();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _timerCreates);
            return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class SourceDriver(bool sourceBacked) : IValueTaskSource<bool>, IThreadPoolWorkItem
    {
        private readonly Lock _gate = new();
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };
        private TaskCompletionSource<bool>? _task;
        private bool _active;
        private int _reads;
        private long _consumptions;
        private long _sourceGetResultCalls;
        private long _consumerRegistrations;

        internal long Consumptions { get { lock (_gate) return _consumptions; } }
        internal long SourceGetResultCalls { get { lock (_gate) return _sourceGetResultCalls; } }
        internal long ConsumerRegistrations { get { lock (_gate) return _consumerRegistrations; } }

        internal ValueTask<bool> Begin(bool completed)
        {
            lock (_gate)
            {
                if (_active)
                    throw new InvalidOperationException("Source was reused before its prior consumer retired.");
                _active = true;
                _reads = 0;
                if (sourceBacked)
                {
                    _core.Reset();
                    if (completed)
                        _core.SetResult(true);
                    return new ValueTask<bool>(this, _core.Version);
                }
                _task = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (completed)
                    _task.SetResult(true);
                return new ValueTask<bool>(_task.Task);
            }
        }

        internal void QueueAfterConsumerRegistration()
        {
            lock (_gate) _consumerRegistrations++;
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }

        void IThreadPoolWorkItem.Execute()
        {
            lock (_gate)
            {
                if (sourceBacked)
                    _core.SetResult(true);
                else
                    _task!.SetResult(true);
            }
            // No access after unlocking: the consumer may begin another item.
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            lock (_gate) return _core.GetStatus(token);
        }

        public bool GetResult(short token)
        {
            lock (_gate)
            {
                var result = _core.GetResult(token);
                if (++_reads != 1)
                    throw new InvalidOperationException("A physical source was consumed more than once.");
                _sourceGetResultCalls++;
                return result;
            }
        }

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            lock (_gate) _core.OnCompleted(continuation, state, token, flags);
        }

        internal void Finish()
        {
            lock (_gate)
            {
                if (!_active || (sourceBacked && _reads != 1) || (!sourceBacked && !_task!.Task.IsCompletedSuccessfully))
                    throw new InvalidOperationException("The physical source did not exit and get consumed once.");
                _task = null;
                _active = false;
                _consumptions++;
            }
        }

        internal void AssertDrained()
        {
            lock (_gate)
            {
                if (_active || _task is not null)
                    throw new InvalidOperationException("A producer or result remains active at the sample boundary.");
            }
        }
    }
}
