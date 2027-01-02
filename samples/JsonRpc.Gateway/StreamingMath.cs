using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace JsonRpc.Gateway;

[RpcContract, SharpLinkDiscoverable]
public interface IMath : IService
{
    IAsyncEnumerable<int> Double(IAsyncEnumerable<int> x, CancellationToken cancellationToken);
    ValueTask<int> Sum(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y, CancellationToken cancellationToken);
    IAsyncEnumerable<int> Subtract(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y, CancellationToken cancellationToken);
    IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        CancellationToken cancellationToken);
    ValueTask<int> Reverse(CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
    ValueTask<int> ReversePair(CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
    ValueTask<int> ReverseSum(CancellationToken cancellationToken, SharpLinkCallContextValue call = default);
    ValueTask<int> WaitForDrainAsync(CancellationToken cancellationToken);
}

[RpcService]
public sealed class StreamingMath : IMath
{
    public ISharpLinkPeerRegistry? Peers { get; init; }
    internal SamplePermits? Permits { get; init; }

    public ValueTask<int> WaitForDrainAsync(CancellationToken cancellationToken)
        => (Permits ?? throw new InvalidOperationException()).WaitUntilAloneAsync(cancellationToken);

    public async IAsyncEnumerable<int> Double(IAsyncEnumerable<int> x,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var value in x.WithCancellation(cancellationToken)) yield return checked(value * 2);
    }

    public async ValueTask<int> Sum(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y, CancellationToken cancellationToken)
    {
        var total = 0;
        await foreach (var value in x.WithCancellation(cancellationToken)) total = checked(total + value);
        await foreach (var value in y.WithCancellation(cancellationToken)) total = checked(total + value);
        return total;
    }

    // Emit each pair immediately and stop when either input runs out.
    public async IAsyncEnumerable<int> Subtract(IAsyncEnumerable<int> x, IAsyncEnumerable<int> y,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var right = y.GetAsyncEnumerator(cancellationToken);
        await foreach (var left in x.WithCancellation(cancellationToken))
        {
            if (!await right.MoveNextAsync()) yield break;
            yield return checked(left - right.Current);
        }
    }

    // In the bounded replay, positive markers confirm reads before output credit
    // returns. Negative markers count physical exits after both readers are disposed.
    internal Func<int, ValueTask>? MarkJoinProgress { get; init; }
    private int _joins, _leftExits, _rightEntries, _rightExits, _joinExits;

    internal void VerifyJoinExits()
    {
        if (_leftExits != _joins || _rightExits != _rightEntries || _joinExits != _joins)
            throw new InvalidOperationException(
                $"JoinAsync exits/entries: left={_leftExits}/{_joins}, right={_rightExits}/{_rightEntries}, " +
                $"output={_joinExits}/{_joins}.");
    }

    // Same prefix and signed tail as Store.JoinAsync in eng/dynamic-matrix.
    public async IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _joins);
        try
        {
            int? sum = null;
            try
            {
                await foreach (var item in left.WithCancellation(cancellationToken))
                    sum = checked(sum.GetValueOrDefault() + item);
            }
            finally { Interlocked.Increment(ref _leftExits); }
            if (sum.HasValue) yield return sum.Value;

            Interlocked.Increment(ref _rightEntries);
            try
            {
                await foreach (var item in right.WithCancellation(cancellationToken))
                {
                    if (MarkJoinProgress is { } mark) await mark(item);
                    yield return checked(-item);
                }
            }
            finally { Interlocked.Increment(ref _rightExits); }
        }
        finally
        {
            var exits = Interlocked.Increment(ref _joinExits);
            if (MarkJoinProgress is { } mark) await mark(-exits);
        }
    }

    public ValueTask<int> Reverse(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
        => ReverseAsync(Values(3), cancellationToken, call);

    public ValueTask<int> ReversePair(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
        => ReverseAsync(Values(3, 4), cancellationToken, call);

    public ValueTask<int> ReverseSum(CancellationToken cancellationToken, SharpLinkCallContextValue call = default)
        => Client(call).Sum(Values(12, 8), Values(22), cancellationToken);

    private async ValueTask<int> ReverseAsync(IAsyncEnumerable<int> values, CancellationToken cancellationToken,
        SharpLinkCallContextValue call)
    {
        var total = 0;
        await foreach (var item in Client(call).Double(values, cancellationToken))
            total = checked(total + item);
        return total;
    }

    private static async IAsyncEnumerable<int> Values(params int[] values)
    {
        await Task.Yield();
        foreach (var value in values) yield return value;
    }

    private IMath Client(SharpLinkCallContextValue call)
    {
        if (call.SessionId is null || Peers is null ||
            !Peers.TryGetSessionById(call.SessionId, out var peer) || peer is null)
            throw new SharpLinkException(SharpLinkErrorCode.Unimplemented, "A connected peer is required.");
        return peer.GetProxy<IMath>();
    }
}
