using System.Diagnostics;

internal static partial class Matrix
{
    private readonly record struct Sample(double Us, long Bytes);

    private readonly record struct Start(long Bytes, long Time)
    {
        public static Start Now() => new(GC.GetTotalAllocatedBytes(true), Stopwatch.GetTimestamp());
        public Sample Stop() => new(Stopwatch.GetElapsedTime(Time).TotalMicroseconds,
            GC.GetTotalAllocatedBytes(true) - Bytes);
    }

    private static async Task<object> Profile(PeerSession peer, string backend, int warmup, int calls, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(10);
        var setup = new Dictionary<string, Sample>();
        var start = Start.Now();
        if (backend == "static")
        {
            var proxy = peer.CreateProxy<IMatrix>();
            setup["proxy"] = start.Stop();
            start = Start.Now();
            await proxy.PrepareAsync(timeout, ct);
            setup["prepare"] = start.Stop();
            return new { backend, setup, samples = await Measure(Static(proxy.Service), warmup, calls, ct) };
        }

        var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(IMatrix), ct);
        setup["discover"] = start.Stop();
        start = Start.Now();
        await view.PrepareAsync(timeout, ct);
        setup["prepare"] = start.Stop();
        start = Start.Now();
        using var plan = backend == "emit"
            ? view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider()) : view.CreatePlan();
        setup["plan"] = start.Stop();
        start = Start.Now();
        var methods = new Methods(plan, backend == "emit" ? DynamicBackend.Emit : DynamicBackend.Interpreted);
        setup["bindMethods"] = start.Stop();
        var samples = backend == "emit" ? await Measure(Emitted(methods), warmup, calls, ct)
            : await Measure(Interpreted(methods), warmup, calls, ct);
        return new { backend, setup, samples };
    }

    private static async Task<object> Measure<T, R, P>(Calls<T, R, P> calls, int warmup, int n, CancellationToken ct)
    {
        const int length = 16;
        int[] tail = Enumerable.Range(1, length - 1).ToArray();
        async ValueTask<long> Product()
        {
            Check(calls.ReadStock(await calls.Product(ct)) == null, "Unexpected product.");
            return 0;
        }

        async ValueTask<long> Rows()
        {
            int i = 0;
            long first = 0;
            await foreach (var row in calls.Rows(length, ct))
            {
                if (i == 0) first = Stopwatch.GetTimestamp();
                Check(calls.ReadStock(row) == i++, "Wrong output item.");
            }
            Check(i == length, "Wrong row count.");
            return first;
        }

        async ValueTask<long> Sum()
        {
            Check(await calls.Sum(calls.Items(1, 2), calls.Items(3, 4), ct) == 73, "Wrong sum.");
            return 0;
        }

        async ValueTask<long> Post()
        {
            await calls.Post(calls.Items(6, 7), ct);
            return 0;
        }

        async ValueTask<long> Join()
        {
            int i = 0;
            long first = 0;
            await foreach (var item in calls.Join(calls.Items(3, 4), calls.Items(tail), ct))
            {
                if (i == 0) first = Stopwatch.GetTimestamp();
                Check(calls.Decode(item) == (i == 0 ? 7 : -i), "Wrong joined item.");
                i++;
            }
            Check(i == length, "Wrong duplex count.");
            return first;
        }

        var operations = new (string Name, Func<ValueTask<long>> Run, int Outputs)[]
        {
            (nameof(IMatrix.ProductAsync), Product, 0), (nameof(IMatrix.RowsAsync), Rows, length),
            (nameof(IMatrix.SumAsync), Sum, 0), (nameof(IMatrix.PostAsync), Post, 0),
            (nameof(IMatrix.JoinAsync), Join, length)
        };
        var cold = new Dictionary<string, object>();
        foreach (var op in operations)
        {
            var start = Start.Now();
            long first = await op.Run();
            var sample = start.Stop();
            cold[op.Name] = new { sample.Us, sample.Bytes, firstUs = First(start.Time, first) };
        }

        var hot = new Dictionary<string, object>();
        using var process = Process.GetCurrentProcess();
        foreach (var op in operations)
        {
            for (int i = 0; i < warmup; i++) await op.Run();
            double[] us = new double[n];
            double[]? firstUs = op.Outputs != 0 ? new double[n] : null;
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var start = Start.Now();
            for (int i = 0; i < n; i++)
            {
                long begin = Stopwatch.GetTimestamp();
                long first = await op.Run();
                us[i] = Stopwatch.GetElapsedTime(begin).TotalMicroseconds;
                if (firstUs != null) firstUs[i] = First(begin, first)!.Value;
            }
            var sample = start.Stop();
            process.Refresh();
            hot[op.Name] = new
            {
                latenciesUs = us, firstUs, op.Outputs, sample.Bytes, batchUs = sample.Us,
                cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds, rssBytes = process.WorkingSet64
            };
        }
        return new { cold, hot };

        static double? First(long begin, long first) =>
            first == 0 ? null : Stopwatch.GetElapsedTime(begin, first).TotalMicroseconds;
    }
}
