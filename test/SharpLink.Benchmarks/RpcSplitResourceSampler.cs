using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SharpLink.Benchmarks;

// Separate instrumented pass only. The observer must be a third process on the same host.
// Working sets include shared pages; even a paired sum is not unique physical memory.
internal static class RpcSplitResourceSampler
{
    internal sealed record Identity(int Pid, long StartUtcTicks, Guid Session, string RuntimePatch,
        string EntrySha256, string LoadedClosureSha256, long Frequency);
    internal sealed record Binding(string Profile, Identity Client, Identity Server);
    internal readonly record struct Boundaries(long Ready, long Begin, long Logical, long ClientDrained, long ServerDrained)
    {
        public long Drain => Math.Max(ClientDrained, ServerDrained);
    }
    internal readonly record struct Pair(long Start, long ClientAt, long End, long ClientBytes, long ServerBytes);
    internal sealed record Trace(Binding Binding, long Frequency, int PeriodMs, int SettleMs, Boundaries Window,
        Pair Baseline, Pair[] Samples, Pair Drained, Pair Settled);
    internal sealed record Peaks(int Count, long ClientBytes, long ServerBytes, long PairedSumBytes,
        long FirstGapTicks, long MaxGapTicks, long TailGapTicks, long MaxReadSpanTicks);
    internal sealed record Report(int ObserverPid, Trace Raw, Binding FinalBinding, string Status, Peaks? SampledPeaks);

