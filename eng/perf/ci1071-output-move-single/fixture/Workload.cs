using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IPacedOutputStream : IService
{
    [Timeout(30)]
    IAsyncEnumerable<int> ReadAsync(int ordinal, CancellationToken cancellationToken);
    [Timeout(30)]
    IAsyncEnumerable<int> EchoAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken);
}

[RpcService]
public sealed class StreamWitness : IPacedOutputStream
{
    internal const int OutputItems = 3, GapMilliseconds = 2;
    private int _calls, _items, _invalid, _emitted;
    private long _checksum;

    private async ValueTask<int> ReadInputAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken)
    {
        var n = 0;
        var sum = 0;
        await foreach (var value in values.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            n++;
            sum += value;
        }
        if (n != 1 || sum <= 0) Interlocked.Increment(ref _invalid);
        Interlocked.Add(ref _items, n);
        Interlocked.Add(ref _checksum, sum);
        Interlocked.Increment(ref _calls);
        return sum;
    }

    public async IAsyncEnumerable<int> ReadAsync(int ordinal, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ordinal <= 0) Interlocked.Increment(ref _invalid);
        Interlocked.Increment(ref _items);
        Interlocked.Add(ref _checksum, ordinal);
        Interlocked.Increment(ref _calls);
        await foreach (var item in YieldItemsAsync(ordinal, cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    public async IAsyncEnumerable<int> EchoAsync(IAsyncEnumerable<int> values,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var ordinal = await ReadInputAsync(values, cancellationToken).ConfigureAwait(false);
        await foreach (var item in YieldItemsAsync(ordinal, cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    private async IAsyncEnumerable<int> YieldItemsAsync(int ordinal,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 0; i < OutputItems; i++)
        {
            if (i != 0) await Task.Delay(GapMilliseconds, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _emitted);
            yield return ordinal + i;
        }
    }

    internal Counts Capture() => new(Volatile.Read(ref _calls), Volatile.Read(ref _items),
        Volatile.Read(ref _invalid), Volatile.Read(ref _checksum), Volatile.Read(ref _emitted));
    internal readonly record struct Counts(int Calls, int Items, int Invalid, long Checksum, int Emitted)
    {
        internal Counts Since(Counts prior) => new(Calls - prior.Calls, Items - prior.Items, Invalid - prior.Invalid, Checksum - prior.Checksum, Emitted - prior.Emitted);
    }
}

internal sealed class SingleItem : IAsyncEnumerable<int>, IAsyncEnumerator<int>
{
    private int _ordinal;
    private bool _sent;
    internal int Opened, Disposed;
    public int Current => _ordinal;

    internal void Prepare(int ordinal)
    {
        if (Opened != Disposed) throw new InvalidOperationException("Previous input was not disposed");
        _ordinal = ordinal;
    }

    public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (Opened != Disposed) throw new InvalidOperationException("Input opened twice");
        _sent = false;
        Opened++;
        return this;
    }

    public ValueTask<bool> MoveNextAsync()
    {
        if (_sent) return new(false);
        _sent = true;
        return new(true);
    }

    public ValueTask DisposeAsync()
    {
        Disposed++;
        return default;
    }
}

internal sealed class BenchInterceptor(bool outer, RpcMethodKind expectedKind) : ISharpLinkClientInterceptor
{
    [ThreadStatic] internal static StartGate? LaunchGate;
    private int _seen, _resumed, _laterMoves, _laterPending;
    internal int Entered => Volatile.Read(ref _seen);
    internal int Resumed => Volatile.Read(ref _resumed);
    internal int LaterMoves => Volatile.Read(ref _laterMoves);
    internal int LaterPending => Volatile.Read(ref _laterPending);

    public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
        SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
    {
        if (context.Method.Kind != expectedKind ||
            context.Method.HasClientStreams != (expectedKind != RpcMethodKind.ServerStreaming) ||
            !context.Method.HasMethodTimeout || context.Method.MethodTimeout != TimeSpan.FromSeconds(30))
            throw new InvalidOperationException("Unfrozen timed streaming method shape");
        Interlocked.Increment(ref _seen);
        return outer
            ? AwaitGateAndNext(LaunchGate ?? throw new InvalidOperationException("No gate"), context, next)
            : ObserveMovesAsync(next(context));
    }

    private async ValueTask<SharpLinkClientInvocationResult> ObserveMovesAsync(
        ValueTask<SharpLinkClientInvocationResult> pending)
    {
        var result = await pending.ConfigureAwait(false);
        return new SharpLinkClientInvocationResult(new OutputWitness(this, result.GetValue<IAsyncEnumerable<int>>()));
    }

    private sealed class OutputWitness(BenchInterceptor owner, IAsyncEnumerable<int> stream)
        : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private IAsyncEnumerator<int>? _reader;
        private int _ordinal;
        public int Current => _reader!.Current;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (_reader is not null) throw new InvalidOperationException("Physical output reused");
            _reader = stream.GetAsyncEnumerator(cancellationToken);
            return this;
        }

        public ValueTask<bool> MoveNextAsync()
        {
            var move = _reader!.MoveNextAsync();
            var ordinal = ++_ordinal;
            if (ordinal > 1 && ordinal <= StreamWitness.OutputItems)
            {
                if (!move.IsCompleted) Interlocked.Increment(ref owner._laterPending);
                Interlocked.Increment(ref owner._laterMoves);
            }
            return move; // Readiness only; the original consumer still owns GetResult.
        }

        public ValueTask DisposeAsync() => _reader!.DisposeAsync();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<SharpLinkClientInvocationResult> AwaitGateAndNext(
        StartGate gate, SharpLinkClientInvocationContext context, SharpLinkClientInvocationDelegate next)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        var result = await next(context).ConfigureAwait(false);
        Interlocked.Increment(ref _resumed);
        return result;
    }
}

internal sealed class StartGate : IValueTaskSource
{
    private readonly Lock _gate = new();
    private ManualResetValueTaskSourceCore<bool> _source = new() { RunContinuationsAsynchronously = true };
    private int _state;
    internal int Registered { get; private set; }
    internal int Consumed { get; private set; }

    internal ValueTask WaitAsync()
    {
        lock (_gate)
        {
            if (_state != 0) throw new InvalidOperationException("Previous gate not drained");
            _source.Reset();
            _state = 1;
            return new(this, _source.Version);
        }
    }

    public void OnCompleted(Action<object?> callback, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        lock (_gate)
        {
            if (_state != 1) throw new InvalidOperationException("Gate registration must occur once");
            _source.OnCompleted(callback, state, token, flags);
            _state = 2;
            Registered++;
        }
    }

    internal void Publish()
    {
        lock (_gate)
        {
            if (_state != 2) throw new InvalidOperationException("Not a genuine registered interceptor await");
            _state = 3;
            _source.SetResult(true);
        }
    }

    public ValueTaskSourceStatus GetStatus(short token) { lock (_gate) return _source.GetStatus(token); }

    public void GetResult(short token)
    {
        lock (_gate)
        {
            if (_state != 3) throw new InvalidOperationException("Gate consumed out of order");
            _ = _source.GetResult(token);
            Consumed++;
            _state = 0;
        }
    }
}
