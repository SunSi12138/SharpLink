using System.Diagnostics;
using System.Net;
using System.Text.Json;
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
        if (args.Length < 3 || args[1] is not ("--verify" or "--hosted"))
            throw new ArgumentException("Expected a TCP peer, validation mode and requested affinity.");
        bool measured = args[1] == "--hosted";
        if (!OperatingSystem.IsWindows() || measured &&
            (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
             Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted"))
            throw new InvalidOperationException("Only a Windows GitHub-hosted runner can enter measurement mode.");
        using var process = Process.GetCurrentProcess();
        Check(long.TryParse(args[2], out long mask), "invalid affinity");
        long available = process.ProcessorAffinity.ToInt64();
        if (measured)
        {
            Check(mask > 0 && System.Numerics.BitOperations.PopCount((ulong)mask) == 2 && (available & mask) == mask,
                "assigned hosted peer affinity must use two allowed logical CPUs");
            process.ProcessorAffinity = (nint)mask;
            process.Refresh();
            Check(process.ProcessorAffinity.ToInt64() == mask, "peer affinity could not be applied");
        }
        else
            Check(mask == 0, "the local functional check does not change process affinity");
        long affinity = process.ProcessorAffinity.ToInt64();

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        if (args is ["server", _, _])
            await ServerAsync(measured, process, affinity, limit.Token);
        else if (args is ["client", _, _, ..] && args.Length == 6)
        {
            int[] ports = args[3..].Select(int.Parse).ToArray();
            Check(ports.Distinct().Count() == ports.Length && ports.All(port => port is > 0 and <= ushort.MaxValue),
                "each client route needs a distinct real TCP endpoint");
            await ClientAsync(ports, measured, process, affinity, limit.Token);
        }
        else
            throw new ArgumentException("Invalid admitted TCP role or endpoint.");
    }


    private static async Task ServerAsync(bool measured, Process process, long affinity, CancellationToken ct)
    {
        var service = new CapacityProofService();
        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10))
            .UseRuntime(options =>
            {
                options.FlowControl.MaxConcurrentCallsPerConnection = 32;
                options.FlowControl.MaxConcurrentCallsPerServer = 32;
            })
            .UseAdmissionControl(options => options.Global.UseConcurrency(16))
            .ReplaceService<ICapacityProof>(service);
        int port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        await using var server = (SharpLinkServer)serverBuilder.Build();
        await server.StartAsync(ct);
        var program = server.CurrentAdmissionProgramForTests ?? throw new InvalidOperationException("Configured admission missing.");
        Check(program.Controller.MaxQueuedCallsForTests == 0, "accepted fixture may not queue");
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
                Stopwatch.Frequency, Environment.ProcessorCount, ServerGC = System.Runtime.GCSettings.IsServerGC, Affinity = affinity
            });
            while (await Console.In.ReadLineAsync(ct) is { } command)
            {
                await DrainAsync();
                if (command == "warm" && baseline is null)
                {
                    var seen = await activation.Task.WaitAsync(ct);
                    Write(new { Kind = "ServerWarm", Invocations = Volatile.Read(ref service.HandlerEntries),
                        seen.PrivateToken, seen.Deadline });
                    continue;
                }
                if (command == "begin" && baseline is null)
                {
                    baseline = Capture();
                    Write(new { Kind = "Opened", Invocations = baseline.Value.Invocations });
                    continue;
                }
                if (command == "end" && baseline is { } before)
                {
                    var after = Capture();
                    baseline = null;
                    Write(new { Kind = "ServerCell", N = after.Invocations - before.Invocations,
                        CpuTicks = after.CpuTicks - before.CpuTicks, Bytes = after.Bytes - before.Bytes,
                        Affinity = ReadAffinity(process, affinity), GcCollections = new[] { after.Gen0 - before.Gen0, after.Gen1 - before.Gen1, after.Gen2 - before.Gen2 } });
                    continue;
                }
                if (command == "done" && baseline is null)
                {
                    Write(new { Kind = "ServerDone", Invocations = Volatile.Read(ref service.HandlerEntries), QueuedCalls = 0, ActiveCalls = 0 });
                    return;
                }
                throw new InvalidOperationException($"Unexpected server control step: {command}");
            }
            throw new InvalidOperationException("No server drain receipt requested.");
        }
        finally { ServerCallCancellationState.BeforeRequestActivationForTests = null; }

        Stamp Capture() => new(Volatile.Read(ref service.HandlerEntries),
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

    private static async Task ClientAsync(int[] ports, bool measured, Process process, long affinity, CancellationToken ct)
    {
        var routes = new List<ClientRoute>(ports.Length);
        try
        {
            for (int route = 0; route < ports.Length; route++)
                routes.Add(await ClientRoute.OpenAsync(route, ports[route], measured, ct));

            using var gate = measured ? new BatchClock() : null;
            foreach (var route in routes)
                route.ReportReady(affinity);

            while (await Console.In.ReadLineAsync(ct) is { } command)
            {
                if (command == "quit")
                {
                    Check(routes.All(route => route.Done), "missing original-session completion");
                    Write(new { Kind = "ClientStopped", Affinity = ReadAffinity(process, affinity), Routes = routes.Count });
                    return;
                }
                int split = command.IndexOf(' ');
                if (split <= 0 || !int.TryParse(command.AsSpan(0, split), out int index) || (uint)index >= routes.Count)
                    throw new InvalidOperationException("Each client request must name one of its prepared routes.");
                await routes[index].ExecuteAsync(command[(split + 1)..], process, gate, affinity);
            }
            throw new InvalidOperationException("No last client drain receipt requested.");
        }
        finally
        {
            await Task.WhenAll(routes.Select(route => route.DisposeAsync().AsTask()));
        }
    }

    private sealed class ClientRoute(
        int route, SharpLinkClient client, Admission outcomes, ICapacityProof service,
        Guid session, bool measured, CancellationToken ct) : IAsyncDisposable
    {
        private readonly Task[] _cohort = new Task[Workers];
        private int _calls;
        public bool Done { get; private set; }

        public static async Task<ClientRoute> OpenAsync(int route, int port, bool measured, CancellationToken ct)
        {
            var outcomes = new Admission(measured ? 4_000_000 : 160);
            var client = CreateClient("paced-admitted-client", port, outcomes);
            try
            {
                await client.ConnectAsync(ct);
                var proxy = client.CreateProxy<ICapacityProof>();
                await proxy.PrepareAsync(TimeSpan.FromSeconds(10), ct);
                var state = new ClientRoute(route, client, outcomes, proxy.Service, Session(client), measured, ct);
                int warmPerWorker = measured ? WarmPerWorker : 2;
                await state.BatchAsync(warmPerWorker);
                state.Verify(Workers * warmPerWorker);
                return state;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }

        public void ReportReady(long affinity) => Write(new
        {
            Kind = "Ready", Path = "admitted", Session = session, Route = route, BatchSize, Concurrency = Workers, Warm = _calls,
            Pid = Environment.ProcessId, Runtime = Environment.Version.ToString(), Environment.ProcessorCount,
            Stopwatch.Frequency, ServerGC = System.Runtime.GCSettings.IsServerGC, Affinity = affinity
        });

        public async Task ExecuteAsync(string command, Process process, BatchClock? gate, long affinity)
        {
            Check(!Done, "the selected route has already finished");
            if (command == "done")
            {
                Verify(0);
                Done = true;
                Write(new { Kind = "Done", Calls = _calls, Session = session, Route = route, SameSession = true });
                return;
            }
            if (!measured)
            {
                Check(command == "proof", "only the functional batch is enabled locally");
                await BatchAsync(PerWorker);
                Verify(BatchSize);
                Write(new { Kind = "Proof", N = BatchSize, WireReports = BatchSize, Session = session, Route = route, Pid = process.Id });
                return;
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
            Array.Sort(samples);
            Array.Sort(durations);
            Write(new
            {
                Kind = "Cell", N = samples.Length, Elapsed = elapsed, CpuTicks = cpu, Bytes = bytes, Session = session,
                Route = route, Pid = process.Id, Affinity = ReadAffinity(process, affinity),
                WireReports = samples.Length, PeriodUs = periodUs, Groups = groups, Interval = interval, MinGap = observedGap,
                MaximumLag = maximumLag, Debt = debt, Overruns = overruns, P995Batch = durations[(int)Math.Ceiling(groups * .995) - 1],
                MaximumBatch = durations[^1], Histogram = Compress(samples)
            });
        }

        public ValueTask DisposeAsync() => client.DisposeAsync();

        private void Verify(int n)
        {
            _calls += n;
            Check(outcomes.Complete && outcomes.Acquired == _calls && outcomes.Succeeded == _calls && Session(client) == session,
                "each admitted RPC must receive a real success and one report on the original TCP session");
        }

        private async Task BatchAsync(int count, long[]? samples = null, int offset = 0)
        {
            for (int worker = 0; worker < Workers; worker++)
                _cohort[worker] = WorkAsync(worker, count, samples, offset + worker * count);
            await Task.WhenAll(_cohort).WaitAsync(ct);
        }

        private async Task WorkAsync(int worker, int count, long[]? samples, int offset)
        {
            for (int i = 0; i < count; i++)
            {
                long start = samples is null ? 0 : Stopwatch.GetTimestamp();
                if (await service.TryAsync(worker) != worker)
                    throw new InvalidOperationException("The admitted server result changed.");
                if (samples is not null)
                    samples[offset + i] = Stopwatch.GetTimestamp() - start;
            }
        }
    }

    private static long ReadAffinity(Process process, long expected)
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("This peer requires Windows affinity.");
        process.Refresh();
        long observed = process.ProcessorAffinity.ToInt64();
        Check(observed == expected, "the warmed peer lost its original affinity");
        return observed;
    }


    private static long NextRelease(long due, long start, long end, long interval, long minSpacing)
    {
        long nominal = due + interval;
        // Skip the missed slots, without adding a spare full interval after every overrun.
        long missed = end > nominal ? (end - nominal + interval - 1) / interval : 0;
        return Math.Max(nominal + missed * interval, start + minSpacing);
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

    private static void Write<T>(T result) => Console.WriteLine(JsonSerializer.Serialize(result));
    private readonly record struct Stamp(int Invocations, long CpuTicks, long Bytes, int Gen0, int Gen1, int Gen2);
    private readonly record struct Bucket(long Ticks, int Count);
}
