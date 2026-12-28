using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using SharpLink.Abstractions;

namespace SharpLink.Benchmarks;

/// <summary>Measures synchronous and suspended typed Server interception over a pooled terminal source.</summary>
[MemoryDiagnoser]
[SimpleJob(BenchmarkDotNet.Engines.RunStrategy.Throughput, launchCount: 1, warmupCount: 5, iterationCount: 20)]
public class ServerInterceptorChainLoweringBenchmarks
{
    private readonly RpcGeneratedUnaryInterceptors _chain = new([new(new Forward())], detachedResults: false);
    private readonly SharpLinkUnaryCallContext _context =
        new(new RpcMethodDescriptor(1, 1, RpcMethodKind.Unary, false, false, false, null), default, default);
    private readonly CompletedSource _completedSource = new();
    private readonly SuspendedSource _suspendedSource = new();
    private readonly ManualResetEventSlim _controlGate = new(initialState: false);
    private Action? _controlContinuation;

    [GlobalSetup]
    public void Setup() => _controlContinuation = _controlGate.Set;

    [Benchmark]
    public ValueTask Chain_SyncCompleted() => Invoke(false);

    [Benchmark]
    public ValueTask Chain_Suspended() => Invoke(true);

    private ValueTask Invoke(bool suspend)
        => RpcGeneratedUnaryInterceptors.WriteCompletionAsync(
            _chain.InvokeAsync<int, SharpLinkNoResponse, Terminal>(42, _context, new(this, suspend)));

    private sealed class Forward : ISharpLinkInterceptor;

    private readonly struct Terminal(ServerInterceptorChainLoweringBenchmarks benchmark, bool suspend)
        : IRpcGeneratedUnaryTerminal<int, SharpLinkNoResponse>
    {
        public ValueTask<SharpLinkNoResponse> InvokeAsync(int request, SharpLink.Sdk.SharpLinkMetadata? metadata)
            => RpcGeneratedUnaryInterceptors.ReadCompletionAsync(
                suspend ? benchmark.CallSuspended() : benchmark.CallCompleted());
    }

    // ---- control cases (bare non-generic IValueTaskSource, no chain) ---------------

    [Benchmark]
    public void Control_SyncCompleted() => CallCompleted().GetAwaiter().GetResult();

    [Benchmark]
    public int Control_Suspended() => DriveControlSuspend();

    // ---- terminal source stand-ins (non-inlinable to model interface dispatch) ----

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask CallCompleted() => _completedSource.AsValueTask();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask CallSuspended() => _suspendedSource.AsValueTask();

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

        awaiter.GetResult();
        return 0;
    }

    /// <summary>
    /// A pooled <see cref="IValueTaskSource"/> that is already completed when the chain runs. Mirrors
    /// the hot loopback case where the response lands before the caller resumes, so only the chain's
    /// own dispatch overhead is measured.
    /// </summary>
    private sealed class CompletedSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        public CompletedSource()
        {
            _core.RunContinuationsAsynchronously = true;
            _core.SetResult(true);
        }

        public short Version => _core.Version;

        public ValueTask AsValueTask() => new(this, _core.Version);

        public void GetResult(short token)
        {
            _core.GetResult(token);
            // Return-to-pool then reuse (mirrors RpcRequestOperation<T>.GetResult).
            _core.Reset();
            _core.SetResult(true);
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
    /// A pooled <see cref="IValueTaskSource"/> that is incomplete when the chain runs and later
    /// completes on a thread-pool thread. Reproduces "terminal invoker returns → operation completes
    /// on another thread → await resumes → GetResult → return-to-pool" without a transport, forcing
    /// both async layers to suspend and box their state machines.
    /// </summary>
    private sealed class SuspendedSource : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        public SuspendedSource() => _core.RunContinuationsAsynchronously = true;

        public short Version => _core.Version;

        public ValueTask AsValueTask() => new(this, _core.Version);

        public void GetResult(short token)
        {
            _core.GetResult(token);
            // Return-to-pool equivalent: re-arm for the next iteration.
            _core.Reset();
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
            ThreadPool.QueueUserWorkItem(static source => ((SuspendedSource)source!)._core.SetResult(true), this);
        }
    }
}
