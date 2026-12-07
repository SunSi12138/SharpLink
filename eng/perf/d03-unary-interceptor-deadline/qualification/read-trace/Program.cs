using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

if (args.Length != 2) throw new ArgumentException("input.nettrace output.json");
var windows = new List<Window>();
var markers = new List<Marker>();
var ticks = new List<Tick>();
var active = new Dictionary<(int, int), Window>();
using var trace = new TraceLog(TraceLog.CreateFromEventPipeDataFile(args[0], args[1] + ".etlx"));
foreach (var ev in trace.Events)
{
    var key = (ev.ProcessID, ev.ThreadID);
    if (ev.ProviderName == "SharpLink-ReadAllocationDiagnostic" && (int)ev.ID == 1)
    {
        var phase = Convert.ToString(ev.PayloadValue(0))!;
        var marker = new Marker(ev.ProcessID, ev.ThreadID, ev.TimeStampRelativeMSec,
            phase, Convert.ToInt64(ev.PayloadValue(1)), Convert.ToInt64(ev.PayloadValue(2)));
        markers.Add(marker);
        if (phase.EndsWith("-start", StringComparison.Ordinal))
        {
            var w = new Window(windows.Count, marker);
            active.Add(key, w);
            windows.Add(w);
        }
        else if (phase.EndsWith("-end", StringComparison.Ordinal))
        {
            if (!active.Remove(key, out var w) || w.Start.Phase.Replace("-start", "-end") != phase)
                throw new InvalidOperationException("Unmatched read-allocation marker");
            w.End = marker;
        }
        continue;
    }
    if (active.TryGetValue(key, out var window) && ev is GCAllocationTickTraceData allocation)
    {
        var frames = new List<string>();
        for (var frame = ev.CallStack(); frame is not null; frame = frame.Caller)
            frames.Add(frame.CodeAddress.FullMethodName ?? "<unresolved>");
        ticks.Add(new Tick(window.Index, ev.TimeStampRelativeMSec, allocation.TypeName ?? "",
            allocation.ObjectSize, allocation.AllocationAmount64, frames.ToArray()));
    }
}
var reads = windows.Where(w => w.Start.Phase == "read-start").ToArray();
var controls = windows.Where(w => w.Start.Phase == "calibration-start").ToArray();
var valid = active.Count == 0 && trace.EventsLost == 0 && reads.Length == 2 &&
    windows.Count == 6 && markers.Count == 12 &&
    controls.Length == 2 && controls.All(w => w.End is { ThreadBytes: >= 262144, ProcessBytes: >= 262144 } &&
        ticks.Any(t => t.Window == w.Index && t.TypeName == "System.Byte[]" &&
            t.Frames.Any(frame => frame.Contains("AllocateTraceCalibration", StringComparison.Ordinal)))) &&
    windows.All(w => w.End is not null && w.End.ThreadBytes >= 0 && w.End.ProcessBytes >= 0);
var report = new
{
    status = !valid ? "INCONCLUSIVE_TRACE" :
        reads.Any(w => w.End is { ThreadBytes: not 0 }) ? "NONZERO_REPRODUCED_REVIEW_STACKS" :
        "NO_REPRODUCTION_NOT_ROOT_CAUSE",
    trace.EventsLost, markers, windows, ticks,
    note = "Sampling is not exact allocation attribution. Process bytes include other threads. Never subtract controls."
};
File.WriteAllText(args[1], JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"read windows={reads.Length}, markers={markers.Count}, events lost={trace.EventsLost}, valid={valid}");
return valid ? 0 : 2;

sealed record Marker(int Process, int Thread, double TimestampMs, string Phase, long ThreadBytes, long ProcessBytes);
sealed record Tick(int Window, double TimestampMs, string TypeName, long ObjectSize, long AllocationAmount, string[] Frames);
sealed class Window(int index, Marker start)
{
    public int Index { get; } = index;
    public Marker Start { get; } = start;
    public Marker? End { get; set; }
}
