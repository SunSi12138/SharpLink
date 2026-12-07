using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

[RpcContract]
public interface IUploadCreditProbe : IService
{
    [NonCancellable, Timeout(30)]
    ValueTask<int> TimedAsync(bool holdFirst, IAsyncEnumerable<int> input);

    [NonCancellable, Timeout(30)]
    ValueTask<int> MultiAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right);

    [NonCancellable]
    ValueTask<int> UntimedAsync(bool holdFirst, IAsyncEnumerable<int> input);

    [NonCancellable, Timeout(30)]
    IAsyncEnumerable<int> DuplexAsync(bool holdFirst, IAsyncEnumerable<int> input);
}

internal sealed class UploadService : IUploadCreditProbe
{
    internal readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int Active, Calls, Items;

    public ValueTask<int> TimedAsync(bool holdFirst, IAsyncEnumerable<int> input) => ReadAsync(holdFirst, input, true);
    public ValueTask<int> UntimedAsync(bool holdFirst, IAsyncEnumerable<int> input) => ReadAsync(holdFirst, input, false);
    public async IAsyncEnumerable<int> DuplexAsync(bool holdFirst, IAsyncEnumerable<int> input)
    {
        yield return await ReadAsync(holdFirst, input, true).ConfigureAwait(false);
    }

    public async ValueTask<int> MultiAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right)
    {
        var a = ReadAsync(false, left, true).AsTask();
        var b = ReadAsync(false, right, true).AsTask();
        await Task.WhenAll(a, b).ConfigureAwait(false);
        return a.Result + b.Result;
    }

    private async ValueTask<int> ReadAsync(bool hold, IAsyncEnumerable<int> input, bool timed)
    {
        if ((SharpLinkCallContext.Current?.LocalRpcDeadline.HasValue ?? false) != timed)
            throw new InvalidOperationException("Actual handler deadline differs from the selected workload.");
        Interlocked.Increment(ref Active);
        Interlocked.Increment(ref Calls);
        try
        {
            var count = 0;
            var sum = 0;
            await foreach (var value in input.ConfigureAwait(false))
            {
                if (value != ++count)
                    throw new InvalidOperationException("Missing, duplicate, or out of order input.");
                Interlocked.Increment(ref Items);
                sum += value;
                if (hold && count == 1)
                {
                    First.TrySetResult();
                    await Release.Task.ConfigureAwait(false);
                }
            }
            return sum;
        }
        finally { Interlocked.Decrement(ref Active); }
    }
}

internal sealed class InputCounts
{
    internal int Active, Enumerations, Produced, Exits;
}

// No per-item Task, closure, result object or owning payload allocation.
internal sealed class Input(InputCounts counts, int end) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
{
    private CancellationToken _token;
    private bool _enumerated;
    public int Current { get; private set; }

    public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        if (_enumerated)
            throw new InvalidOperationException("A generated producer may not enumerate an input twice.");
        _enumerated = true;
        _token = cancellationToken;
        Interlocked.Increment(ref counts.Active);
        Interlocked.Increment(ref counts.Enumerations);
        return this;
    }

    public ValueTask<bool> MoveNextAsync()
    {
        _token.ThrowIfCancellationRequested();
        if (Current == end)
            return new(false);
        Current++;
        Interlocked.Increment(ref counts.Produced);
        return new(true);
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref counts.Exits);
        Interlocked.Decrement(ref counts.Active);
        return default;
    }
}
