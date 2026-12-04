using System.Text.Json;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

if (args.Length != 3)
    throw new ArgumentException("Usage: TraceReader input.nettrace trace-receipt.json output-directory");

var input = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[2]);
Directory.CreateDirectory(output);
using var receipt = JsonDocument.Parse(File.ReadAllText(args[1]));
var root = receipt.RootElement;
if (root.GetProperty("receipt").GetString() != "PASS" ||
    !root.GetProperty("traceOnly").GetBoolean() ||
    root.GetProperty("profile").GetString() != "pending-timed" ||
    root.GetProperty("meterMode").GetString() is not ("off" or "on") ||
    root.GetProperty("interceptorExperimentMode").GetString() is not ("interceptor" or "source-interceptor"))
    throw new InvalidOperationException("Trace-only M01 correctness receipt is not valid.");

var requestedWindows = root.GetProperty("samples").EnumerateArray().Select(s =>
{
    if (!s.GetProperty("valid").GetBoolean() ||
        !s.GetProperty("meterValid").GetBoolean() ||
        s.GetProperty("initial").GetProperty("serverBindingUsers").GetInt32() != 0 ||
        s.GetProperty("final").GetProperty("serverBindingUsers").GetInt32() != 0 ||
        s.GetProperty("completed").GetInt32() != s.GetProperty("requested").GetInt32())
        throw new InvalidOperationException("Invalid or undrained receipt window.");
    var kind = s.GetProperty("kind").GetString()!;
    var count = s.GetProperty("requested").GetInt32();
    var handler = s.GetProperty("handlerCounts");
    var expected = kind == "rpc" ? count : 0;
    if (s.GetProperty("interceptorCalls").GetInt32() != expected)
        throw new InvalidOperationException("Actual interceptor entry count mismatch.");
    if (new[] { "calls", "registered", "published", "consumed" }
        .Any(name => handler.GetProperty(name).GetInt32() != expected))
        throw new InvalidOperationException("True pending handler proof mismatch.");
    return (Kind: kind, Operations: count);
}).ToArray();
var expectedWindows = new[]
{
    (Kind: "rpc", Operations: root.GetProperty("concurrency").GetInt32() *
        root.GetProperty("warmupOperationsPerWorker").GetInt32()),
    (Kind: "harness", Operations: root.GetProperty("concurrency").GetInt32() * 128)
}.Concat(requestedWindows).ToArray();

var markers = new List<Marker>();
var windows = new List<Window>();
var ticks = new List<Tick>();
Window? active = null;
string? phase = null;
int? processId = null;

// A separate diagnostic executable; never loaded into the measured RPC process.
using var log = new TraceLog(TraceLog.CreateFromEventPipeDataFile(input, Path.Combine(output, "trace.etlx")));
foreach (var ev in log.Events)
{
    if (ev.ProviderName == "SharpLink-M01-Allocation" && (int)ev.ID == 1)
    {
        processId ??= ev.ProcessID;
        if (processId != ev.ProcessID)
            throw new InvalidOperationException("Multiple marker processes in one trace.");
        var kind = Convert.ToString(ev.PayloadValue(0))!;
        var operations = Convert.ToInt32(ev.PayloadValue(1));
        var boundary = Convert.ToString(ev.PayloadValue(2))!;
        markers.Add(new Marker(ev.ProcessID, ev.TimeStampRelativeMSec, kind, operations, boundary));
        switch (boundary)
        {
            case "start":
                if (active is not null || windows.Count >= expectedWindows.Length ||
                    expectedWindows[windows.Count] != (kind, operations))
                    throw new InvalidOperationException("Unexpected or overlapping trace start marker.");
                active = new Window(windows.Count, kind, operations, windows.Count < 2);
                windows.Add(active);
                phase = "logical";
                break;
            case "logical":
                if (active is null || phase != "logical" || active.Kind != kind || active.Operations != operations)
                    throw new InvalidOperationException("Unexpected logical boundary.");
                phase = "tail";
                break;
            case "drained":
                if (active is null || phase != "tail" || active.Kind != kind || active.Operations != operations)
                    throw new InvalidOperationException("Unexpected drain boundary.");
                active = null;
                phase = null;
                break;
            default:
                throw new InvalidOperationException($"Unknown marker {boundary}");
        }
        continue;
    }

    if (active is null || ev.ProcessID != processId || ev is not GCAllocationTickTraceData allocation)
        continue;

    var frames = new List<string>();
    for (var frame = ev.CallStack(); frame is not null; frame = frame.Caller)
        frames.Add(frame.CodeAddress.FullMethodName ?? "<unresolved>");
    var name = allocation.TypeName ?? "";
    var category = Categorize(name, frames);
    ticks.Add(new Tick(active.Index, phase!, ev.TimeStampRelativeMSec, ev.ThreadID, name,
        category, allocation.ObjectSize, allocation.AllocationAmount64, frames.ToArray()));
}

