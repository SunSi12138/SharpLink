using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Server;
using SharpLink.Sdk;

namespace SharpLink.Benchmarks;

internal static partial class Program
{
    private const int Workers = 8;
    private const int PerWorker = 8;
    private const int BatchSize = Workers * PerWorker;
    private const int WarmPerWorker = 1024;

    private static async Task Main(string[] args)
    {
        if (args is ["--verify-clock"])
        {
            Check(NextRelease(1000, 1011, 1050, 100, 90) == 1101 &&
                NextRelease(1000, 1000, 1050, 100, 90) == 1100 &&
                NextRelease(1000, 1000, 1130, 100, 90) == 1200 &&
                NextRelease(1000, 1080, 1300, 100, 90) == 1300 &&
                NextRelease(1000, 1230, 1240, 100, 90) == 1320,
                "pacing must preserve spacing, skip missed slots, and never start before drain");
            Write(new { Kind = "ClockRulesChecked" });
            return;
        }
        if (args.Length < 2 || args[1] is not ("--verify" or "--hosted"))
            throw new ArgumentException("Expected an admitted TCP peer and validation mode.");
        bool measured = args[1] == "--hosted";
        if (measured && (!OperatingSystem.IsLinux() ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted"))
            throw new InvalidOperationException("Only a Linux GitHub-hosted runner can enter measurement mode.");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        if (args.Length < 3 || args[2] is not ("admitted" or "partitioned"))
            throw new ArgumentException("Expected a real admitted or partitioned plan.");
        bool partitioned = args[2] == "partitioned";
        if (args is ["server", _, _])
            await ServerAsync(measured, partitioned, limit.Token);
        else if (args is ["client", _, _, var endpoint] && int.TryParse(endpoint, out var port) && port is > 0 and <= ushort.MaxValue)
            await ClientAsync(port, measured, partitioned, limit.Token);
        else
            throw new ArgumentException("Invalid admitted TCP role or endpoint.");
    }

    private static async Task ServerAsync(bool measured, bool partitioned, CancellationToken ct)
    {
        var service = new CapacityProofService();
        var selector = new SelectorWitness();
        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10))
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 32;
                options.FlowControl.MaxConcurrentCallsPerServer = 32;
            })
            .UseAdmissionControl(options =>
            {
                options.Global.UseConcurrency(16);
                if (partitioned)
                    options.UsePartition(selector.Observe, rule =>
                    {
                        rule.MaxPartitions = 4;
                        rule.UseConcurrency(16);
                    });
            })
            .ReplaceService<ICapacityProof>(service);
        int port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)serverBuilder.Build();
        await server.StartAsync(ct);
        var program = server.CurrentAdmissionProgramForTests ?? throw new InvalidOperationException("Configured admission missing.");
        Check(program.Controller.MaxQueuedCallsForTests == 0, "accepted fixture may not queue");
        using var process = Process.GetCurrentProcess();
        var activation = new TaskCompletionSource<(bool PrivateToken, bool Deadline)>(TaskCreationOptions.RunContinuationsAsynchronously);
        ServerCallCancellationState.BeforeRequestActivationForTests = state =>
        {
            activation.TrySetResult((state.InvocationToken.CanBeCanceled, state.Deadline.HasValue));
            ServerCallCancellationState.BeforeRequestActivationForTests = null;
        };
        Stamp? baseline = null;
        try
        {
            Write(new
            {
                Kind = "ServerReady", Port = port, Pid = Environment.ProcessId, Runtime = Environment.Version.ToString(),
                Stopwatch.Frequency, Environment.ProcessorCount, ServerGC = System.Runtime.GCSettings.IsServerGC
            });
            while (await Console.In.ReadLineAsync(ct) is { } command)
            {
                await DrainAsync();
                if (command == "warm" && baseline is null)
                {
                    var seen = await activation.Task.WaitAsync(ct);
                    Write(new { Kind = "ServerWarm", Invocations = Volatile.Read(ref service.HandlerEntries),
                        seen.PrivateToken, seen.Deadline, SelectorCalls = selector.Calls, SelectorValid = !selector.Invalid });
                    continue;
                }
                if (command == "begin" && baseline is null)
                {
                    baseline = Capture();
                    Write(new { Kind = "Opened", Invocations = baseline.Value.Invocations, SelectorCalls = baseline.Value.SelectorCalls });
                    continue;
                }
                if (command == "end" && baseline is { } before)
                {
                    var after = Capture();
                    baseline = null;
                    Write(new { Kind = "ServerCell", N = after.Invocations - before.Invocations,
                        CpuTicks = after.CpuTicks - before.CpuTicks, Bytes = after.Bytes - before.Bytes,
                        SelectorCalls = after.SelectorCalls - before.SelectorCalls, SelectorValid = !selector.Invalid,
                        GcCollections = new[] { after.Gen0 - before.Gen0, after.Gen1 - before.Gen1, after.Gen2 - before.Gen2 } });
                    continue;
                }
                if (command == "done" && baseline is null)
                {
                    Write(new { Kind = "ServerDone", Invocations = Volatile.Read(ref service.HandlerEntries),
                        SelectorCalls = selector.Calls, SelectorValid = !selector.Invalid, QueuedCalls = 0, ActiveCalls = 0 });
                    return;
                }
                throw new InvalidOperationException($"Unexpected server control step: {command}");
            }
            throw new InvalidOperationException("No server drain receipt requested.");
        }
        finally { ServerCallCancellationState.BeforeRequestActivationForTests = null; }

        Stamp Capture() => new(Volatile.Read(ref service.HandlerEntries), selector.Calls,
            measured ? process.TotalProcessorTime.Ticks : 0, measured ? GC.GetTotalAllocatedBytes(precise: true) : 0,
            measured ? GC.CollectionCount(0) : 0, measured ? GC.CollectionCount(1) : 0, measured ? GC.CollectionCount(2) : 0);

        async Task DrainAsync()
        {
            while (server.ActiveCallCountForDiagnostics != 0 || program.Controller.ActivePermits != 0 || program.ActiveUses != 0)
                await Task.Delay(1, ct);
            Check(ReferenceEquals(program, server.CurrentAdmissionProgramForTests) &&
                program.Controller.QueuedCalls == 0 && program.Controller.QueuedBytes == 0,
                "each cell must retire the same configured policy's permits, without queueing");
        }
    }

    private static async Task ClientAsync(int port, bool measured, bool partitioned, CancellationToken ct)
    {
        var outcomes = new Admission(measured ? 4_000_000 : 160);
        await using var client = CreateClient("paced-admitted-client", port, outcomes);
        await client.ConnectAsync(ct);
        var proxy = client.CreateProxy<ICapacityProof>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct);
        Guid session = Session(client);
        var cohort = new Task[Workers];
        int calls = 0;
        int warmPerWorker = measured ? WarmPerWorker : 2;
        await BatchAsync(warmPerWorker);
        Verify(Workers * warmPerWorker);
        using var process = Process.GetCurrentProcess();
        using var gate = measured ? new BatchClock() : null;
        Write(new
        {
            Kind = "Ready", Path = partitioned ? "partitioned" : "admitted", Session = session, BatchSize, Concurrency = Workers, Warm = calls,
            Pid = Environment.ProcessId, Runtime = Environment.Version.ToString(), Environment.ProcessorCount,
            Stopwatch.Frequency, ServerGC = System.Runtime.GCSettings.IsServerGC
        });
        while (await Console.In.ReadLineAsync(ct) is { } command)
        {
            if (command == "done")
            {
                Write(new { Kind = "Done", Calls = calls, Session = session, SameSession = Session(client) == session });
                return;
            }
            if (!measured)
            {
                Check(command == "proof", "only the functional batch is enabled locally");
                await BatchAsync(PerWorker);
                Verify(BatchSize);
                Write(new { Kind = "Proof", N = BatchSize, WireReports = BatchSize, Session = session });
                continue;
            }
            if (command.Split(' ') is not ["cell", var period, var count] ||
                !int.TryParse(period, out int periodUs) || periodUs is < 2000 or > 12000 ||
                !int.TryParse(count, out int groups) || groups is < 64 or > 4608)
                throw new InvalidOperationException($"Unexpected client control step: {command}");

            var samples = new long[groups * BatchSize];
            var durations = new long[groups];
            long interval = Stopwatch.Frequency * periodUs / 1_000_000;
            long minSpacing = interval * 9 / 10;
            var first = Stopwatch.GetTimestamp() + interval;
            long due = first, previousStart = 0, previousEnd = 0, observedGap = long.MaxValue, debt = 0, maximumLag = 0;
            int overruns = 0;
            long bytesBefore = GC.GetTotalAllocatedBytes(precise: true), cpuBefore = process.TotalProcessorTime.Ticks;
            for (int group = 0; group < groups; group++)
            {
                gate!.WaitUntil(due);
                long start = Stopwatch.GetTimestamp();
                Check(start >= due && start >= previousEnd && (group == 0 || start - previousStart >= minSpacing),
                    "a release must not overlap or catch up the preceding batch");
                if (group != 0)
                    observedGap = Math.Min(observedGap, start - previousStart);
                maximumLag = Math.Max(maximumLag, start - due);
                await BatchAsync(PerWorker, samples, group * BatchSize);
                long end = Stopwatch.GetTimestamp();
                durations[group] = end - start;
                long nominal = due + interval;
                if (end > nominal)
                    overruns++;
                long next = NextRelease(due, start, end, interval, minSpacing);
                debt += next - nominal;
                (due, previousStart, previousEnd) = (next, start, end);
            }
            gate!.WaitUntil(due);
            long elapsed = Stopwatch.GetTimestamp() - first;
            long cpu = process.TotalProcessorTime.Ticks - cpuBefore;
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - bytesBefore;
            Verify(samples.Length);
            var bursts = CountTailBursts(samples, durations);
            Array.Sort(samples);
            Array.Sort(durations);
            Write(new
            {
                Kind = "Cell", N = samples.Length, Elapsed = elapsed, CpuTicks = cpu, Bytes = bytes, Session = session,
                WireReports = samples.Length, PeriodUs = periodUs, Groups = groups, Interval = interval, MinGap = observedGap,
                MaximumLag = maximumLag, Debt = debt, Overruns = overruns, P995Batch = durations[(int)Math.Ceiling(groups * .995) - 1],
                MaximumBatch = durations[^1], Histogram = Compress(samples), TailBursts = bursts
            });
        }
        throw new InvalidOperationException("No last same-session receipt requested.");

        void Verify(int n)
        {
            calls += n;
            Check(outcomes.Complete && outcomes.Acquired == calls && outcomes.Succeeded == calls && Session(client) == session,
                "each admitted RPC must receive a real success and one report on the original TCP session");
        }

        async Task BatchAsync(int count, long[]? samples = null, int offset = 0)
        {
            for (int worker = 0; worker < Workers; worker++)
                cohort[worker] = WorkAsync(worker, count, samples, offset + worker * count);
            await Task.WhenAll(cohort).WaitAsync(ct);
        }

        async Task WorkAsync(int worker, int count, long[]? samples, int offset)
        {
            for (int i = 0; i < count; i++)
            {
                long start = samples is null ? 0 : Stopwatch.GetTimestamp();
                if (await proxy.Service.TryAsync(worker) != worker)
                    throw new InvalidOperationException("The admitted server result changed.");
                if (samples is not null)
                    samples[offset + i] = Stopwatch.GetTimestamp() - start;
            }
        }
    }

    private static long NextRelease(long due, long start, long end, long interval, long minSpacing)
    {
        long nominal = due + interval;
        // Skip the missed slots, without adding a spare full interval after every overrun.
        long missed = end > nominal ? (end - nominal + interval - 1) / interval : 0;
        return Math.Max(nominal + missed * interval, start + minSpacing);
    }

    // After the timed and allocation stamps: preserve the distribution in time
    // before sorting the original samples for the existing merged quantiles.
    private static TailBurst[] CountTailBursts(long[] elapsed, long[] batches)
    {
        const int chunkGroups = 32;
        var result = new TailBurst[(batches.Length + chunkGroups - 1) / chunkGroups];
        long q200 = Stopwatch.Frequency / 5000, q500 = Stopwatch.Frequency / 2000, q1000 = Stopwatch.Frequency / 1000;
        for (int block = 0; block < result.Length; block++)
        {
            int start = block * chunkGroups, end = Math.Min(batches.Length, start + chunkGroups);
            int over200 = 0, over500 = 0, over1000 = 0;
            long maximum = 0, batchMaximum = 0;
            for (int group = start; group < end; group++)
            {
                batchMaximum = Math.Max(batchMaximum, batches[group]);
                for (int i = group * BatchSize; i < (group + 1) * BatchSize; i++)
                {
                    long value = elapsed[i];
                    maximum = Math.Max(maximum, value);
                    if (value > q200) over200++;
                    if (value > q500) over500++;
                    if (value > q1000) over1000++;
                }
            }
            result[block] = new(start, end - start, over200, over500, over1000, maximum, batchMaximum);
        }
        return result;
    }

    private static Bucket[] Compress(long[] sorted)
    {
        var bins = new List<Bucket>();
        for (int start = 0; start < sorted.Length;)
        {
            int end = start + 1;
            while (end < sorted.Length && sorted[end] == sorted[start])
                end++;
            bins.Add(new(sorted[start], end - start));
            start = end;
        }
        return bins.ToArray();
    }

    private sealed class SelectorWitness
    {
        private SharpLinkAdmissionContext? _last;
        private int _calls, _invalid;
        internal int Calls => Volatile.Read(ref _calls);
        internal bool Invalid => Volatile.Read(ref _invalid) != 0;

        internal string Observe(SharpLinkAdmissionContext ctx)
        {
            var prior = Interlocked.Exchange(ref _last, ctx);
            if (ctx.MethodKind != RpcMethodKind.Unary || ctx.ContractId == 0 || ctx.MethodId == 0 ||
                string.IsNullOrEmpty(ctx.ConnectionId) ||
                (prior is not null && (ReferenceEquals(prior, ctx) || prior.ConnectionId != ctx.ConnectionId ||
                    prior.ContractId != ctx.ContractId || prior.MethodId != ctx.MethodId)))
                Interlocked.Increment(ref _invalid);
            Interlocked.Increment(ref _calls);
            return "fixed-known-tenant";
        }
    }

    private static void Write<T>(T result) => Console.WriteLine(JsonSerializer.Serialize(result));
    private readonly record struct Stamp(int Invocations, int SelectorCalls, long CpuTicks, long Bytes, int Gen0, int Gen1, int Gen2);
    private readonly record struct Bucket(long Ticks, int Count);
    private readonly record struct TailBurst(int FirstGroup, int Groups, int Above200us, int Above500us,
        int Above1000us, long MaxRpcTicks, long MaxBatchTicks);
}
