using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

// A narrow probe of the actual private SHM segment pools. Each invocation loads
// exactly one Runtime assembly and runs exactly one pool/concurrency sample.
// No package dependency, benchmark framework, or replacement pool implementation.
try
{
    var options = Options.Parse(args);
    var assemblyPath = Path.GetFullPath(options.Assembly);
    var assemblyDirectory = Path.GetDirectoryName(assemblyPath)!;
    var resolver = new AssemblyDependencyResolver(assemblyPath);
    AssemblyLoadContext.Default.Resolving += (_, name) =>
    {
        foreach (var directory in options.DependencyDirectories.Prepend(assemblyDirectory))
        {
            var candidate = Path.Combine(directory, name.Name + ".dll");
            if (File.Exists(candidate))
                return AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(candidate));
        }
        var resolved = resolver.ResolveAssemblyToPath(name);
        return resolved is null ? null : AssemblyLoadContext.Default.LoadFromAssemblyPath(resolved);
    };

    var assemblyBytes = File.ReadAllBytes(assemblyPath);
    var assemblySha256 = Convert.ToHexStringLower(SHA256.HashData(assemblyBytes));
    var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
    var access = PoolAccess.Create(assembly, options.Pool, options.BufferBytes);
    using var process = Process.GetCurrentProcess();
    using var phases = new Barrier(options.Workers + 1);
    var counts = new int[options.Workers];
    var latency = new long[options.Workers][];
    var warmLatency = new long[options.Workers][];
    var failures = new Exception?[options.Workers];
    var threads = new Thread[options.Workers];
    for (var worker = 0; worker < options.Workers; worker++)
    {
        counts[worker] = options.Operations / options.Workers + (worker < options.Operations % options.Workers ? 1 : 0);
        latency[worker] = new long[(counts[worker] + options.LatencyStride - 1) / options.LatencyStride];
        warmLatency[worker] = new long[(options.WarmupPerWorker + options.LatencyStride - 1) / options.LatencyStride];
        var workerId = worker;
        threads[worker] = new Thread(() =>
        {
            try
            {
                Arrive(phases); // Start warmup; also initialize Barrier wait resources.
                RunOperations(options.WarmupPerWorker, options.LatencyStride, access, warmLatency[workerId]);
                Arrive(phases); // Every worker has warmed its ArrayPool and pool path.
                Arrive(phases); // Parent starts process-wide counters before releasing us.
                RunOperations(counts[workerId], options.LatencyStride, access, latency[workerId]);
                Arrive(phases); // All synchronous returns are complete.
                Arrive(phases); // Keep thread teardown outside the allocation window.
            }
            catch (Exception error)
            {
                failures[workerId] = error;
            }
        }) { IsBackground = true, Name = "segment-probe-" + worker };
        threads[worker].Start();
    }

    Arrive(phases);
    Arrive(phases);
    process.Refresh();
    var cpuBefore = process.TotalProcessorTime;
    var collectionsBefore = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
    var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
    var started = Stopwatch.GetTimestamp();
    Arrive(phases);
    Arrive(phases);
    var stopped = Stopwatch.GetTimestamp();
    var allocatedAfter = GC.GetTotalAllocatedBytes(precise: true);
    var collectionsAfter = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
    process.Refresh();
    var cpuAfter = process.TotalProcessorTime;
    Arrive(phases);
    foreach (var thread in threads)
    {
        if (!thread.Join(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("A segment-probe worker did not exit after measurement.");
    }
    var failure = failures.FirstOrDefault(value => value is not null);
    if (failure is not null)
        throw new InvalidOperationException("A segment-probe worker failed.", failure);

    var elapsedSeconds = (stopped - started) / (double)Stopwatch.Frequency;
    var sampledTicks = latency.SelectMany(values => values).ToArray();
    Array.Sort(sampledTicks);
    var totalBytes = allocatedAfter - allocatedBefore;
    var record = new
    {
        schemaVersion = 1,
        label = options.Label,
        pool = options.Pool,
        assemblyPath,
        assemblySha256,
        assemblyInformationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        timestampUtc = DateTimeOffset.UtcNow,
        workers = options.Workers,
        totalOperations = options.Operations,
        operationsPerWorker = counts,
        warmupPerWorker = options.WarmupPerWorker,
        bufferBytes = options.BufferBytes,
        retainedSegmentCapacity = access.RetainedCapacity,
        elapsedSeconds,
        throughputOperationsPerSecond = options.Operations / elapsedSeconds,
        wallNanosecondsPerOperation = elapsedSeconds * 1_000_000_000 / options.Operations,
        processCpuMilliseconds = (cpuAfter - cpuBefore).TotalMilliseconds,
        processCpuNanosecondsPerOperation = (cpuAfter - cpuBefore).TotalMilliseconds * 1_000_000 / options.Operations,
        allocatedBefore,
        allocatedAfter,
        totalAllocatedBytes = totalBytes,
        allocatedBytesPerOperation = totalBytes / (double)options.Operations,
        gcCollections = collectionsAfter.Zip(collectionsBefore, (after, before) => after - before).ToArray(),
        latencySampling = new
        {
            stride = options.LatencyStride,
            count = sampledTicks.Length,
            ticksPerSecond = Stopwatch.Frequency,
            p50Nanoseconds = Percentile(sampledTicks, 0.50),
            p95Nanoseconds = Percentile(sampledTicks, 0.95),
            p99Nanoseconds = Percentile(sampledTicks, 0.99),
            p999Nanoseconds = Percentile(sampledTicks, 0.999),
            maxNanoseconds = Percentile(sampledTicks, 1.0),
            sortedRawTicks = sampledTicks
        },
        environment = new
        {
            framework = RuntimeInformation.FrameworkDescription,
            runtimeVersion = Environment.Version.ToString(),
            os = RuntimeInformation.OSDescription,
            osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount,
            serverGc = GCSettings.IsServerGC,
            gcLatencyMode = GCSettings.LatencyMode.ToString(),
            cpuModel = ReadCpuModel(),
            dotnetTieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            dotnetTieredPgo = Environment.GetEnvironmentVariable("DOTNET_TieredPGO"),
            dotnetProcessorCount = Environment.GetEnvironmentVariable("DOTNET_PROCESSOR_COUNT")
        },
        scope = "Actual segment Rent + Initialize(ArrayPool.Rent) + Release(ArrayPool.Return) + Return; worker startup, delegate compilation, warmup and teardown excluded. Barrier/harness work inside the window is included without subtraction. Allocation count is process-wide; latency is a deterministic one-in-stride sample of complete rent/return operations. This is not an RPC or transport end-to-end benchmark."
    };
    Console.WriteLine(JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

static void Arrive(Barrier barrier)
{
    if (!barrier.SignalAndWait(TimeSpan.FromSeconds(60)))
        throw new TimeoutException("A segment-probe phase exceeded 60 seconds.");
}

static void RunOperations(int count, int latencyStride, PoolAccess access, long[] latency)
{
    var rent = access.Rent;
    var giveBack = access.Return;
    var mask = latencyStride - 1;
    var sample = 0;
    for (var operation = 0; operation < count; operation++)
    {
        if ((operation & mask) == 0)
        {
            var started = Stopwatch.GetTimestamp();
            giveBack(rent());
            latency[sample++] = Stopwatch.GetTimestamp() - started;
        }
        else
        {
            giveBack(rent());
        }
    }
}

static double Percentile(long[] sortedTicks, double probability)
{
    var index = Math.Clamp((int)Math.Ceiling(sortedTicks.Length * probability) - 1, 0, sortedTicks.Length - 1);
    return sortedTicks[index] * (1_000_000_000.0 / Stopwatch.Frequency);
}

static string? ReadCpuModel()
{
    if (!OperatingSystem.IsLinux() || !File.Exists("/proc/cpuinfo"))
        return null;
    return File.ReadLines("/proc/cpuinfo")
        .FirstOrDefault(line => line.StartsWith("model name", StringComparison.Ordinal))?
        .Split(':', 2)[1].Trim();
}

sealed record PoolAccess(Func<object> Rent, Action<object> Return, int RetainedCapacity)
{
    internal static PoolAccess Create(Assembly assembly, string pool, int bufferBytes)
    {
        var staging = pool == "staging";
        var outerName = "SharpLink.Runtime." + (staging ? "SharedMemoryPipeReader" : "SharedMemoryPipeWriter");
        var owner = assembly.GetType(outerName, throwOnError: true)!
            .GetNestedType(staging ? "PooledReadBuffer" : "PooledSpillBuffer", BindingFlags.NonPublic)!;
        var segment = owner.GetNestedType(staging ? "StagingSegment" : "SpillSegment", BindingFlags.NonPublic)!;
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var rent = owner.GetMethod("RentSegment", flags)!;
        var call = staging
            ? Expression.Call(rent, Expression.Constant(bufferBytes), Expression.Constant(123L))
            : Expression.Call(rent, Expression.Constant(bufferBytes));
        var rentDelegate = Expression.Lambda<Func<object>>(Expression.Convert(call, typeof(object))).Compile();
        var value = Expression.Parameter(typeof(object), "segment");
        var returnDelegate = Expression.Lambda<Action<object>>(
            Expression.Call(owner.GetMethod("ReturnSegment", flags)!, Expression.Convert(value, segment)), value).Compile();
        var retainedCapacity = (int)owner.GetField("MaxRetainedSegments", flags)!.GetRawConstantValue()!;
        return new PoolAccess(rentDelegate, returnDelegate, retainedCapacity);
    }
}

sealed record Options(
    string Assembly,
    string Pool,
    int Workers,
    int Operations,
    int WarmupPerWorker,
    int BufferBytes,
    int LatencyStride,
    string Label,
    string[] DependencyDirectories)
{
    internal static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var dependencies = new List<string>();
        for (var index = 0; index < args.Length; index += 2)
        {
            if (index + 1 == args.Length || !args[index].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Expected --name value pairs.");
            if (args[index] == "--dependency-dir")
                dependencies.Add(Path.GetFullPath(args[index + 1]));
            else
                values.Add(args[index], args[index + 1]);
        }
        string Get(string key, string fallback) => values.GetValueOrDefault(key, fallback);
        var assembly = Get("--assembly", "");
        var pool = Get("--pool", "staging");
        var workers = int.Parse(Get("--workers", "1"));
        var operations = int.Parse(Get("--operations", "2000000"));
        var warmup = int.Parse(Get("--warmup", "100000"));
        var bytes = int.Parse(Get("--buffer-bytes", "256"));
        var stride = int.Parse(Get("--latency-stride", "1024"));
        if (!File.Exists(assembly) || (pool != "staging" && pool != "spill") || workers < 1 ||
            operations < workers || warmup < 1 || bytes < 1 || stride < 1 || (stride & (stride - 1)) != 0)
            throw new ArgumentException("Invalid assembly/pool/workers/operations/warmup/buffer-bytes/latency-stride.");
        return new Options(assembly, pool, workers, operations, warmup, bytes, stride, Get("--label", "unspecified"), dependencies.ToArray());
    }
}