    // Each warmed endpoint reports its own managed payload before sampling and again AFTER settle.
    // Hash only actually loaded app-local assemblies, not dotnet.exe or arbitrary neighboring files.
    internal static Identity Identify(Guid originalSession, bool server)
    {
        using var self = Process.GetCurrentProcess();
        var entry = Assembly.GetEntryAssembly() ?? throw new InvalidOperationException("No managed entry assembly.");
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string? entryHash = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
                continue;
            var name = assembly.GetName().Name!;
            var location = assembly.Location;
            if (location.Length == 0 || !location.StartsWith(AppContext.BaseDirectory, StringComparison.Ordinal))
            {
                if (name.StartsWith("SharpLink.", StringComparison.Ordinal))
                    throw new InvalidDataException("Unpinned SharpLink assembly.");
                continue;
            }
            using var stream = File.OpenRead(location);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            stream.Position = 0;
            using var pe = new PEReader(stream);
            var md = pe.GetMetadataReader();
            var mvid = md.GetGuid(md.GetModuleDefinition().Mvid);
            if (mvid != assembly.ManifestModule.ModuleVersionId)
                throw new InvalidDataException("Loaded assembly differs from disk.");
            files.Add(name, $"{mvid:N}:{hash}");
            if (assembly == entry)
                entryHash = hash;
        }
        if (entryHash is null || entry.GetName().Name != "SharpLink.Benchmarks" ||
            !files.ContainsKey("SharpLink.Runtime") || !files.ContainsKey(server ? "SharpLink.Server" : "SharpLink.Client"))
            throw new InvalidDataException("Incomplete split Unary assembly identity.");
        var closure = string.Join("\n", files.Select(f => $"{f.Key}:{f.Value}"));
        return new(self.Id, self.StartTime.ToUniversalTime().Ticks, originalSession, Environment.Version.ToString(),
            entryHash, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(closure))), Stopwatch.Frequency);
    }

    // Ready follows physical warmup drain. Endpoints record Begin/Logical locally, then
    // report the markers once BOTH have drained. Keep both peers idle until finish().
    // The owner supplies a bounded cancellation token and bounds both handshake callbacks.
    internal static Report Observe(Binding binding, int periodMs, int settleMs, Action release,
        Task<Boundaries> drained, Func<Binding> finish, CancellationToken stop)
    {
        Validate(binding, Stopwatch.Frequency, periodMs, settleMs);
        if (Environment.ProcessId == binding.Client.Pid || Environment.ProcessId == binding.Server.Pid)
            throw new InvalidOperationException("Resource observer cannot run on a measured endpoint.");
        using var client = Process.GetProcessById(binding.Client.Pid);
        using var server = Process.GetProcessById(binding.Server.Pid);
        var pairs = new List<Pair>();
        stop.ThrowIfCancellationRequested();
        var baseline = Read();
        release();
        while (!drained.Wait(periodMs, stop))
            pairs.Add(Read());
        var immediate = Read();
        var window = drained.GetAwaiter().GetResult();
        var pause = TimeSpan.FromMilliseconds(settleMs);
        do { Task.Delay(pause, stop).GetAwaiter().GetResult(); }
        while ((pause = TimeSpan.FromMilliseconds(settleMs) - Stopwatch.GetElapsedTime(immediate.End)) > TimeSpan.Zero);
        var settled = Read();
        var end = finish();
        var raw = new Trace(binding, Stopwatch.Frequency, periodMs, settleMs, window,
            baseline, pairs.ToArray(), immediate, settled);
        var peaks = Summarize(raw, end);
        return new(Environment.ProcessId, raw, end, peaks is { Count: >= 2 } ? "DESCRIPTIVE" : "INCONCLUSIVE", peaks);

        Pair Read()
        {
            var start = Stopwatch.GetTimestamp();
            var c = Bytes(client, binding.Client);
            var middle = Stopwatch.GetTimestamp();
            var s = Bytes(server, binding.Server);
            return new(start, middle, Stopwatch.GetTimestamp(), c, s);
        }
    }

    private static long Bytes(Process process, Identity expected)
    {
        process.Refresh();
        if (process.HasExited || process.Id != expected.Pid ||
            process.StartTime.ToUniversalTime().Ticks != expected.StartUtcTicks)
            throw new InvalidDataException("Endpoint exited or process identity changed.");
        var value = process.WorkingSet64;
        if (process.HasExited || value <= 0)
            throw new InvalidDataException("Working set unavailable.");
        return value;
    }

    private static void Validate(Binding binding, long frequency, int periodMs, int settleMs)
    {
        var (profile, client, server) = binding;
        if (profile is not ("tcp-unary-idempotent-off-split" or
            "tcp-unary-idempotent-retry-deadline-typed-meter-recovered-split") ||
            periodMs <= 0 || settleMs <= 0 || frequency <= 0 ||
            client.Session == Guid.Empty || server.Session != client.Session || client.Pid == server.Pid ||
            client.RuntimePatch != server.RuntimePatch || client.EntrySha256 != server.EntrySha256)
            throw new InvalidDataException("Invalid split resource binding.");
        foreach (var side in new[] { client, server })
            if (side.Pid <= 0 || side.StartUtcTicks <= 0 || side.Frequency != frequency ||
                string.IsNullOrEmpty(side.RuntimePatch) || !IsHash(side.EntrySha256) || !IsHash(side.LoadedClosureSha256))
                throw new InvalidDataException("Missing endpoint identity.");

        static bool IsHash(string hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);
    }

    internal static Peaks? Summarize(Trace trace, Binding final)
    {
        Validate(trace.Binding, trace.Frequency, trace.PeriodMs, trace.SettleMs);
        var w = trace.Window;
        if (trace.Binding != final || w.Ready <= 0 || w.Begin >= w.Logical || w.Logical > Math.Min(w.ClientDrained, w.ServerDrained) ||
            trace.Baseline.Start < w.Ready || trace.Baseline.End > w.Begin || trace.Drained.Start < w.Drain ||
            trace.Settled.Start - trace.Drained.End < (decimal)trace.SettleMs * trace.Frequency / 1000)
            throw new InvalidDataException("Identity changed or resource phases are out of order.");

        long c = 0, s = 0, sum = 0, first = 0, gap = 0, span = 0;
        var lastC = w.Begin;
        var lastS = w.Begin;
        var count = 0;
        var previous = w.Ready;
        Check(trace.Baseline);
        foreach (var pair in trace.Samples)
        {
            Check(pair);
            // Never count a straddling pair, drain, or settle as a measured-window peak.
            if (pair.Start < w.Begin || pair.End > w.Logical)
                continue;
            if (++count == 1)
                first = pair.End - w.Begin;
            c = Math.Max(c, pair.ClientBytes);
            s = Math.Max(s, pair.ServerBytes);
            sum = Math.Max(sum, checked(pair.ClientBytes + pair.ServerBytes));
            gap = Math.Max(gap, Math.Max(pair.ClientAt - lastC, pair.End - lastS));
            span = Math.Max(span, pair.End - pair.Start);
            lastC = pair.ClientAt;
            lastS = pair.End;
        }
        Check(trace.Drained);
        Check(trace.Settled);
        if (count == 0)
            return null; // No complete pair in the logical window; never manufacture a zero.
        var tail = w.Logical - lastC;
        return new(count, c, s, sum, first, Math.Max(gap, tail), tail, span);

        void Check(Pair pair)
        {
            if (pair.Start < previous || pair.Start > pair.ClientAt || pair.ClientAt > pair.End ||
                pair.ClientBytes <= 0 || pair.ServerBytes <= 0)
                throw new InvalidDataException("Missing or unordered working set observation.");
            previous = pair.End;
        }
    }
}
