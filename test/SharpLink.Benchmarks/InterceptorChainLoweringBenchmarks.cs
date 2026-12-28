using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

/// <summary>Measures synchronous and suspended typed Client interception over a pooled terminal source.</summary>
[MemoryDiagnoser]
[SimpleJob(BenchmarkDotNet.Engines.RunStrategy.Throughput, launchCount: 1, warmupCount: 5, iterationCount: 20)]
public class InterceptorChainLoweringBenchmarks
{
    private readonly RpcGeneratedUnaryInterceptors _chain = new([new(new Forward())], detachedResults: true);
    private readonly SharpLinkUnaryCallContext _context =
        new(new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, true, false, false, null), default, default);
    private readonly CompletedSource _completedSource = new();
    private readonly SuspendedSource _suspendedSource = new();
    private readonly ManualResetEventSlim _controlGate = new(initialState: false);
    private Action? _controlContinuation;

    [GlobalSetup]
    public void Setup() => _controlContinuation = _controlGate.Set;

    [Benchmark]
    public ValueTask<int> Chain_SyncCompleted() => Invoke(false);

    [Benchmark]
    public ValueTask<int> Chain_Suspended() => Invoke(true);

    private ValueTask<int> Invoke(bool suspend)
        => _chain.InvokeAsync<int, int, Terminal>(42, _context, new(this, suspend));

    private sealed class Forward : ISharpLinkInterceptor;

    private readonly struct Terminal(InterceptorChainLoweringBenchmarks benchmark, bool suspend)
        : IRpcGeneratedUnaryTerminal<int, int>
    {
        public ValueTask<int> InvokeAsync(int request, SharpLink.Sdk.SharpLinkMetadata? metadata)
            => suspend ? benchmark.CallSuspended() : benchmark.CallCompleted();
    }

    // ---- control cases (bare IValueTaskSource, no chain) ---------------------------

    [Benchmark]
    public int Control_SyncCompleted() => CallCompleted().GetAwaiter().GetResult();

    [Benchmark]
    public int Control_Suspended() => DriveControlSuspend();

    // ---- terminal source stand-ins (non-inlinable to model interface dispatch) ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<int> CallCompleted() => _completedSource.AsValueTask();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<int> CallSuspended() => _suspendedSource.AsValueTask();

    // Raw IValueTaskSource GetResult() cannot block an incomplete source: register a cached
    // continuation (captured once in GlobalSetup, via UnsafeOnCompleted to avoid ExecutionContext
    // capture) on a shared ManualResetEventSlim, then wait for the signal.
    private int DriveControlSuspend()
    {
        var awaiter = CallSuspended().ConfigureAwait(false).GetAwaiter();
        if (!awaiter.IsCompleted)
        {
            _controlGate.Reset();
            awaiter.UnsafeOnCompleted(_controlContinuation ?? throw new InvalidOperationException(
                "The control gate callback was not initialized."));
            _controlGate.Wait();
        }

        return awaiter.GetResult();
    }

    /// <summary>
    /// A pooled <see cref="IValueTaskSource{TResult}"/> that is already completed when the chain
    /// runs. Mirrors the hot loopback case where the response lands before the caller resumes, so
    /// only the chain's own dispatch overhead is measured.
    /// </summary>
    private sealed class CompletedSource : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;

        public CompletedSource()
        {
            _core.RunContinuationsAsynchronously = true;
            _core.SetResult(42);
        }

        public short Version => _core.Version;

        public ValueTask<int> AsValueTask() => new(this, _core.Version);

        public int GetResult(short token)
        {
            var result = _core.GetResult(token);
            // Return-to-pool then reuse (mirrors RpcRequestOperation<T>.GetResult).
            _core.Reset();
            _core.SetResult(42);
            return result;
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    /// <summary>
    /// A pooled <see cref="IValueTaskSource{TResult}"/> that is incomplete when the chain runs and
    /// later completes on a thread-pool thread. Reproduces "terminal invoker returns → operation
    /// completes on another thread → await resumes → GetResult → return-to-pool" without a transport,
    /// forcing both async layers to suspend and box their state machines.
    /// </summary>
    private sealed class SuspendedSource : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;

        public SuspendedSource() => _core.RunContinuationsAsynchronously = true;

        public short Version => _core.Version;

        public ValueTask<int> AsValueTask() => new(this, _core.Version);

        public int GetResult(short token)
        {
            var result = _core.GetResult(token);
            // Return-to-pool equivalent: re-arm for the next iteration.
            _core.Reset();
            return result;
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            // Complete on another thread, mirroring the IO-thread response path.
            ThreadPool.QueueUserWorkItem(static source => ((SuspendedSource)source!)._core.SetResult(42), this);
        }
    }
}
