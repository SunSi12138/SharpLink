using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using RunProbe = System.Func<int, int, int, bool,
    (long WallTicks, long ThreadCpuNs, int Ops, long Checksum, int Gen0)>;

if (args is not [var phase, var basePath, var otherPath, var commonDirectory, var wireDirectory, var cohortArg, var cpuArg] ||
    phase is not ("check" or "aa" or "sensitivity") ||
    !int.TryParse(cohortArg, out var cohort) || cohort is < 0 or >= 4 || !int.TryParse(cpuArg, out var cpu) || cpu < 0 ||
    Environment.ProcessorCount != 1 ||
    GCSettings.IsServerGC || RuntimeInformation.FrameworkDescription != ".NET 10.0.15")
    throw new ArgumentException("Expected PHASE BASE OTHER COMMON WIRE COHORT (0–3) CPU, same runtime, single pinned CPU.");
if ((phase == "aa" || phase == "sensitivity") && Path.GetFullPath(basePath) != Path.GetFullPath(otherPath))
    throw new InvalidOperationException("Same-binary controls must load one exact assembly twice.");
var identityBefore = HostIdentity.Read(cpu);
var common = new Dictionary<string, Assembly>(StringComparer.Ordinal);
foreach (var name in new[] { "Microsoft.Extensions.DependencyInjection.Abstractions",
    "Microsoft.Extensions.Logging.Abstractions", "SharpLink.Abstractions", "SharpLink.Runtime", "SharpLink.Sdk" })
{
    common.Add(name, AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(commonDirectory, name + ".dll")));
}

var (a, b) = (cohort & 1) == 0
    ? (Probe.Load("base", basePath, common, wireDirectory), Probe.Load("other", otherPath, common, wireDirectory))
    : Probe.LoadReverse(basePath, otherPath, common, wireDirectory);
using var aOwner = a.Owner;
using var bOwner = b.Owner;
if (ReferenceEquals(a.Alc, b.Alc) || a.Identity[0] != b.Identity[0] ||
    !a.Identity.Skip(2).SequenceEqual(b.Identity.Skip(2)) ||
    (phase is "aa" or "sensitivity") && a.Identity[1] != b.Identity[1] ||
    phase == "check" && a.Identity[1] == b.Identity[1])
    throw new InvalidOperationException("Loading, generated identity, or wire parity control failed.");
Console.WriteLine(JsonSerializer.Serialize(new
{
    kind = "identity", phase, cohort, baseIdentity = a.Identity, comparisonIdentity = b.Identity,
    runtime = RuntimeInformation.FrameworkDescription, gc = GCSettings.LatencyMode.ToString(),
    frequency = Stopwatch.Frequency, host = identityBefore
}));
if (phase == "check")
{
    Finish();
    return;
}

GC.Collect(2, GCCollectionMode.Forced, blocking: true);
GC.WaitForPendingFinalizers();
GC.Collect(2, GCCollectionMode.Forced, blocking: true);
var names = new[] { "empty", "managed8", "managed128-segmented" };
var chunks = new[] { 32768, 1024, 64 };
var n = phase == "sensitivity" ? 1 : names.Length;
var pairs = phase == "sensitivity" ? 4 : 8;
for (var cell = 0; cell < n; cell++)
{
    var order = (cohort & 2) == 0 ? new[] { a, b } : new[] { b, a };
    foreach (var p in order)
    {
        var warm = p.Run(cell, 4000, chunks[cell], false);
        Console.WriteLine(JsonSerializer.Serialize(new { kind = "warm", phase, cohort, cell = names[cell], p.Slot,
            warm.WallTicks, warm.ThreadCpuNs, warm.Ops, warm.Checksum, warm.Gen0 }));
    }
}
const int sliceMs = 20;
var minimum = Stopwatch.Frequency * 3 / 2;
var maximum = Stopwatch.Frequency * 3;
var slices = new List<Slice>(512);
for (var pair = 0; pair < pairs; pair++)
{
    for (var pos = 0; pos < n; pos++)
    {
        var cell = (pos + pair + cohort) % n;
        slices.Clear();
        long left = 0, right = 0;
        for (var round = 0; left < minimum || right < minimum; round++)
        {
            if (round == 128)
                throw new InvalidOperationException("Aggregate window missed its frozen time range.");
            var invert = ((round + pair + cohort) & 1) != 0;
            for (var index = 0; index < 4; index++)
            {
                var isOther = ((index is 1 or 2) != invert);
                var probe = isOther ? b : a;
                var row = probe.Run(cell, sliceMs, chunks[cell], phase == "sensitivity" && isOther);
                if (row.Ops <= 0 || row.WallTicks <= 0 || row.ThreadCpuNs <= 0)
                    throw new InvalidOperationException("Invalid slice counters.");
                if (isOther)
                    right += row.WallTicks;
                else
                    left += row.WallTicks;
                slices.Add(new Slice(round, index, isOther, row.WallTicks, row.ThreadCpuNs, row.Ops, row.Checksum, row.Gen0));
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "pair", phase, cohort, pair, cell = names[cell], left, right,
            validDuration = Math.Max(left, right) <= maximum, slices
        }));
        if (Math.Max(left, right) > maximum)
            throw new InvalidOperationException("Hard aggregate duration invalidity; raw pair preserved.");
    }
}

