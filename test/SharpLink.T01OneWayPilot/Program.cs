using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SharpLink.Runtime;

namespace SharpLink.T01OneWayPilot;

internal static class Program
{
    private const int TicksPerSecond = 50; // Twenty-ms opportunities, never catch up across expired ticks.
    private const int WarmupSeconds = 15;
    private const int MeasurementSeconds = 30;

    private static async Task Main(string[] args)
    {
        if (args is ["--receiver-tail-self-test"])
        {
            OfferLedger.SelfTest();
            Console.WriteLine(JsonSerializer.Serialize(OfferLedger.Calibrate()));
            return;
        }

        if (args is ["--cadence-smoke"])
        {
            using var smokeProcess = Process.GetCurrentProcess();
            var smokeLedger = new OfferLedger(1_000);
            var smoke = await PaceAsync(new LocalSink(smokeLedger), smokeLedger, 0, 500, 2, smokeProcess);
            var simulatedReceiver = smokeLedger.Score(0, smoke.Planned, smoke.Start, 10, false);
            if (!smoke.HasCompleteAccounting || smoke.Errors != 0 || simulatedReceiver.BadRecords != 0 ||
                simulatedReceiver.Matched != smoke.Succeeded || simulatedReceiver.MissedSlots != smoke.MissedCadenceOffers ||
                smoke.DeliveredAtStop != smoke.Succeeded || !smoke.CadenceQualified)
                throw new InvalidOperationException("The local cadence-only smoke failed.");
            Console.WriteLine(JsonSerializer.Serialize(new { transport = false, smoke, simulatedReceiver }));
            return;
        }

        if (args.Length != 3 || args[0] is not ("--trial" or "--positive-control") ||
            args[1] != "8000" || Environment.Version != new Version(10, 0, 15))
            throw new ArgumentException("Use --trial 8000 RAW.gz or --positive-control 8000 RAW.gz on .NET 10.0.15, or a smoke entry point.");
        const int rate = 8_000;
        const int warmSlots = rate * WarmupSeconds;
        var positive = args[0] == "--positive-control";
        var ledger = new OfferLedger(rate * (WarmupSeconds + MeasurementSeconds));
        var calibrationBefore = OfferLedger.Calibrate();
        using var process = Process.GetCurrentProcess();
        await using var fixture = await Fixture.CreateAsync(ledger, positive);
        var initial = await fixture.DrainAsync(0);
        var warm = await PaceAsync(fixture, ledger, 0, rate, WarmupSeconds, process);
        var warmDrain = await fixture.DrainAsync(warm.Succeeded);
        var completedAtStart = fixture.Completed;
        var measured = await PaceAsync(fixture, ledger, warmSlots, rate, MeasurementSeconds, process);
        var final = await fixture.DrainAsync(completedAtStart + measured.Succeeded);
        var drainedStop = Stopwatch.GetTimestamp();
        var cpuAfterDrain = CpuTicks(process);
        var delivered = fixture.Completed - completedAtStart;
        var calibrationAfter = OfferLedger.Calibrate();
        var warmReceiver = ledger.Score(0, warm.Planned, warm.Start, rate / TicksPerSecond, positive);
        var receiver = ledger.Score(warmSlots, measured.Planned, measured.Start, rate / TicksPerSecond, positive);
        var valid = initial.IsDrained && warm.HasCompleteAccounting && warm.Errors == 0 &&
            warmDrain.IsDrained && measured.HasCompleteAccounting && measured.Errors == 0 &&
            final.IsDrained && delivered == measured.Succeeded && measured.Succeeded > 0 &&
            warmReceiver.BadRecords == 0 && warmReceiver.Matched == warm.Succeeded &&
            warmReceiver.MissedSlots == warm.MissedCadenceOffers &&
            receiver.BadRecords == 0 && receiver.Matched == measured.Succeeded &&
            receiver.MissedSlots == measured.MissedCadenceOffers;
        ledger.WriteRaw(args[2], warmSlots, measured.Planned, measured.Start, rate / TicksPerSecond);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            phase = positive ? "receiver-delay-positive" : "receiver-tail-trial",
            receiverBoundary = "inside generated handler: validated sequence/payload released to the harness, not handler exit",
            receiver,
            warmReceiver,
            receiverCalibration = new { before = calibrationBefore, after = calibrationAfter },
            rawOfferFile = args[2],
            positiveHoldObserved = positive && receiver.HeldOffers >= measured.Planned * 0.03 &&
                receiver.MinimumSelectedHoldTicks >= Stopwatch.Frequency / 1_000,
            profile = "generated OneWay c1, real SHM, default Balanced; no pre-send receive/idle poll",
            runtime = RuntimeInformation.FrameworkDescription,
            runtimeAssembly = typeof(RpcSession).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            serverGc = GCSettings.IsServerGC,
            availableProcessors = Environment.ProcessorCount,
            stopwatchFrequency = Stopwatch.Frequency,
            fixture.PhysicalSession,
            initial,
            warm,
            warmDrain,
            measured,
            final,
            delivered,
            drainedStop,
            tailCpuTicks = cpuAfterDrain - measured.CpuEnd,
            cpuTicksIncludingDrainPerDelivery = valid ? (double?)(cpuAfterDrain - measured.CpuStart) / delivered : null,
            steadyCpuTicksPerDelivery = valid && measured.DeliveredAtStop > 0
                ? (double?)(measured.CpuEnd - measured.CpuStart) / measured.DeliveredAtStop : null,
            valid,
            cadenceQualified = valid && warm.CadenceQualified && measured.CadenceQualified
        }, new JsonSerializerOptions { WriteIndented = true }));

        if (!valid)
            Environment.ExitCode = 1;
    }

    private static async Task<Window> PaceAsync<T>(
        T sink, OfferLedger ledger, int firstOffer, int rate, int seconds, Process process) where T : IOfferSink
    {
        var perTick = rate / TicksPerSecond;
        var tickCount = checked(seconds * TicksPerSecond);
        var planned = checked(perTick * tickCount);
        var latencies = new long[planned];
        var series = new Backlog[tickCount];
        var completedBefore = sink.Completed;
        var started = Stopwatch.GetTimestamp();
        var cpuStart = CpuTicks(process);
        var succeeded = 0;
        var faults = 0;
        var missed = 0;
        string? firstError = null;
        for (var tick = 0; tick < tickCount; tick++)
        {
            await WaitUntilAsync(TickBoundary(started, tick)).ConfigureAwait(false);
            var deadline = TickBoundary(started, tick + 1);
            for (var slot = 0; slot < perTick; slot++)
            {
                var before = Stopwatch.GetTimestamp();
                if (before >= deadline)
                {
                    missed += perTick - slot;
                    break;
                }
                try
                {
                    var offerId = firstOffer + tick * perTick + slot;
                    ledger.Submitted(offerId, before);
                    await sink.SendAsync(offerId).ConfigureAwait(false);
                    var local = Stopwatch.GetTimestamp();
                    ledger.LocalCompletion(offerId, local);
                    latencies[succeeded++] = local - before;
                }
                catch (Exception error)
                {
                    faults++;
                    firstError ??= error.ToString();
                }
            }
            series[tick] = sink.Observe(succeeded, completedBefore);
        }

        await WaitUntilAsync(TickBoundary(started, tickCount)).ConfigureAwait(false);
        var stop = Stopwatch.GetTimestamp();
        var cpuEnd = CpuTicks(process);
        var deliveredAtStop = sink.Completed - completedBefore;
        // Hold preallocated samples; score only while serializing the receipt, after
        // the last physical drain and CPU endpoint were captured.
        return new Window(rate, seconds, planned, succeeded, faults, missed, deliveredAtStop,
            started, stop, cpuStart, cpuEnd, latencies, firstError, series);
    }

    private static async ValueTask WaitUntilAsync(long due)
    {
        while (Stopwatch.GetTimestamp() is var now && now < due)
        {
            var ms = Math.Max(1, (int)Math.Ceiling((due - now) * 1_000d / Stopwatch.Frequency));
            await Task.Delay(ms).ConfigureAwait(false);
        }
    }

    private static long TickBoundary(long start, int tick) => start + (long)tick * Stopwatch.Frequency / TicksPerSecond;

    private static long CpuTicks(Process process)
    {
        process.Refresh();
        return process.TotalProcessorTime.Ticks;
    }

    private sealed record Window(int OfferedRate, int Seconds, int Planned, int Succeeded, int Errors,
        int MissedCadenceOffers, long DeliveredAtStop, long Start, long Stop, long CpuStart, long CpuEnd,
        [property: JsonIgnore] long[] Latencies, string? FirstError, Backlog[] PerTick)
    {
        public long? CallerP99StopwatchTicks
        {
            get
            {
                if (Succeeded == 0)
                    return null;
                Array.Sort(Latencies, 0, Succeeded);
                return Latencies[(int)((99L * Succeeded + 99) / 100) - 1];
            }
        }
        public int Attempted => Succeeded + Errors;
        public bool HasCompleteAccounting => Planned == Attempted + MissedCadenceOffers;
        public long MaxDeliveryBacklog => PerTick.Max(s => s.DeliveryBacklog);
        public long MaxClientSendBytes => PerTick.Max(s => s.ClientSendBytes);
        public long MaxServerSendBytes => PerTick.Max(s => s.ServerSendBytes);
        public double? CallerP99Microseconds => CallerP99StopwatchTicks is long ticks
            ? ticks * 1_000_000d / Stopwatch.Frequency : null;
        public bool CadenceQualified => HasCompleteAccounting && Errors == 0 && Succeeded * 100L >= Planned * 97L &&
            MaxDeliveryBacklog <= OfferedRate / TicksPerSecond * 2L;
    }

    private sealed class LocalSink(OfferLedger ledger) : IOfferSink
    {
        public long Completed { get; private set; }
        public ValueTask SendAsync(int offerId)
        {
            var entered = Stopwatch.GetTimestamp();
            if (!ledger.Delivered(offerId, entered, Stopwatch.GetTimestamp()))
                throw new InvalidOperationException("Duplicate simulated delivery.");
            Completed++;
            return ValueTask.CompletedTask;
        }
        public Backlog Observe(int succeeded, long completedBefore) => new(
            succeeded, Completed - completedBefore, 0, 0);
    }
}

internal interface IOfferSink
{
    long Completed { get; }
    ValueTask SendAsync(int offerId);
    Backlog Observe(int succeeded, long completedBefore);
}

internal readonly record struct Backlog(int Succeeded, long Delivered, long ClientSendBytes, long ServerSendBytes)
{
    // Business handling can finish before the local send continuation runs.
    public long DeliveryBacklog => Math.Max(0, Succeeded - Delivered);
}