var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
var measured = ticks.Where(t => !windows[t.WindowIndex].Warmup).ToArray();
var rpc = measured.Where(t => windows[t.WindowIndex].Kind == "rpc").ToArray();
var harness = measured.Where(t => windows[t.WindowIndex].Kind == "harness").ToArray();
bool markerComplete = active is null && windows.Count == expectedWindows.Length &&
    markers.Count == 3 * expectedWindows.Length;
var rpcTicksWithoutStack = rpc.Count(t => t.Frames.Length == 0);
var warmupAllocationTicks = ticks.Count(t => windows[t.WindowIndex].Warmup && t.Frames.Length != 0);
// A zero-sampled measured interval is valid only if collection demonstrably
// worked in the same process. This is not a strict-zero allocation certificate.
bool valid = markerComplete && log.EventsLost == 0 && rpcTicksWithoutStack == 0 &&
    (rpc.Length != 0 || warmupAllocationTicks != 0);
var report = new
{
    Status = !valid ? "INCONCLUSIVE" : rpc.Length == 0
        ? "DIAGNOSTIC_VALID_NO_RPC_TICKS" : "DIAGNOSTIC_VALID_NOT_EXACT_BYTES",
    WarmupAllocationTicks = warmupAllocationTicks,
    ProcessId = processId,
    EventsLost = log.EventsLost,
    ExpectedMarkers = expectedWindows.Length * 3,
    ActualMarkers = markers.Count,
    MarkerComplete = markerComplete,
    MeasuredRpcOperations = requestedWindows.Where(w => w.Kind == "rpc").Sum(w => w.Operations),
    RpcTicks = rpc.Length,
    HarnessTicks = harness.Length,
    RpcTicksWithoutStack = rpcTicksWithoutStack,
    Categories = Summarize(rpc),
    HarnessCategories = Summarize(harness),
    Types = rpc.GroupBy(t => new { t.Category, t.TypeName }).Select(g =>
        new { g.Key.Category, g.Key.TypeName, Count = g.Count() }).OrderByDescending(g => g.Count).ToArray(),
    Windows = windows.Select(w => new
    {
        w.Index, w.Kind, w.Operations, w.Warmup,
        LogicalTicks = ticks.Count(t => t.WindowIndex == w.Index && t.Phase == "logical"),
        TailTicks = ticks.Count(t => t.WindowIndex == w.Index && t.Phase == "tail")
    }).ToArray()
};
File.WriteAllText(Path.Combine(output, "markers.json"), JsonSerializer.Serialize(markers, json));
File.WriteAllText(Path.Combine(output, "ticks.json"), JsonSerializer.Serialize(ticks, json));
File.WriteAllText(Path.Combine(output, "summary.json"), JsonSerializer.Serialize(report, json));
Console.WriteLine(JsonSerializer.Serialize(report, json));
return valid ? 0 : 2;