Finish();

void Finish()
{
    var observed = HostIdentity.Read(cpu);
    if (observed != identityBefore)
        throw new InvalidOperationException("Boot, pin or clock identity changed inside cohort.");
    Console.WriteLine(JsonSerializer.Serialize(new { kind = "end", phase, cohort, host = observed }));
}

internal readonly record struct HostIdentity(
    string BootId, string Cgroup, int Core, string Affinity, long StopwatchHz, bool StopwatchHighResolution,
    long MonotonicResolutionNs, long ThreadClockResolutionNs)
{
    [DllImport("libc", EntryPoint = "sched_getcpu")]
    private static extern int CurrentCpu();
    [DllImport("libc", EntryPoint = "clock_getres")]
    private static extern int ReadClock(int clock, out Timespec resolution);

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { public long Sec; public long Ns; }

    internal static HostIdentity Read(int cpu)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            CurrentCpu() != cpu)
            throw new InvalidOperationException("Actual Linux logical CPU differs from requested pin.");
        const string prefix = "Cpus_allowed_list:";
        var mask = File.ReadLines("/proc/self/status").Single(l => l.StartsWith(prefix, StringComparison.Ordinal))
            [prefix.Length..].Trim();
        if (mask != cpu.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            !Stopwatch.IsHighResolution || Stopwatch.Frequency <= 0)
            throw new InvalidOperationException("Process isn't pinned to one requested CPU or clock is invalid.");
        return new HostIdentity(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(),
            File.ReadAllText("/proc/self/cgroup").Trim(), cpu, mask, Stopwatch.Frequency,
            Stopwatch.IsHighResolution, ReadNanoseconds(1), ReadNanoseconds(3));
    }

    private static long ReadNanoseconds(int clock)
    {
        if (ReadClock(clock, out var value) != 0)
            throw new InvalidOperationException("Missing Linux clock resolution.");
        return checked(value.Sec * 1_000_000_000 + value.Ns);
    }
}

internal sealed record Probe(string Slot, RunProbe Run, string[] Identity, IDisposable Owner, AssemblyLoadContext Alc)
{
    internal static Probe Load(string slot, string path, Dictionary<string, Assembly> common, string wire)
    {
        var alc = new Isolated(slot, common);
        var assembly = alc.LoadFromAssemblyPath(Path.GetFullPath(path));
        var type = assembly.GetType("ExactProbe", throwOnError: true)!;
        var boot = type.GetMethod("Boot", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Missing exact binding entry.");
        var (run, identity, owner) = ((RunProbe, string[], IDisposable))boot.Invoke(null, [wire])!;
        return new Probe(slot, run, identity, owner, alc);
    }

    internal static (Probe Base, Probe Other) LoadReverse(
        string left, string right, Dictionary<string, Assembly> common, string wire)
    {
        var other = Load("other", right, common, wire);
        var basis = Load("base", left, common, wire);
        return (basis, other);
    }

    private sealed class Isolated(string identity, Dictionary<string, Assembly> common) :
        AssemblyLoadContext(identity, isCollectible: false)
    {
        protected override Assembly? Load(AssemblyName requested) =>
            requested.Name is { } name && common.TryGetValue(name, out var assembly) ? assembly : null;
    }
}

internal readonly record struct Slice(int Round, int Position, bool Other, long WallTicks, long ThreadCpuNs,
    int Ops, long Checksum, int Gen0);
