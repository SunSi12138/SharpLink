using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SharpLink.Abstractions;

if (args is not [var mode, var count] ||
    mode is not ("off" or "both") ||
    !int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) ||
    iterations <= 0)
{
    throw new ArgumentException("Expected off/both and a positive iteration count.");
}

using var probe = new Probe(mode);
_ = probe.Run(180_000);
Thread.Sleep(25);
_ = probe.Run(60_000);
_ = ProbeThreadClock.GetNanoseconds();
_ = Stopwatch.GetTimestamp();
GC.Collect(2, GCCollectionMode.Forced, blocking: true);
GC.WaitForPendingFinalizers();
GC.Collect(2, GCCollectionMode.Forced, blocking: true);

probe.Reset();
var beforeWall = Stopwatch.GetTimestamp();
var beforeCpu = ProbeThreadClock.GetNanoseconds();
var checksum = probe.Run(iterations);
var threadCpuNs = ProbeThreadClock.GetNanoseconds() - beforeCpu;
var wallTicks = Stopwatch.GetTimestamp() - beforeWall;
probe.Validate(iterations, checksum);

Console.WriteLine(JsonSerializer.Serialize(new
{
    mode, iterations, threadCpuNs, wallTicks, frequency = Stopwatch.Frequency, checksum,
    failureCallbacks = probe.Failures,
    durationCallbacks = probe.Durations,
    runtime = RuntimeInformation.FrameworkDescription,
    arch = RuntimeInformation.ProcessArchitecture.ToString(),
    gcServer = GCSettings.IsServerGC,
    gcLatencyMode = GCSettings.LatencyMode.ToString()
}));

internal sealed class Probe : IDisposable
{
    private const string Failed = "sharplink.calls.failed";
    private const string Duration = "sharplink.calls.duration";
    private static readonly RpcMethodDescriptor Method = new(0x10010200001, 0x10010200002,
        RpcMethodKind.Unary, HasResponsePayload: true, HasClientStreams: false,
        HasMethodTimeout: false, MethodTimeout: null);
    private static readonly SharpLinkErrorCode[] Codes =
    [
        SharpLinkErrorCode.Unavailable, SharpLinkErrorCode.AlreadyExists,
        SharpLinkErrorCode.InvalidArgument, SharpLinkErrorCode.Internal
    ];
    private static readonly string[] Expected = ["Unavailable", "AlreadyExists", "InvalidArgument", "Internal"];
    private static object? s_injectionSink;
    private readonly Exception[] _errors = Array.ConvertAll(Codes, static c => new SharpLinkException(c, "fixture"));
    private readonly string _mode;
    private readonly bool _failed;
    private readonly bool _duration;
    private readonly MeterListener? _listener;
    private string? _expected;
    private int _errorsSeen;
    internal int Failures;
    internal int Durations;

    internal Probe(string mode)
    {
        _mode = mode;
        _failed = mode is "failed" or "both" or "both-inject";
        _duration = mode is "duration" or "both" or "both-inject";
        if (!_failed && !_duration)
            return;
        _listener = new MeterListener();
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "SharpLink" &&
                ((_failed && instrument.Name == Failed) || (_duration && instrument.Name == Duration)))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            Failures++;
            if (instrument.Name != Failed || value != 1 || !ValidateTags(tags))
                _errorsSeen++;
        });
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            Durations++;
            if (instrument.Name != Duration || value < 0 || !ValidateTags(tags))
                _errorsSeen++;
        });
        _listener.Start();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int Run(int iterations)
    {
        if (_mode == "format-old")
            return FormatOld(iterations);
        if (_mode == "format-new")
            return FormatNew(iterations);
        var inject = _mode == "both-inject";
        for (var i = 0; i < iterations; i++)
        {
            _expected = Expected[i & 3];
            var scope = SharpLinkTelemetry.StartClientCall(Method);
            scope.Complete(_errors[i & 3]);
            if (inject)
                Volatile.Write(ref s_injectionSink, new byte[128]);
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatOld(int iterations)
    {
        var result = 0;
        for (var i = 0; i < iterations; i++)
            result += Codes[i & 3].ToString().Length;
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatNew(int iterations)
    {
        var result = 0;
        for (var i = 0; i < iterations; i++)
        {
            var code = Codes[i & 3];
            result += (Enum.GetName(code) ?? code.ToString()).Length;
        }
        return result;
    }

    internal void Reset() => Failures = Durations = _errorsSeen = 0;

    internal void Validate(int iterations, int checksum)
    {
        if (_errorsSeen != 0 || Failures != (_failed ? iterations : 0) || Durations != (_duration ? iterations : 0))
            throw new InvalidOperationException("Invalid real callback parity.");
        if (_mode.StartsWith("format-", StringComparison.Ordinal))
        {
            var expected = Expected.Sum(static name => name.Length) * (iterations >> 2);
            for (var i = 0; i < (iterations & 3); i++)
                expected += Expected[i].Length;
            if (checksum != expected)
                throw new InvalidOperationException("Invalid format checksum.");
        }
    }

    private bool ValidateTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length != 4)
            return false;
        var mask = 0;
        foreach (var tag in tags)
        {
            switch (tag)
            {
                case { Key: "rpc.side", Value: "client" }: mask |= 1; break;
                case { Key: "rpc.sharplink.contract_id", Value: long id } when id == Method.ContractId:
                    mask |= 2; break;
                case { Key: "rpc.sharplink.method_id", Value: long id } when id == Method.MethodId:
                    mask |= 4; break;
                case { Key: "rpc.sharplink.status", Value: string status } when status == _expected:
                    mask |= 8; break;
            }
        }
        return mask == 15;
    }

    public void Dispose() => _listener?.Dispose();
}


internal static class ProbeThreadClock
{
    // Linux x64 CLOCK_THREAD_CPUTIME_ID. The wall-clock window is reported separately.
    private const int ThreadCpuTime = 3;

    [DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clock, out Timespec value);

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    internal static long GetNanoseconds()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            ClockGetTime(ThreadCpuTime, out var time) != 0)
            throw new InvalidOperationException("Expected the Linux x64 calling-thread CPU clock.");
        return checked(time.Seconds * 1_000_000_000 + time.Nanoseconds);
    }
}