static object Summarize(IEnumerable<Tick> data) => data
    .GroupBy(t => new { t.Phase, t.Category })
    .Select(g => new { g.Key.Phase, g.Key.Category, Count = g.Count() })
    .OrderByDescending(g => g.Count).ToArray();

static string Categorize(string type, List<string> frames)
{
    // The allocated type is stronger evidence than a distant caller on the stack.
    // Keep the complete type + stack for inspection rather than summing sampled bytes.
    var deadlineWait = frames.Any(f =>
        f.Contains("SharpLinkTimer", StringComparison.Ordinal) &&
        (f.Contains("WaitAsync", StringComparison.Ordinal) ||
         f.Contains("WaitForUnaryInterceptorDeadlineAsync", StringComparison.Ordinal)));
    if (deadlineWait && type.Contains("CancellationTokenSource", StringComparison.Ordinal))
        return "deadline-linked-cts";
    if (deadlineWait && type.Contains("CancellationPromise", StringComparison.Ordinal))
        return "deadline-wait-proxy";
    if (type.Contains("TimerQueueTimer", StringComparison.Ordinal) ||
        type.Contains("SystemTimeProviderTimer", StringComparison.Ordinal))
    {
        if (frames.Any(f => f.Contains("UnaryInterceptorDeadlineScheduler", StringComparison.Ordinal)))
            return "shared-deadline-shard-timer";
        if (frames.Any(f => f.Contains("UnaryInterceptorDeadlineRace", StringComparison.Ordinal) ||
                            f.Contains("AwaitSystemUnaryDeadlineAsync", StringComparison.Ordinal)))
            return "per-call-deadline-timer";
    }
    if (type.Contains("UnaryInterceptorDeadlineScheduler", StringComparison.Ordinal))
        return "shared-deadline-scheduler-stock";
    if (type.Contains("UnaryInterceptorDeadlineRace", StringComparison.Ordinal))
        return "direct-deadline-rendezvous";
    if (type.Contains("AbsoluteDeadlineSignal", StringComparison.Ordinal))
        return "absolute-deadline-signal";
    if (type.Contains("ValueTaskSourceAsTask", StringComparison.Ordinal))
        return "value-task-as-task";
    if (deadlineWait && type.Contains("WhenAny", StringComparison.Ordinal))
        return "deadline-when-any";
    if (type.Contains("StateMachineBox", StringComparison.Ordinal))
    {
        if (type.Contains("UnaryInterceptorState", StringComparison.Ordinal))
        {
            if (type.Contains("InvokePooledTerminalAsync", StringComparison.Ordinal))
                return "pooled-unary-terminal";
            if (type.Contains("InvokeTerminalAsync", StringComparison.Ordinal) ||
                type.Contains("InvokeOrdinaryTerminalAsync", StringComparison.Ordinal))
                return "ordinary-unary-terminal";
        }
        if (type.Contains("RunTypedChainAsync", StringComparison.Ordinal))
            return "ordinary-typed-chain";
        if (type.Contains("RunPooledTypedChainAsync", StringComparison.Ordinal))
            return "pooled-typed-chain";
        if (type.Contains("AwaitSystemUnaryDeadlineAsync", StringComparison.Ordinal))
            return type.Contains("AsyncStateMachineBox", StringComparison.Ordinal)
                ? "ordinary-system-deadline-observer" : "pooled-system-deadline-observer";
        if (type.Contains("SharpLinkTimer", StringComparison.Ordinal) &&
            (type.Contains("WaitAsync", StringComparison.Ordinal) ||
             type.Contains("WaitForUnaryInterceptorDeadlineAsync", StringComparison.Ordinal)))
            return "deadline-wait-state-machine";
        if (type.Contains("AwaitInvocationWithinFrozenDeadlineAsync", StringComparison.Ordinal) ||
            type.Contains("AwaitTaskInvocationWithinFrozenDeadlineAsync", StringComparison.Ordinal) ||
            type.Contains("AwaitSystemUnaryDeadlineAsync", StringComparison.Ordinal))
            return "interceptor-deadline-observer-state-machine";
        if (type.Contains("InvokeUnaryWithRetryAsync", StringComparison.Ordinal))
            return "retry-loop-state-machine";
        if (type.Contains("ObserveCallAsync", StringComparison.Ordinal) ||
            type.Contains("ObservePooledUnaryAsync", StringComparison.Ordinal))
            return "observed-unary-state-machine";
        if (type.Contains("AwaitLogicalInvocationAsync", StringComparison.Ordinal) ||
            type.Contains("AwaitPooledLogicalInvocationAsync", StringComparison.Ordinal))
            return "logical-invocation-state-machine";
        if (type.Contains("DispatchRequestAsync", StringComparison.Ordinal))
            return "outer-dispatch-state-machine";
        if (type.Contains("AwaitDispatchRpcCoreAsync", StringComparison.Ordinal))
            return "inner-response-state-machine";
        if (type.Contains("__UnaryResultPool", StringComparison.Ordinal))
            return type.Contains("WorkAsync", StringComparison.Ordinal) || type.Contains("Owner", StringComparison.Ordinal) ? "persistent-unary-worker-frame" : "generated-unary-state-machine";
    }
    if (type.Contains("__UnaryResultPool", StringComparison.Ordinal) && type.Contains("Owner", StringComparison.Ordinal))
        return "generated-unary-owner";
    if (type == "System.Action" && frames.Any(f => f.Contains("__UnaryResultPool", StringComparison.Ordinal)))
        return "generated-unary-owner-delegate";
    if (type == "SharpLink.Server.ServerRequestPermit")
        return "server-request-permit";
    if (type.Contains("QueueUserWorkItemCallbackDefaultContext", StringComparison.Ordinal))
        return "queued-continuation-work-item";
    if (type.Contains("ServerCallCancellationState", StringComparison.Ordinal))
        return "call-state-object-or-retained-array";
    if (type == "System.Action" && frames.Any(f => f.Contains("ObserveDetachedResponse", StringComparison.Ordinal)))
        return "detached-cached-continuation";
    if (type.Contains("ExecutionContext", StringComparison.Ordinal))
        return "execution-context";
    if (type.Contains("AsyncLocal", StringComparison.Ordinal))
        return "async-local";

    var firstProductFrame = frames.FirstOrDefault(f => f.Contains("SharpLink.", StringComparison.Ordinal));
    if (firstProductFrame is null)
        return "unresolved-or-runtime-only";
    if (firstProductFrame.Contains("__UnaryResultPool", StringComparison.Ordinal))
        return "generated-unary-stack-other";
    if (firstProductFrame.Contains("AwaitDispatchRpcCoreAsync", StringComparison.Ordinal))
        return "inner-response-stack-other";
    if (firstProductFrame.Contains("ObserveDetachedResponse", StringComparison.Ordinal))
        return "detached-consumption-stack-other";
    if (firstProductFrame.Contains("DispatchRequestAsync", StringComparison.Ordinal))
        return "outer-dispatch-stack-other";
    if (firstProductFrame.Contains("SharpLink.Benchmarks", StringComparison.Ordinal))
        return "harness-stack";
    if (firstProductFrame.Contains("SharpLink.Client", StringComparison.Ordinal))
        return "client-stack-other";
    if (firstProductFrame.Contains("SharpLink.Runtime", StringComparison.Ordinal))
        return "runtime-stack-other";
    if (firstProductFrame.Contains("SharpLink.Server", StringComparison.Ordinal))
        return "server-stack-other";
    return "other-product-stack";
}

record Marker(int ProcessId, double TimeMs, string Kind, int Operations, string Boundary);
record Window(int Index, string Kind, int Operations, bool Warmup);
record Tick(int WindowIndex, string Phase, double TimeMs, int ThreadId, string TypeName, string Category,
    long SampledObjectSize, long SampledAllocationAmount, string[] Frames);
