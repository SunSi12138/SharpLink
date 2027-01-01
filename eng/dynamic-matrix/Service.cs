global using System.Runtime.CompilerServices;
global using SharpLink;
global using SharpLink.Abstractions;
global using SharpLink.DynamicClient;
global using SharpLink.DynamicClient.Emit;
global using SharpLink.Sdk;

[RpcContract, SharpLinkDiscoverable]
public interface IMatrix : IService
{
    ValueTask<Product> ProductAsync(CancellationToken token);
    IAsyncEnumerable<Product> RowsAsync(int count, CancellationToken token);
    ValueTask<int> SumAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, CancellationToken token);
    [Oneway] ValueTask PostAsync(IAsyncEnumerable<int> values, CancellationToken token);
    IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right, CancellationToken token);
}

public sealed class Product
{
    [RpcMember(1)] public int? Stock { get; set; }
    [RpcMember(2)] public Dictionary<string, string> Labels { get; set; } = [];
}

[RpcService]
public sealed class Store : IMatrix
{
    public const int Window = 65536;
    public static readonly NodeLimits Limits = new() { MaxPayloadBytes = Window, ReceiveBytes = Window };
    public int Products, Rows, Sums, Posts, Joins, JoinExits, ValidPosts;
    public readonly TaskCompletionSource<int> Posted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<Product> ProductAsync(CancellationToken token)
    {
        Interlocked.Increment(ref Products);
        return ValueTask.FromResult(new Product { Labels = { ["tea"] = "茶" } });
    }

    public async IAsyncEnumerable<Product> RowsAsync(int count, [EnumeratorCancellation] CancellationToken token)
    {
        Interlocked.Increment(ref Rows);
        await Task.Yield();
        if (count == -2) yield return new Product { Labels = { ["tea"] = new string('x', Window + 1) } };
        for (int i = 0; i < Math.Abs(count); i++)
        {
            token.ThrowIfCancellationRequested();
            yield return new Product { Stock = i, Labels = { ["tea"] = "茶" } };
        }
        if (count <= 0) throw new InvalidOperationException("Intentional output failure.");
    }

    public async ValueTask<int> SumAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        CancellationToken token)
    {
        Interlocked.Increment(ref Sums);
        int total = 0;
        await foreach (var item in left.WithCancellation(token)) total += item;
        await foreach (var item in right.WithCancellation(token)) total += 10 * item;
        return total;
    }

    public async ValueTask PostAsync(IAsyncEnumerable<int> values, CancellationToken token)
    {
        Interlocked.Increment(ref Posts);
        int total = 0;
        await foreach (var value in values.WithCancellation(token)) total += value;
        if (total == 13) Interlocked.Increment(ref ValidPosts);
        Posted.TrySetResult(total);
    }

    internal Matrix.JoinProbe? NextProbe;

    public IAsyncEnumerable<int> JoinAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        CancellationToken token)
    {
        if (Volatile.Read(ref NextProbe) == null) return Join(left, right, token);
        var probe = Interlocked.Exchange(ref NextProbe, null)!;
        return probe.Wrap(Join, left, right, token);
    }

    private async IAsyncEnumerable<int> Join(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        [EnumeratorCancellation] CancellationToken token)
    {
        Interlocked.Increment(ref Joins);
        try
        {
            var present = false;
            int sum = 0;
            await foreach (var item in left.WithCancellation(token))
            {
                sum += item;
                present = true;
            }

            // The first slot has half-closed. Give the second slot its own
            // credit while the consumer is still holding the output prefix.
            await using var source = right.GetAsyncEnumerator(token);
            var move = source.MoveNextAsync();
            bool more;
            try { if (present) yield return sum; }
            finally { more = await move; } // never dispose over a pending read
            while (more)
            {
                yield return -source.Current;
                more = await source.MoveNextAsync();
            }
        }
        finally { Interlocked.Increment(ref JoinExits); }
    }
}
