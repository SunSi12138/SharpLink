using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

// Independent of the allocation gate: same generated Unary fixture and Meter
// witness, but only timing/CPU are sampled here. This is not an A/A or A/B gate.
internal static class RpcFeaturePerformanceRunner
{
    private const int WarmupOperations = 4096;

    internal static async Task RunAsync(string[] args)
    {
        if (args.Length != 3 || args[0] is not ("on" or "off") ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var operations) ||
            operations is < 128 or > 16_384)
            throw new ArgumentException("Usage: --rpc-feature-performance <off|on> <operations> <output-json>");
        EnsureRelease();
        if (!RuntimeFeature.IsDynamicCodeCompiled || Environment.Version.Major != 10)
            throw new InvalidOperationException("This feature smoke uses .NET 10 JIT.");
        var meterEnabled = args[0] == "on";
        await using var fixture = await RpcAllocationBaselineFixture.CreateAsync(1, false, false).ConfigureAwait(false);
        using var meter = new RpcAllocationMeterWitness(meterEnabled);
        // The fixture uses the first argument as its handler slot; this is the same c1 payload as M01.
        for (var i = 0; i < WarmupOperations; i++)
            RequireExpected(await fixture.Rpc.AddAsync(0, i).ConfigureAwait(false), i);
        if (!fixture.WaitUntilDrained().IsDrained)
            throw new InvalidOperationException("Warm-up left physical work behind.");

        var latencies = new long[operations];
        Array.Fill(latencies, -1L);
        using var process = Process.GetCurrentProcess();
        var beforeMeter = meter.Capture();
        var beforeHandler = fixture.CaptureHandlerCounts();
        var beforeCpu = process.TotalProcessorTime.Ticks;
        var begin = Stopwatch.GetTimestamp();
        for (var i = 0; i < operations; i++)
        {
            var next = Stopwatch.GetTimestamp();
            RequireExpected(await fixture.Rpc.AddAsync(0, i).ConfigureAwait(false), i);
            latencies[i] = Stopwatch.GetTimestamp() - next;
        }
        var elapsed = Stopwatch.GetTimestamp() - begin;
        var cpu = process.TotalProcessorTime.Ticks - beforeCpu;

        var drain = fixture.WaitUntilDrained();
        var completed = fixture.CaptureHandlerCounts().Since(beforeHandler);
        var receipt = meter.Capture().Since(beforeMeter);
        var meterValid = meter.IsValidMode() && receipt.Matches(meterEnabled ? operations : 0);
        using var file = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(file, new
        {
            schemaVersion = 1,
            transport = "tcp-loopback-same-process",
            shape = "prepared-generated-unary-int32-int32-to-int32",
            runtimePatch = Environment.Version.ToString(),
            framework = RuntimeInformation.FrameworkDescription,
            operatingSystem = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            configuration = "Release",
            runtimeProfile = "Balanced",
            jit = true,
            concurrency = 1,
            warmupOperations = WarmupOperations,
            operations = completed.Calls,
            frequency = Stopwatch.Frequency,
            elapsedTicks = elapsed,
            cpuTicks = cpu,
            latencyTicks = latencies,
            sameSessionDrained = drain.IsDrained,
            meterMode = args[0],
            meterInstrumentCount = meter.InstrumentCount,
            meterValid,
            meterReceipt = receipt,
            physicalSession = fixture.PhysicalSession
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });

        if (!drain.IsDrained || !meterValid || elapsed <= 0 || cpu < 0 || completed.Calls != operations ||
            completed.Registered != 0 || completed.Published != 0 || completed.Consumed != 0)
            Environment.ExitCode = 1;
    }

    private static void EnsureRelease()
    {
#if !SHARPLINK_RELEASE_BUILD
        throw new InvalidOperationException("Build in Release to capture the feature smoke.");
#endif
    }

    private static void RequireExpected(int actual, int expected)
    {
        if (actual != expected)
            throw new InvalidOperationException("Unexpected prepared Unary response.");
    }
}
