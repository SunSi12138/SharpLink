using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.Runtime;

namespace SharpLink.Benchmarks;

/// <summary>
/// Reproducible storage/deadline evidence runner for issue #252. The historical class/CLI name is
/// retained so recorded evidence commands remain runnable. The implementation label records
/// whether this checkout uses eager-flat, lazy-flat, inline-then-flat or inline-then-paged storage.
/// </summary>
internal static class PendingRequestSegmentationEvidenceRunner
{
    private const int Capacity = 65_536;
    private static readonly Exception CleanupException = new IOException("pending-request evidence cleanup");
    private static readonly ReadOnlySequence<byte> CompletionPayload = new(new byte[sizeof(int)]);

    public static async Task RunAsync(string[] args)
    {
        if (args.Length == 0)
        {
            throw new ArgumentException(
                "Expected evidence mode: memory, construction, scan, lateness, churn-memory, churn-scan, churn-lateness, or heap-hold.");
        }

        switch (args[0])
        {
            case "memory":
                RunMemory(args[1..]);
                return;
            case "construction":
                RunConstruction(args[1..]);
                return;
            case "scan":
                RunScanCore(args[1..], churn: false);
                return;
            case "lateness":
                await RunLatenessCoreAsync(args[1..], churn: false).ConfigureAwait(false);
                return;
            case "churn-memory":
                RunChurnMemory(args[1..]);
                return;
            case "churn-scan":
                RunScanCore(args[1..], churn: true);
                return;
            case "churn-lateness":
                await RunLatenessCoreAsync(args[1..], churn: true).ConfigureAwait(false);
                return;
            case "heap-hold":
                RunHeapHold(args[1..]);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(args), args[0], "Unknown pending-request evidence mode.");
        }
    }

    private static void RunMemory(string[] args)
    {
        var active = GetInt32(args, "--active", required: true);
        var connections = GetInt32(args, "--connections", 1000);
        ValidateMemoryActive(active);
        ValidateConnections(connections);

        WarmUp();
        var tables = new OutboundPendingTable[connections];
        var operations = new RpcRequestOperation<int>[checked(connections * active)];
        ForceFullGc();
        var before = GC.GetTotalMemory(forceFullCollection: true);

        PopulateTables(tables, operations, active, churn: false);

        ForceFullGc();
        var after = GC.GetTotalMemory(forceFullCollection: true);
        WriteMemoryResult("memory", tables, active, connections, Math.Max(0, after - before), churn: false);
        Cleanup(tables, operations);
    }

    private static void RunChurnMemory(string[] args)
    {
        var active = GetInt32(args, "--active", required: true);
        var connections = GetInt32(args, "--connections", 100);
        if (active is not (0 or 1))
            throw new ArgumentOutOfRangeException(nameof(args), "Post-churn memory evidence active count must be 0 or 1.");
        ValidateConnections(connections);

        WarmUp();
        var tables = new OutboundPendingTable[connections];
        var operations = new RpcRequestOperation<int>[checked(connections * active)];
        ForceFullGc();
        var before = GC.GetTotalMemory(forceFullCollection: true);

        PopulateTables(tables, operations, active, churn: true);

        ForceFullGc();
        var after = GC.GetTotalMemory(forceFullCollection: true);
        WriteMemoryResult("churn-memory", tables, active, connections, Math.Max(0, after - before), churn: true);
        Cleanup(tables, operations);
    }

    private static void RunConstruction(string[] args)
    {
        var connections = GetInt32(args, "--connections", 1000);
        ValidateConnections(connections);
        WarmUp();
        var tables = new OutboundPendingTable[connections];
        ForceFullGc();
        var allocationBefore = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();

        for (var index = 0; index < tables.Length; index++)
            tables[index] = CreateTable(TimeProvider.System);

        var elapsedTicks = Stopwatch.GetTimestamp() - started;
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocationBefore;
        var result = new
        {
            mode = "construction",
            implementation = GetImplementation(tables[0]),
            slotsMaterialized = GetOptionalBoolean(tables[0], "SlotsMaterialized"),
            capacity = Capacity,
            connections,
            nanosecondsPerConnection = elapsedTicks * 1_000_000_000d / Stopwatch.Frequency / connections,
            allocatedBytesPerConnection = allocatedBytes / (double)connections
        };
        Console.WriteLine(JsonSerializer.Serialize(result));

        Cleanup(tables, []);
    }

    private static void RunScanCore(string[] args, bool churn)
    {
        var active = GetInt32(args, "--active", churn ? 1 : 0, required: !churn);
        var deadlines = GetInt32(args, "--deadlines", churn ? 1 : 0, required: !churn);
        var iterations = GetInt32(args, "--iterations", 10_000);
        if (active <= 0 || deadlines <= 0 || deadlines > active || iterations <= 0)
            throw new ArgumentOutOfRangeException(nameof(args), "Scan evidence requires positive iterations and 0 < deadlines <= active.");

        var timeProvider = new ManualEvidenceTimeProvider();
        using var table = CreateTable(timeProvider);
        if (churn)
            ChurnOneFullIdCycle(table);

        var operations = new RpcRequestOperation<int>[active];
        var deadline = RpcDeadline.Create(TimeSpan.FromHours(1), timeProvider);
        for (var index = 0; index < active; index++)
        {
            operations[index] = index < deadlines
                ? table.Rent(
                    Int32Codec.Instance,
                    PendingCallKind.Unary,
                    deadline,
                    CancellationToken.None,
                    out _)
                : table.Rent<int>(out _);
        }

        var scan = GetDeadlineScanDelegate();
        for (var index = 0; index < 100; index++)
            scan(table);

        var started = Stopwatch.GetTimestamp();
        for (var index = 0; index < iterations; index++)
            scan(table);
        var elapsedTicks = Stopwatch.GetTimestamp() - started;

        var result = new
        {
            mode = churn ? "churn-scan" : "scan",
            implementation = GetImplementation(table),
            slotsMaterialized = GetOptionalBoolean(table, "SlotsMaterialized"),
            capacity = Capacity,
            churn,
            active,
            deadlines,
            iterations,
            inspectedSlots = GetDeadlineSlotSpan(table),
            nanosecondsPerScan = elapsedTicks * 1_000_000_000d / Stopwatch.Frequency / iterations
        };
        Console.WriteLine(JsonSerializer.Serialize(result));

        table.FailAllPendingRequests(CleanupException);
        ObserveFailures(operations);
    }

    private static async Task RunLatenessCoreAsync(string[] args, bool churn)
    {
        var iterations = GetInt32(args, "--iterations", 40);
        var deadlineMilliseconds = GetInt32(args, "--deadline-ms", 20);
        if (iterations <= 0 || deadlineMilliseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(args));

        using var table = CreateTable(TimeProvider.System);
        if (churn)
            ChurnOneFullIdCycle(table);

        await ObserveOneDeadlineAsync(table, 5).ConfigureAwait(false);
        var lateness = new double[iterations];
        for (var index = 0; index < iterations; index++)
        {
            var started = Stopwatch.GetTimestamp();
            var deadline = RpcDeadline.Create(TimeSpan.FromMilliseconds(deadlineMilliseconds), TimeProvider.System);
            var operation = table.Rent(
                Int32Codec.Instance,
                PendingCallKind.Unary,
                deadline,
                CancellationToken.None,
                out _);
            await ObserveDeadlineFailureAsync(operation).ConfigureAwait(false);
            var elapsedMilliseconds = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
            lateness[index] = Math.Max(0, elapsedMilliseconds - deadlineMilliseconds);
        }

        Array.Sort(lateness);
        var result = new
        {
            mode = churn ? "churn-lateness" : "lateness",
            implementation = GetImplementation(table),
            slotsMaterialized = GetOptionalBoolean(table, "SlotsMaterialized"),
            capacity = Capacity,
            churn,
            iterations,
            deadlineMilliseconds,
            p50LatenessMilliseconds = Percentile(lateness, 0.50),
            p95LatenessMilliseconds = Percentile(lateness, 0.95),
            maxLatenessMilliseconds = lateness[^1],
            inspectedSlots = GetDeadlineSlotSpan(table)
        };
        Console.WriteLine(JsonSerializer.Serialize(result));
    }

    private static void RunHeapHold(string[] args)
    {
        var active = GetInt32(args, "--active", required: true);
        var connections = GetInt32(args, "--connections", 100);
        var churn = GetInt32(args, "--churn", 0) != 0;
        var holdSeconds = GetInt32(args, "--hold-seconds", 90);
        ValidateMemoryActive(active);
        ValidateConnections(connections);
        if (holdSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(args), "Heap-hold duration must be positive.");

        WarmUp();
        var tables = new OutboundPendingTable[connections];
        var operations = new RpcRequestOperation<int>[checked(connections * active)];
        PopulateTables(tables, operations, active, churn);
        ForceFullGc();

        var result = new
        {
            mode = "heap-hold",
            implementation = GetImplementation(tables[0]),
            slotsMaterialized = GetOptionalBoolean(tables[0], "SlotsMaterialized"),
            capacity = Capacity,
            active,
            connections,
            churn,
            processId = Environment.ProcessId
        };
        Console.WriteLine(JsonSerializer.Serialize(result));
        Console.Out.Flush();

        Thread.Sleep(TimeSpan.FromSeconds(holdSeconds));
        Cleanup(tables, operations);
    }

    private static void PopulateTables(
        OutboundPendingTable[] tables,
        RpcRequestOperation<int>[] operations,
        int active,
        bool churn)
    {
        var operationIndex = 0;
        for (var connection = 0; connection < tables.Length; connection++)
        {
            var table = CreateTable(TimeProvider.System);
            tables[connection] = table;
            if (churn)
                ChurnOneFullIdCycle(table);
            for (var index = 0; index < active; index++)
                operations[operationIndex++] = table.Rent<int>(out _);
        }
    }

    private static void WriteMemoryResult(
        string mode,
        OutboundPendingTable[] tables,
        int active,
        int connections,
        long retainedBytes,
        bool churn)
    {
        var result = new
        {
            mode,
            implementation = GetImplementation(tables[0]),
            slotsMaterialized = GetOptionalBoolean(tables[0], "SlotsMaterialized"),
            capacity = Capacity,
            churn,
            active,
            connections,
            retainedBytes,
            retainedBytesPerConnection = retainedBytes / (double)connections
        };
        Console.WriteLine(JsonSerializer.Serialize(result));
    }

    private static void ChurnOneFullIdCycle(OutboundPendingTable table)
    {
        // Keep a real request live throughout the cycle. Serial churn from
        // construction would exercise only the inline cell and never promote.
        var held = table.Rent<int>(out var heldId);
        for (var index = 0; index < Capacity; index++)
        {
            var operation = table.Rent<int>(out var id);
            var payload = CompletionPayload;
            if (!table.Dispatch(id, ref payload))
                throw new InvalidOperationException("Full-cycle churn could not dispatch its pending request.");
            _ = operation.AsValueTask().GetAwaiter().GetResult();
        }
        var heldPayload = CompletionPayload;
        if (!table.Dispatch(heldId, ref heldPayload))
            throw new InvalidOperationException("Full-cycle churn lost its original inline request.");
        _ = held.AsValueTask().GetAwaiter().GetResult();
    }

    private static Action<OutboundPendingTable> GetDeadlineScanDelegate()
    {
        var method = typeof(OutboundPendingTable).GetMethod(
            "ScanExpiredDeadlines",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeof(OutboundPendingTable).FullName, "ScanExpiredDeadlines");
        return (Action<OutboundPendingTable>)method.CreateDelegate(typeof(Action<OutboundPendingTable>));
    }

    private static async Task ObserveOneDeadlineAsync(OutboundPendingTable table, int milliseconds)
    {
        var deadline = RpcDeadline.Create(TimeSpan.FromMilliseconds(milliseconds), TimeProvider.System);
        var operation = table.Rent(
            Int32Codec.Instance,
            PendingCallKind.Unary,
            deadline,
            CancellationToken.None,
            out _);
        await ObserveDeadlineFailureAsync(operation).ConfigureAwait(false);
    }

    private static async Task ObserveDeadlineFailureAsync(RpcRequestOperation<int> operation)
    {
        try
        {
            _ = await operation.AsValueTask().ConfigureAwait(false);
            throw new InvalidOperationException("Deadline evidence call completed successfully.");
        }
        catch (SharpLinkException exception) when (exception.Code == SharpLinkErrorCode.DeadlineExceeded)
        {
        }
    }

    private static void WarmUp()
    {
        using var table = CreateTable(TimeProvider.System, capacity: 64);
        var operation = table.Rent<int>(out var id);
        if (!table.TryComplete(id, PendingCallCompletionReason.ConnectionClosed, CleanupException))
            throw new InvalidOperationException("Evidence warm-up could not complete its pending request.");
        ObserveFailures([operation]);
    }

    private static OutboundPendingTable CreateTable(TimeProvider timeProvider, int capacity = Capacity)
        => new(
            capacity,
            Int32CodecProvider.Instance,
            NoopOwner.Instance,
            timeProvider);

    private static void Cleanup(
        OutboundPendingTable[] tables,
        RpcRequestOperation<int>[] operations)
    {
        foreach (var table in tables)
        {
            table.FailAllPendingRequests(CleanupException);
            table.Dispose();
        }
        ObserveFailures(operations);
    }

    private static void ObserveFailures(RpcRequestOperation<int>[] operations)
    {
        foreach (var operation in operations)
        {
            try
            {
                _ = operation.AsValueTask().GetAwaiter().GetResult();
            }
            catch (IOException exception) when (ReferenceEquals(exception, CleanupException))
            {
            }
        }
    }

    private static void ValidateMemoryActive(int active)
    {
        if (active is not (0 or 1 or 8))
            throw new ArgumentOutOfRangeException(nameof(active), "Memory evidence active count must be 0, 1, or 8.");
    }

    private static void ValidateConnections(int connections)
    {
        if (connections <= 0)
            throw new ArgumentOutOfRangeException(nameof(connections));
    }

    private static string GetImplementation(OutboundPendingTable table)
        => GetOptionalProperty<int>(table, "AttachedSlotCount").HasValue ? "inline-then-paged"
            : GetOptionalProperty<int>(table, "DeadlineSlotSpan").HasValue ? "inline-then-flat"
            : GetOptionalBoolean(table, "SlotsMaterialized").HasValue ? "lazy-flat" : "eager-flat";

    private static int GetDeadlineSlotSpan(OutboundPendingTable table)
        => GetOptionalProperty<int>(table, "DeadlineSlotSpan")
            ?? (GetOptionalBoolean(table, "SlotsMaterialized") is false ? 0 : Capacity);

    private static bool? GetOptionalBoolean(object instance, string propertyName)
        => GetOptionalProperty<bool>(instance, propertyName);

    private static T? GetOptionalProperty<T>(object instance, string propertyName) where T : struct
    {
        var property = instance.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return property?.GetValue(instance) is T value ? value : null;
    }

    private static int GetInt32(
        string[] args,
        string name,
        int defaultValue = 0,
        bool required = false)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
                return int.Parse(args[index + 1], System.Globalization.CultureInfo.InvariantCulture);
        }
        if (required)
            throw new ArgumentException($"Missing required argument '{name}'.");
        return defaultValue;
    }

    private static double Percentile(double[] sortedValues, double percentile)
    {
        var index = Math.Clamp(
            (int)Math.Ceiling(sortedValues.Length * percentile) - 1,
            0,
            sortedValues.Length - 1);
        return sortedValues[index];
    }

    private static void ForceFullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private sealed class Int32CodecProvider : IRpcCodecProvider
    {
        internal static Int32CodecProvider Instance { get; } = new();

        public IRpcCodec<T> GetCodec<T>()
        {
            if (typeof(T) == typeof(int))
                return (IRpcCodec<T>)(object)Int32Codec.Instance;
            throw new NotSupportedException(typeof(T).FullName);
        }
    }

    private sealed class Int32Codec : IRpcCodec<int>
    {
        internal static Int32Codec Instance { get; } = new();

        public void Serialize(in int value, IBufferWriter<byte> buffer)
        {
            var span = buffer.GetSpan(sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(span, value);
            buffer.Advance(sizeof(int));
        }

        public int Deserialize(in ReadOnlySequence<byte> buffer)
        {
            Span<byte> bytes = stackalloc byte[sizeof(int)];
            buffer.CopyTo(bytes);
            return BinaryPrimitives.ReadInt32LittleEndian(bytes);
        }
    }

    private sealed class NoopOwner : IPendingCallOwner
    {
        internal static NoopOwner Instance { get; } = new();

        public void OnPendingCallRegistered()
        {
        }

        public void OnPendingCallCompleted(in PendingCallCompletion completion)
        {
        }

        public void OnProducerCancellationCallbackFailed(Exception exception)
        {
        }
    }

    private sealed class ManualEvidenceTimeProvider : TimeProvider
    {
        private readonly long _timestamp = 0;
        private readonly DateTimeOffset _utcNow = DateTimeOffset.UnixEpoch;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => _timestamp;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
            => NoopTimer.Instance;

        private sealed class NoopTimer : ITimer
        {
            internal static NoopTimer Instance { get; } = new();

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => default;
        }
    }
}
