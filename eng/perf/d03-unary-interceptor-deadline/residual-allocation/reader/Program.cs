using System.Text.Json;
using System.IO.Compression;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

if (args.Length != 3)
    throw new ArgumentException("trace.nettrace exact-receipt.json output-directory");
var output = Path.GetFullPath(args[2]);
Directory.CreateDirectory(output);
using var receipt = JsonDocument.Parse(File.ReadAllText(args[1]));
var root = receipt.RootElement;
if (root.GetProperty("status").GetString() != "VALID" ||
    !root.GetProperty("traceRequested").GetBoolean() ||
    root.GetProperty("profile").GetString() != "pending-timed" ||
    root.GetProperty("transport").GetString() != "tcp" ||
    root.GetProperty("concurrency").GetInt32() != 128)
    throw new InvalidOperationException("trace child receipt invalid");

var warm = root.GetProperty("warmups");
var raw = root.GetProperty("measurements");
var expected = new[] { warm[0], warm[1], raw[0], raw[1] };
var windows = new List<Window>();
var markers = new List<Marker>();
var groups = new Dictionary<(int Window, string Category, string Type, string ProductFrame), long>();
Window? active = null;
int? pid = null;
bool calibration = false;
var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var traceFile = Path.Combine(output, "trace.etlx");
using var log = new TraceLog(TraceLog.CreateFromEventPipeDataFile(args[0], traceFile));
using (var samples = new StreamWriter(new GZipStream(
    File.Create(Path.Combine(output, "allocation-ticks.jsonl.gz")), CompressionLevel.Fastest)))
{
    foreach (var ev in log.Events)
    {
        if (ev.ProviderName == "SharpLink-R8-ResidualAllocation" && (int)ev.ID == 1)
        {
            var marker = new Marker(ev.ProcessID, ev.TimeStampRelativeMSec,
                Convert.ToInt32(ev.PayloadValue(0)), Convert.ToInt32(ev.PayloadValue(1)),
                Convert.ToInt32(ev.PayloadValue(2)), Convert.ToInt64(ev.PayloadValue(3)));
            markers.Add(marker);
            pid ??= marker.Process;
            if (pid != marker.Process)
                throw new InvalidOperationException("multiple marker processes");
            if (marker.Stage == 0)
            {
                if (active is not null || marker.Index != windows.Count - 1 || marker.Index > 3 ||
                    marker.Operations != (marker.Index == -1 ? 1 :
                        expected[marker.Index].GetProperty("completed").GetInt32()) || marker.Bytes != 0)
                    throw new InvalidOperationException("invalid or overlapping window start");
                active = new Window(marker.Index, marker.Operations, marker);
                windows.Add(active);
            }
            else if (marker.Stage == 1)
            {
                if (active is null || active.Index != marker.Index || active.Operations != marker.Operations ||
                    marker.TimeMs < active.Start.TimeMs ||
                    (marker.Index == -1 ? marker.Bytes < 262144 :
                        marker.Bytes != expected[marker.Index].GetProperty("bytes").GetInt64()))
                    throw new InvalidOperationException("window end mismatched exact receipt");
                active.End = marker;
                active = null;
            }
            else
                throw new InvalidOperationException("invalid marker stage");
            continue;
        }

        // These windows belong to the entire RPC process, not the coordinator thread.
        if (active is null || ev.ProcessID != pid || ev is not GCAllocationTickTraceData allocation)
            continue;
        var frames = new List<string>();
        for (var frame = ev.CallStack(); frame is not null; frame = frame.Caller)
            frames.Add(frame.CodeAddress.FullMethodName ?? "<unresolved>");
        var type = allocation.TypeName ?? "";
        var category = Categorize(type, frames);
        var productFrame = frames.FirstOrDefault(f => f.Contains("SharpLink.", StringComparison.Ordinal)) ?? "";
        if (active.Index == -1 && type == "System.Byte[]" &&
            frames.Any(f => f.Contains("AllocateTraceControl", StringComparison.Ordinal)))
            calibration = true;
        active.Ticks++;
        if (frames.Count == 0) active.MissingStack++;
        if (frames.Count == 0 || frames.All(f => f == "<unresolved>")) active.UnresolvedStack++;
        var key = (active.Index, category, type, productFrame);
        groups.TryGetValue(key, out var count);
        groups[key] = count + 1;
        samples.WriteLine(JsonSerializer.Serialize(new
        {
            window = active.Index, ev.TimeStampRelativeMSec, ev.ThreadID, type, category,
            allocation.ObjectSize, allocation.AllocationAmount64, frames
        }, options));
    }
}

