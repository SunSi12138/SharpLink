using System.Text.Json;

internal static partial class Matrix
{
    internal static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private sealed record Calls<T, R, P>(
        Func<int, T> Encode,
        Func<R, int> Decode,
        Func<P, int?> ReadStock,
        Func<CancellationToken, ValueTask<P>> Product,
        Func<int, CancellationToken, IAsyncEnumerable<P>> Rows,
        Func<IAsyncEnumerable<T>, IAsyncEnumerable<T>, CancellationToken, ValueTask<int>> Sum,
        Func<IAsyncEnumerable<T>, CancellationToken, ValueTask> Post,
        Func<IAsyncEnumerable<T>, IAsyncEnumerable<T>, CancellationToken, IAsyncEnumerable<R>> Join)
    {
        internal async IAsyncEnumerable<T> Items(params int[] items)
        {
            await Task.CompletedTask;
            foreach (var item in items) yield return Encode(item);
        }
    }

    private static Dictionary<string, IAsyncEnumerable<T>> Inputs<T>(IAsyncEnumerable<T> a, IAsyncEnumerable<T> b)
        => new() { ["right"] = b, ["left"] = a }; // deliberately reverse declaration order

    private static int? Stock(int? stock, Dictionary<string, string> labels)
    {
        Check(labels.Count == 1 && labels["tea"] == "茶", "Wrong product labels.");
        return stock;
    }

    private static int? Stock(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var labels = root.GetProperty("Labels");
        var stock = root.GetProperty("Stock");
        Check(labels.EnumerateObject().Count() == 1 && labels.GetProperty("tea").GetString() == "茶",
            "Wrong interpreted product labels.");
        return stock.ValueKind == JsonValueKind.Null ? null : stock.GetInt32();
    }

    private static int? Stock(object? value)
    {
        var row = (ITuple)value!;
        return Stock((int?)row[0], (Dictionary<string, string>)row[1]!);
    }

    private static Calls<int, int, Product> Static(IMatrix service) => new(
        i => i, n => n, row => Stock(row.Stock, row.Labels),
        service.ProductAsync, service.RowsAsync, service.SumAsync, service.PostAsync, service.JoinAsync);

    private static Calls<object?, object?, object?> Emitted(Methods m) => new(
        i => i, o => (int)o!, Stock,
        ct => m.Product.InvokeAsync(cancellationToken: ct),
        (n, ct) => m.Rows.InvokeServerStreamingAsync(m.Rows.CreateArguments(n), ct),
        async (a, b, ct) => (int)(await m.Sum.InvokeClientStreamingAsync(null, Inputs(a, b), ct))!,
        async (a, ct) => Check(await m.Post.InvokeClientStreamingAsync(null,
            new Dictionary<string, IAsyncEnumerable<object?>> { ["values"] = a }, ct) is null, "OneWay result."),
        (a, b, ct) => m.Join.InvokeDuplexAsync(null, Inputs(a, b), ct));

    private static Calls<ReadOnlyMemory<byte>, byte[], byte[]> Interpreted(Methods m) => new(
        i => JsonSerializer.SerializeToUtf8Bytes(i), bytes => JsonSerializer.Deserialize<int>(bytes), Stock,
        ct => m.Product.InvokeUtf8Async(cancellationToken: ct),
        (n, ct) => m.Rows.InvokeUtf8ServerStreamingAsync(JsonSerializer.SerializeToUtf8Bytes(new[] { n }), ct),
        async (a, b, ct) => JsonSerializer.Deserialize<int>(
            await m.Sum.InvokeUtf8ClientStreamingAsync(default, Inputs(a, b), ct)),
        async (a, ct) => { _ = await m.Post.InvokeUtf8ClientStreamingAsync(default,
            new Dictionary<string, IAsyncEnumerable<ReadOnlyMemory<byte>>> { ["values"] = a }, ct); },
        (a, b, ct) => m.Join.InvokeUtf8DuplexAsync(default, Inputs(a, b), ct));

    private sealed class Methods(DynamicExecutionPlan plan, DynamicBackend backend)
    {
        public readonly DynamicMethodPlan Product = Bind(plan, nameof(IMatrix.ProductAsync), backend);
        public readonly DynamicMethodPlan Rows = Bind(plan, nameof(IMatrix.RowsAsync), backend);
        public readonly DynamicMethodPlan Sum = Bind(plan, nameof(IMatrix.SumAsync), backend);
        public readonly DynamicMethodPlan Post = Bind(plan, nameof(IMatrix.PostAsync), backend);
        public readonly DynamicMethodPlan Join = Bind(plan, nameof(IMatrix.JoinAsync), backend);

        private static DynamicMethodPlan Bind(DynamicExecutionPlan plan, string name, DynamicBackend backend)
        {
            var method = plan.BindMethod(name);
            Check(method.Backend == backend && method.ValueShape == (backend == DynamicBackend.Emit
                ? DynamicValueShape.Clr : DynamicValueShape.Utf8JsonOrNode), $"Wrong backend for {name}");
            return method;
        }
    }
}