var complete = active is null && windows.Count == 5 && markers.Count == 10 &&
    windows.All(w => w.End is not null);
var valid = complete && calibration && log.EventsLost == 0 &&
    windows.Where(w => w.Index >= 0).All(w => w.Ticks > 0 && w.MissingStack == 0);
var ranked = groups.Select(g => new
{
    window = g.Key.Window, category = g.Key.Category, type = g.Key.Type,
    productFrame = g.Key.ProductFrame, ticks = g.Value,
    ticksPerMillionRpc = g.Key.Window >= 0 ? g.Value * 1_000_000.0 / expected[g.Key.Window].GetProperty("completed").GetInt32() : 0
}).OrderBy(g => g.window).ThenByDescending(g => g.ticks).ToArray();
var rawGroups = groups.Where(g => g.Key.Window is 2 or 3)
    .GroupBy(g => (g.Key.Category, g.Key.Type, g.Key.ProductFrame))
    .Select(g =>
    {
        var first = g.Where(x => x.Key.Window == 2).Sum(x => x.Value);
        var second = g.Where(x => x.Key.Window == 3).Sum(x => x.Value);
        return new { category = g.Key.Category, type = g.Key.Type, productFrame = g.Key.ProductFrame,
            firstTicks = first, secondTicks = second, difference = first - second };
    }).OrderByDescending(g => Math.Abs(g.difference)).ToArray();
var report = new
{
    status = valid ? "VALID_SAMPLED_DIAGNOSTIC" : "INCONCLUSIVE_TRACE",
    eventsLost = log.EventsLost, markerComplete = complete, calibration, pid, markers, windows,
    rawWindowDifferences = rawGroups,
    groups = ranked,
    note = "Allocation ticks are sampled, not exact object counts or exact bytes. Near-boundary markers outside exact byte interval. Do not subtract or use traced timing for adoption."
};
File.WriteAllText(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(report,
    new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
Console.WriteLine($"trace valid={valid}; markers={markers.Count}; calibration={calibration}; lost={log.EventsLost}");
return valid ? 0 : 2;

static string Categorize(string type, List<string> frames)
{
    // Type first: StateMachineBox names retain the state-machine identity even if
    // a distant caller is a different transport or interceptor layer.
    if (type.Contains("StateMachineBox", StringComparison.Ordinal))
    {
        if (type.Contains("PoolingAsyncValueTaskMethodBuilder", StringComparison.Ordinal))
            return "pooled-async-box";
        if (type.Contains("AsyncTaskMethodBuilder", StringComparison.Ordinal) ||
            type.Contains("AsyncValueTaskMethodBuilder", StringComparison.Ordinal) ||
            type.Contains("AsyncStateMachineBox", StringComparison.Ordinal))
            return "ordinary-async-box";
        return "other-state-machine-box";
    }
    if (type.Contains("TimerQueueTimer", StringComparison.Ordinal) ||
        type.Contains("SystemTimeProviderTimer", StringComparison.Ordinal))
        return "timer";
    if (type.Contains("ExecutionContext", StringComparison.Ordinal) ||
        type.Contains("AsyncLocal", StringComparison.Ordinal))
        return "execution-context";
    if (type.Contains("QueueUserWorkItem", StringComparison.Ordinal))
        return "threadpool-work-item";
    if (type.Contains("UnaryInterceptorDeadlineRace", StringComparison.Ordinal))
        return "deadline-owner";
    if (type.Contains("StreamPipeReader", StringComparison.Ordinal))
        return "stream-pipe-reader";
    var first = frames.FirstOrDefault(f => f.Contains("SharpLink.", StringComparison.Ordinal));
    if (first is null) return "runtime-or-unresolved";
    if (first.Contains("SharpLink.Benchmarks", StringComparison.Ordinal)) return "harness";
    if (first.Contains("SharpLink.Runtime", StringComparison.Ordinal)) return "runtime-stack";
    if (first.Contains("SharpLink.Client", StringComparison.Ordinal)) return "client-stack";
    if (first.Contains("SharpLink.Server", StringComparison.Ordinal)) return "server-stack";
    return "other-product";
}

sealed record Marker(int Process, double TimeMs, int Index, int Stage, int Operations, long Bytes);
sealed class Window(int index, int operations, Marker start)
{
    public int Index { get; } = index;
    public int Operations { get; } = operations;
    public Marker Start { get; } = start;
    public Marker? End { get; set; }
    public long Ticks { get; set; }
    public long MissingStack { get; set; }
    public long UnresolvedStack { get; set; }
}
