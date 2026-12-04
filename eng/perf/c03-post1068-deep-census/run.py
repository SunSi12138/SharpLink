#!/usr/bin/env python3
"""Exact synchronous allocation-scope and separate ArrayPool event diagnostics.
Never use these instrumented measurements for a performance/strict-zero decision.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

BASE = "1b9d9fe838ba38bae776023f658f135186ef8c93"
PROBE = "global::SharpLink.Abstractions.C03AllocationProbe"
RUNNER = "test/SharpLink.Benchmarks/RpcAllocationBaselineRunner.cs"
FIXTURE = "test/SharpLink.Benchmarks/RpcAllocationBaselineFixture.cs"
WORKERS = "test/SharpLink.Benchmarks/RpcAllocationBaselineWorkers.cs"
PROJECT = "test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj"
DLL = "test/SharpLink.Benchmarks/bin/Release/net10.0/SharpLink.Benchmarks.dll"
SOURCE = Path(__file__).resolve().parent

def git(directory, *args):
    return subprocess.check_output(["git", *args], cwd=directory, text=True).strip()

def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def run(directory, args, log, env=None):
    with log.open("w") as stream:
        result = subprocess.run([str(a) for a in args], cwd=directory, env=env,
                                stdout=stream, stderr=subprocess.STDOUT)
    if result.returncode:
        print(log.read_text()[-12000:], flush=True)
        raise subprocess.CalledProcessError(result.returncode, args)

def replace(c, old, new, expected=1):
    if c.count(old) != expected:
        raise RuntimeError("unexpected exact source count: " + old)
    return c.replace(old, new)

def edit(directory, path, edits):
    p = directory / path
    c = p.read_text()
    for e in edits:
        c = replace(c, *e)
    p.write_text(c)

def scope(site):
    return f"{PROBE}.Enter({PROBE}.Site.{site})"

def note(site):
    return f"{PROBE}.Note({PROBE}.Site.{site});"

def reg(expr, pending, completed):
    return f"{PROBE}.Register({expr}, {PROBE}.Site.{pending}, {PROBE}.Site.{completed})"

def wrap(statement, site, indent):
    return f"{indent}using (var probe{site} = {scope(site)})\n{indent}    {statement}"

def common(directory):
    # Same long-window parser bound and binding-drain witness on both arms.
    # The original measured RPC, strict zero predicate, handler work item,
    # meter witness and raw process GC counters are otherwise unchanged.
    edit(directory, RUNNER, [
        ("private const int WarmupPerWorker = 4096;",
         'private static readonly int WarmupPerWorker = int.Parse(Environment.GetEnvironmentVariable("C03_WARMUP") ?? "32768", System.Globalization.CultureInfo.InvariantCulture);'),
        ("perWorker is < 128 or > 8192", "perWorker is < 128 or > 32768"),
        ("per-worker 128–8192", "per-worker 128–32768"),
    ])
    edit(directory, FIXTURE, [
        ("            _serverConnection.CallCancellations.Count,",
         "            _serverConnection.CallCancellations.Count,\n            _serverConnection.NStudyBindings.Snapshot().Users,"),
        ("int ServerConnectionCalls, int ServerCancellations, long ServerSendBytes, bool ServerSendIdle)",
         "int ServerConnectionCalls, int ServerCancellations, int ServerBindingUsers, long ServerSendBytes, bool ServerSendIdle)"),
        ("ServerCancellations == 0 && ServerSendBytes == 0 && ServerSendIdle;",
         "ServerCancellations == 0 && ServerBindingUsers == 0 && ServerSendBytes == 0 && ServerSendIdle;"),
    ])

def instrument(d):
    shutil.copy2(SOURCE / "C03AllocationProbe.cs", d / "src/SharpLink.Abstractions/C03AllocationProbe.cs")
    edit(d, "src/SharpLink.Server/ServerCallCancellationState.ReadyInvocation.cs", [
        ("            ResumeReadyUnderContext();\n            return;",
         f"            {note('ReadyAlreadyComplete')}\n            ResumeReadyUnderContext();\n            return;"),
        ("        invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(\n            _readyInvocationContinuation ??= ResumeReadyUnderContext);",
         f"""        var continuation = _readyInvocationContinuation;
        if (continuation is null)
        {{
            using var miss = {scope('ReadyCachedDelegateMiss')};
            continuation = _readyInvocationContinuation = ResumeReadyUnderContext;
        }}
        using var probe = {scope('ReadyRegister')};
        invocation.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);"""),
    ])
    edit(d, "src/SharpLink.Server/ServerCallCancellationState.DetachedResponse.cs", [
        ("        response.ConfigureAwait(false).GetAwaiter().OnCompleted(",
         f"        using var probe = {scope('DetachedRegister')};\n        response.ConfigureAwait(false).GetAwaiter().OnCompleted("),
    ])
    path = "src/SharpLink.Runtime/WakeupSignal.cs"
    edit(d, path, [
        ("    private long _generation;", "    private long _generation;\n    private bool _probeTimed;"),
        ("    internal ValueTask<bool> WaitAsync()\n    {\n        _core.Reset();",
         f"    internal ValueTask<bool> WaitAsync()\n    {{\n        using var probe = {scope('WakeIdleArm')};\n        _probeTimed = false;\n        _core.Reset();"),
        ("        _core.Reset();\n        var arm = (++_generation << GenerationShift) | DeadlineBit;",
         f"        using var probe = {scope('WakeTimedArm')};\n        _probeTimed = true;\n        _core.Reset();\n        var arm = (++_generation << GenerationShift) | DeadlineBit;"),
        ("            _core.RunContinuationsAsynchronously = true;\n            _core.OnCompleted(continuation, state, token, flags);",
         "            _core.RunContinuationsAsynchronously = true;\n"
         f"            using var probe = {reg('_core.GetStatus(token) != ValueTaskSourceStatus.Pending', 'WakeContextRegisterPending', 'WakeContextRegisterCompleted')};\n"
         "            _core.OnCompleted(continuation, state, token, flags);"),
        ("        _core.RunContinuationsAsynchronously = false;\n        _core.OnCompleted(",
         f"""        _core.RunContinuationsAsynchronously = false;
        var timed = _probeTimed;
        var complete = _core.GetStatus(token) != ValueTaskSourceStatus.Pending;
        using var registration = {PROBE}.Enter(timed
            ? (complete ? {PROBE}.Site.WakeTimedRegisterCompleted : {PROBE}.Site.WakeTimedRegisterPending)
            : (complete ? {PROBE}.Site.WakeIdleRegisterCompleted : {PROBE}.Site.WakeIdleRegisterPending));
        _core.OnCompleted("""),
        ("            _core.SetResult(true);\n            return;",
         wrap("_core.SetResult(true);", "WakeSignalPublish", "            ") + "\n            return;"),
        ("                _core.SetResult(true);\n                return;",
         wrap("_core.SetResult(true);", "WakeLatchedPublish", "                ") + "\n                return;"),
        ("        _core.SetResult(false);", wrap("_core.SetResult(false);", "WakeDeadlinePublish", "        ")),
    ])
    edit(d, "src/SharpLink.Runtime/RpcSession.PumpOwnership.cs", [
        ("            pump = new SendPump(\n                Output,", "            pump = new SendPump(\n                Role,\n                Output,"),
    ])
    path = "src/SharpLink.Runtime/RpcSession.SendPump.cs"
    edit(d, path, [
        ("        private readonly PipeWriter _output;", "        private readonly PipeWriter _output;\n        private readonly RpcSessionRole _probeRole;"),
        ("        public SendPump(\n            PipeWriter output,", "        public SendPump(\n            RpcSessionRole probeRole,\n            PipeWriter output,"),
        ("            _output = output;", "            _output = output;\n            _probeRole = probeRole;"),
        ("            var destination = _output.GetSpan(length);",
         f"""            Span<byte> destination;
            using (var probe = {PROBE}.Enter(_probeRole == RpcSessionRole.Client
                ? {PROBE}.Site.SendClientGetSpan : {PROBE}.Site.SendServerGetSpan))
                destination = _output.GetSpan(length);"""),
        ("            _output.Advance(offset);",
         f"""            using (var probe = {PROBE}.Enter(_probeRole == RpcSessionRole.Client
                ? {PROBE}.Site.SendClientAdvance : {PROBE}.Site.SendServerAdvance))
                _output.Advance(offset);"""),
        ("            var flush = _output.FlushAsync(_sessionCancellation);",
         f"""            ValueTask<FlushResult> flush;
            using (var probe = {PROBE}.Enter(_probeRole == RpcSessionRole.Client
                ? {PROBE}.Site.SendClientFlushStart : {PROBE}.Site.SendServerFlushStart))
                flush = _output.FlushAsync(_sessionCancellation);"""),
    ])
    edit(d, "src/SharpLink.Runtime/Transport/TransportConnection.cs", [
        ("            inner.AdvanceTo(consumed, examined);",
         wrap("inner.AdvanceTo(consumed, examined);", "ReadAdvance", "            ")),
        ("            read = inner.ReadAsync(cancellationToken);",
         wrap("read = inner.ReadAsync(cancellationToken);", "ReadStart", "            ")),
        ("        return read.IsCompletedSuccessfully\n            ? read\n            : AwaitReadAsync(read);",
         f"""        if (read.IsCompletedSuccessfully)
            return read;
        using var probeReadAwaitStart = {scope('ReadAwaitStart')};
        return AwaitReadAsync(read);"""),
    ])
    edit(d, "src/SharpLink.Runtime/BufferWriterPool.cs", [
        ("    private IRpcByteBufferWriter RentCore(int maxWrittenBytes)\n    {",
         f"    private IRpcByteBufferWriter RentCore(int maxWrittenBytes)\n    {{\n        using var probe = {scope('PacketWriterRent')};"),
        ("    public void Return(IRpcByteBufferWriter writer)\n    {",
         f"    public void Return(IRpcByteBufferWriter writer)\n    {{\n        using var probe = {scope('PacketWriterReturn')};"),
    ])
    edit(d, "src/SharpLink.Client/RpcRequestOperation.cs", [
        ("        => _core.OnCompleted(continuation, state, token, flags);",
         f"""    {{
        using var probe = {reg('_core.GetStatus(token) != ValueTaskSourceStatus.Pending', 'ClientRegisterPending', 'ClientRegisterCompleted')};
        _core.OnCompleted(continuation, state, token, flags);
    }}"""),
        ("        if (exception is null)\n            _core.SetResult(response!);",
         f"        using var probe = {scope('ClientPublish')};\n        if (exception is null)\n            _core.SetResult(response!);"),
    ])
    # These are generated-source text edits in the isolated worktree only.
    # The real builder and actual source registration flags remain untouched.
    edit(d, "src/SharpLink.Generator/RpcGenerator.StubUnaryResultEmitter.cs", [
        ("                            return new Owner();",
         f"                            using var probe = {scope('GeneratedOwnerMiss')};\n                            return new Owner();"),
        ("                                    _builder.AwaitUnsafeOnCompleted(ref awaiter, ref self);",
         f"                                    using var probe = {scope('GeneratedNeutralBuilderRegister')};\n                                    _builder.AwaitUnsafeOnCompleted(ref awaiter, ref self);"),
        ("                                    awaiter.UnsafeOnCompleted(_resumeFallback ??= ResumeFallback);",
         f"                                    using var probe = {scope('GeneratedFallbackRegister')};\n                                    awaiter.UnsafeOnCompleted(_resumeFallback ??= ResumeFallback);"),
        ("                                if (failure is null)\n                                    _completion.SetResult(true);",
         f"                                using var probe = {scope('GeneratedOutputPublish')};\n                                if (failure is null)\n                                    _completion.SetResult(true);"),
        ("                                _completion.OnCompleted(continuation, state, token, flags);",
         f"                                using var probeContext = {scope('GeneratedContextRegister')};\n"
         "                                _completion.OnCompleted(continuation, state, token, flags);"),
        ("                            _ = _completion.GetStatus(token); // validate the original version",
         "                            var observedStatus = _completion.GetStatus(token); // validate the original version\n"
         f"                            using var probeOutput = {reg('observedStatus != global::System.Threading.Tasks.Sources.ValueTaskSourceStatus.Pending', 'GeneratedOutputRegisterPending', 'GeneratedOutputRegisterCompleted')};"),
        ("                            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);",
         wrap("ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);", "GeneratedOutputQueue", "                            ")),
    ])
    edit(d, WORKERS, [
        ("        internal void Release(bool continueWorking)\n        {",
         f"        internal void Release(bool continueWorking)\n        {{\n            using var probe = {scope('HarnessSignalRelease')};"),
        ("            ValueTaskSourceOnCompletedFlags flags)\n        {\n            lock (_gate)",
         f"            ValueTaskSourceOnCompletedFlags flags)\n        {{\n            using var probe = {scope('HarnessSignalRegister')};\n            lock (_gate)"),
    ])
    edit(d, FIXTURE, [
        ("    internal DrainState WaitUntilDrained()\n    {",
         f"    internal DrainState WaitUntilDrained()\n    {{\n        using var probe = {scope('HarnessDrain')};"),
        ("                _core.OnCompleted(continuation, state, token, flags);",
         f"                using var probe = {scope('HandlerRegister')};\n                _core.OnCompleted(continuation, state, token, flags);"),
        ("                _core.SetResult(_value);",
         wrap("_core.SetResult(_value);", "HandlerPublish", "                ")),
    ])
    edit(d, RUNNER, [
        ("            var profile = options.Profile;",
         f"""            var mode = Environment.GetEnvironmentVariable("C03_PROBE_MODE") ?? "off";
            if (mode is not ("off" or "scoped" or "array-events"))
                throw new InvalidOperationException("Unknown probe mode.");
            report.ProbeMode = mode;
            report.ProbeCalibration = {PROBE}.InitializeAndCalibrate(mode != "off");
            using var arrayEvents = mode == "array-events" ? new {PROBE}.ArrayListener() : null;
            if (arrayEvents is not null)
                report.ArrayCalibration = {PROBE}.CalibrateArrayEvents();
            var profile = options.Profile;"""),
        ("        var start = GC.GetTotalAllocatedBytes(precise: true);",
         f"        var start = GC.GetTotalAllocatedBytes(precise: true);\n        var probeWindow = {PROBE}.BeginWindow();"),
        ("        var drained = GC.GetTotalAllocatedBytes(precise: true);",
         f"""        var openScopes = {PROBE}.CloseWindow(probeWindow);
        var drained = GC.GetTotalAllocatedBytes(precise: true);
        var probe = {PROBE}.Snapshot(probeWindow, openScopes);"""),
        ("start, logical, drained, result.Error?.ToString(), meterReceipt, meterValid,",
         "start, logical, drained, probe, result.Error?.ToString(), meterReceipt, meterValid,"),
        ("long DrainedAllocatedBytes, string? WorkerError, RpcMeterReceipt MeterReceipt,",
         f"long DrainedAllocatedBytes, {PROBE}.Window Probe, string? WorkerError, RpcMeterReceipt MeterReceipt,"),
        ("        public string Profile => options.Profile;",
         f"""        public string Profile => options.Profile;
        public string ProbeMode {{ get; set; }} = "not-started";
        public {PROBE}.Window? ProbeCalibration {{ get; set; }}
        public {PROBE}.Window? ArrayCalibration {{ get; set; }}"""),
    ])

def deep(d):
    # All edits apply only to the detached diagnostic worktree. Preserve the
    # actual locks, nonblocking donor scan, call-state lifetime and awaiters.
    edit(d, "src/SharpLink.Server/ServerCallCancellationState.cs", [
        ("        var state = TakeRetained() ?? new ServerCallCancellationState();",
         f"""        using var rentProbe = {scope('CallStateRent')};
        var state = TakeRetained();
        if (state is null)
        {{
            using var newProbe = {scope('CallStateNew')};
            state = new ServerCallCancellationState();
        }}"""),
        ("    private void ReturnCore()\n    {",
         f"    private void ReturnCore()\n    {{\n        using var returnProbe = {scope('CallStateReturnCore')};"),
        ("    private void ClearOwnedResources()\n    {",
         f"    private void ClearOwnedResources()\n    {{\n        using var clearProbe = {scope('CallStateClearResources')};"),
        ("            if (local.Count != 0)\n                return local.PopUnderGate();",
         f"""            if (local.Count != 0)
            {{
                {note('CallStateLocalHit')}
                return local.PopUnderGate();
            }}"""),
        ("        // Observe every other stripe at most once.",
         "        var sawBusyDonor = false;\n        var sawRacedEmpty = false;\n        // Observe every other stripe at most once."),
        ("            if (Volatile.Read(ref donor.Count) == 0 || !donor.Gate.TryEnter())\n                continue;",
         f"""            if (Volatile.Read(ref donor.Count) == 0)
                continue;
            if (!donor.Gate.TryEnter())
            {{
                sawBusyDonor = true;
                {note('CallStateDonorBusy')}
                continue;
            }}"""),
        ("                if (donor.Count != 0)\n                    return donor.PopUnderGate();",
         f"""                if (donor.Count != 0)
                {{
                    {note('CallStateDonorHit')}
                    return donor.PopUnderGate();
                }}
                sawRacedEmpty = true;
                {note('CallStateDonorRacedEmpty')}"""),
        ("        return null;\n    }\n\n    private static void Retain(ServerCallCancellationState state)",
         f"""        if (sawBusyDonor)
            {note('CallStateMissBusy')}
        else if (sawRacedEmpty)
            {note('CallStateMissRacedEmpty')}
        else
            {note('CallStateMissObservedEmpty')}
        return null;
    }}

    private static void Retain(ServerCallCancellationState state)"""),
        ("    private static void Retain(ServerCallCancellationState state)\n    {",
         f"    private static void Retain(ServerCallCancellationState state)\n    {{\n        using var retainProbe = {scope('CallStateRetain')};"),
        ("                local.PushUnderGate(state);\n                return;",
         f"                {note('CallStateRetainLocal')}\n                local.PushUnderGate(state);\n                return;"),
        ("        // Each stripe caps independently:",
         "        var sawBusySpare = false;\n        // Each stripe caps independently:"),
        ("            if (Volatile.Read(ref spare.Count) >= ShardCapacity || !spare.Gate.TryEnter())\n                continue;",
         """            if (Volatile.Read(ref spare.Count) >= ShardCapacity)
                continue;
            if (!spare.Gate.TryEnter())
            {
                sawBusySpare = true;
                continue;
            }"""),
        ("                    spare.PushUnderGate(state);\n                    return;",
         f"                    {note('CallStateRetainDonor')}\n                    spare.PushUnderGate(state);\n                    return;"),
        ("    }\n\n    private sealed class RetainedShard",
         f"""        if (sawBusySpare)
            {note('CallStateRetainBusy')}
        else
            {note('CallStateRetainNoSpace')}
    }}

    private sealed class RetainedShard"""),
        ("            var items = _items ??= new ServerCallCancellationState?[ShardCapacity];",
         f"""            var items = _items;
            if (items is null)
            {{
                using var shardProbe = {scope('CallStateShardArray')};
                items = _items = new ServerCallCancellationState?[ShardCapacity];
            }}"""),
    ])
    edit(d, "src/SharpLink.Server/ServerCallCancellationState.ReadyInvocation.cs", [
        (f"            using var miss = {scope('ReadyCachedDelegateMiss')};",
         f"""            if (Volatile.Read(ref _leaseGeneration) == 1)
                {note('ReadyDelegateFirstLease')}
            else
                {note('ReadyDelegateLaterLease')}
            using var miss = {scope('ReadyCachedDelegateMiss')};"""),
        ("    private void ResumeReadyInvocation()\n    {",
         f"    private void ResumeReadyInvocation()\n    {{\n        using var resumeProbe = {scope('ReadyResume')};"),
        ("        _detachedResponse = server.CompleteReadyPayloadResponse(",
         f"        using (var startProbe = {scope('ReadyResponseStart')})\n            _detachedResponse = server.CompleteReadyPayloadResponse("),
    ])
    edit(d, "src/SharpLink.Server/ServerCallCancellationState.DetachedResponse.cs", [
        ("    private void ConsumeDetachedResponse()\n    {",
         f"    private void ConsumeDetachedResponse()\n    {{\n        using var consumeProbe = {scope('DetachedConsume')};"),
    ])
    edit(d, "src/SharpLink.Runtime/BufferWriterPool.cs", [
        ("        if (!pool.TryDequeue(out var writer))\n            writer = PooledByteBufferWriter.CreateInactive();",
         f"""        if (!pool.TryDequeue(out var writer))
        {{
            using var newWriterProbe = {scope('PacketWriterNew')};
            writer = PooledByteBufferWriter.CreateInactive();
        }}"""),
        ("        writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);",
         wrap("writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);", "PacketWriterActivate", "        ")),
        ("        pool.Enqueue(pooledWriter);",
         wrap("pool.Enqueue(pooledWriter);", "PacketWriterEnqueue", "        ")),
    ])

    # Forced schedules use the actual WakeupSignal registration and queue path,
    # not a hand-copied ValueTask source. The hook is null during every RPC run.
    edit(d, "src/SharpLink.Runtime/SharpLink.Runtime.csproj", [
        ('      <InternalsVisibleTo Include="SharpLink.UnitTests" />',
         '      <InternalsVisibleTo Include="SharpLink.UnitTests" />\n      <InternalsVisibleTo Include="SharpLink.Benchmarks" />'),
    ])
    edit(d, "src/SharpLink.Runtime/WakeupSignal.cs", [
        ("    private bool _probeTimed;",
         "    private bool _probeTimed;\n    private Action? _probeAfterStatus;"),
        ("        var complete = _core.GetStatus(token) != ValueTaskSourceStatus.Pending;",
         "        var complete = _core.GetStatus(token) != ValueTaskSourceStatus.Pending;\n        _probeAfterStatus?.Invoke();"),
        ("    private sealed class DeadlineArm",
         f"""    // Diagnostic calibration only: early registration, already-complete
    // registration, and completion forced between the observation and Core call.
    internal static {PROBE}.Window[] CalibrateActualRegistration()
    {{
        using var done = new SemaphoreSlim(0, 1);
        var wake = new WakeupSignal();
        Action<object?> callback = static state => ((SemaphoreSlim)state!).Release();
        var results = new {PROBE}.Window[3];
        for (var schedule = 0; schedule < results.Length; schedule++)
        {{
            wake._probeAfterStatus = schedule == 2 ? wake.Signal : null;
            for (var i = 0; i < 8; i++)
                Once(schedule);
            var window = {PROBE}.BeginWindow();
            for (var i = 0; i < 64; i++)
                Once(schedule);
            var open = {PROBE}.CloseWindow(window);
            results[schedule] = {PROBE}.Snapshot(window, open);
        }}
        wake._probeAfterStatus = null;
        return results;

        void Once(int schedule)
        {{
            var wait = wake.WaitAsync();
            if (schedule == 1)
                wake.Signal();
            ((IValueTaskSource<bool>)wake).OnCompleted(
                callback, done, wake._core.Version, ValueTaskSourceOnCompletedFlags.None);
            if (schedule == 0)
                wake.Signal();
            if (!done.Wait(TimeSpan.FromSeconds(5)) || !wait.GetAwaiter().GetResult())
                throw new InvalidOperationException("Actual WakeupSignal calibration failed.");
        }}
    }}

    private sealed class DeadlineArm"""),
    ])
    edit(d, RUNNER, [
        (f'            report.ProbeCalibration = {PROBE}.InitializeAndCalibrate(mode != "off");',
         f"""            report.ProbeCalibration = {PROBE}.InitializeAndCalibrate(mode != "off");
            if (mode == "scoped")
                report.WakeCalibration = global::SharpLink.Runtime.WakeupSignal.CalibrateActualRegistration();"""),
        (f"        public {PROBE}.Window? ProbeCalibration {{ get; set; }}",
         f"        public {PROBE}.Window? ProbeCalibration {{ get; set; }}\n        public {PROBE}.Window[]? WakeCalibration {{ get; set; }}"),
    ])


def wake_receipt(raw):
    rows = raw.get("wakeCalibration")
    if not rows or len(rows) != 3:
        raise RuntimeError("missing actual WakeupSignal schedule calibration")
    receipt = []
    for index, schedule in enumerate(("early", "late", "crossing")):
        window = rows[index]
        site = "WakeIdleRegisterCompleted" if schedule == "late" else "WakeIdleRegisterPending"
        row = next(r for r in window["sites"] if r["site"] == site)
        item = {"schedule": schedule, "site": site, "calls": row["calls"],
                "bytes": row["exclusiveBytes"], "allocatingScopes": row["allocatingScopes"],
                "exactly32ByteScopes": row["exactly32ByteScopes"],
                "openScopesAtClose": window["openScopesAtClose"]}
        receipt.append(item)
        if row["calls"] != 64 or window["openScopesAtClose"] != 0:
            raise RuntimeError("unexpected actual WakeupSignal calibration coverage")
        if schedule == "early" and row["exclusiveBytes"] != 0:
            raise RuntimeError("early actual WakeupSignal registration allocated")
        if schedule != "early" and (row["allocatingScopes"] != 64 or row["exactly32ByteScopes"] < 60):
            raise RuntimeError("actual WakeupSignal late/crossing signature not reproduced")
    return receipt


def pool_receipt(sites):
    m = {r["site"]: r["calls"] for r in sites}
    n = lambda key: m.get(key, 0)
    hits = n("CallStateLocalHit") + n("CallStateDonorHit")
    misses = sum(n("CallStateMiss" + k) for k in ("Busy", "RacedEmpty", "ObservedEmpty"))
    retained = n("CallStateRetainLocal") + n("CallStateRetainDonor")
    dropped = n("CallStateRetainBusy") + n("CallStateRetainNoSpace")
    return {
        "rents": n("CallStateRent"), "hits": hits, "misses": misses,
        "newStates": n("CallStateNew"), "retentionAttempts": n("CallStateRetain"),
        "retained": retained, "dropped": dropped,
        "delegateMisses": n("ReadyCachedDelegateMiss"),
        "firstLeaseDelegateMisses": n("ReadyDelegateFirstLease"),
        "laterLeaseDelegateMisses": n("ReadyDelegateLaterLease"),
        "accounting": "CONSISTENT" if
            (n("CallStateRent") == hits + misses and misses == n("CallStateNew") and
             n("CallStateRetain") == retained + dropped and
             n("ReadyCachedDelegateMiss") == n("ReadyDelegateFirstLease") + n("ReadyDelegateLaterLease"))
            else "INCONCLUSIVE_BOUNDARY_OR_COUNTER_MISMATCH"
    }

def summarize(raw, expected_mode, profile, concurrency):
    if raw["receipt"] != "PASS" or raw["error"] is not None or raw["meterMode"] != "off":
        raise RuntimeError("M01 receipt invalid")
    if raw["profile"] != profile or raw["concurrency"] != concurrency or raw["traceOnly"]:
        raise RuntimeError("profile mismatch")
    if expected_mode != "unmodified" and raw["probeMode"] != expected_mode:
        raise RuntimeError("probe mode mismatch")
    samples = raw["samples"]
    if len(samples) != 24 or any(not s["valid"] or not s["meterValid"] for s in samples):
        raise RuntimeError("missing or invalid RPC/control windows")
    if expected_mode != "unmodified":
        calibration = {s["site"]: s for s in raw["probeCalibration"]["sites"]}
        if calibration["CalibrateParent"]["exclusiveBytes"] <= 0 or calibration["CalibrateChild"]["exclusiveBytes"] <= 0:
            raise RuntimeError("missing allocation calibration")
        late = calibration["CalibrateLate"]
        if late["calls"] != 64 or late["exactly32ByteScopes"] == 0:
            raise RuntimeError("late-registration 32 B signature was not observed")
        if expected_mode == "array-events":
            arr = {s["site"]: s for s in raw["arrayCalibration"]["sites"]}
            if arr["ArrayPoolOutside"]["array4096Events"] != 1:
                raise RuntimeError("ArrayPool event calibration failed")
    output = []
    for s in samples:
        if s["initial"]["serverBindingUsers"] or s["final"]["serverBindingUsers"]:
            raise RuntimeError("binding drain incomplete")
        count = s["requested"]
        h = s["handlerCounts"]
        rpc = s["kind"] == "rpc"
        pending = count if rpc and profile == "pending-timed" else 0
        if s["completed"] != count or h["calls"] != (count if rpc else 0) or any(h[k] != pending for k in ("registered", "published", "consumed")):
            raise RuntimeError("true suspension / completed count mismatch")
        total = s["totalBytes"]
        row = {"kind": s["kind"], "requested": count, "totalBytes": total,
               "bytesPerOperation": total / count, "logicalBytes": s["logicalBytes"], "tailBytes": s["tailBytes"]}
        if expected_mode in ("scoped", "array-events"):
            sites = s["probe"]["sites"]
            if len({r["site"] for r in sites}) != len(sites):
                raise RuntimeError("duplicate site row")
            for r in sites:
                exact = r["exactly32ByteScopes"] * 32 + r["exactly64ByteScopes"] * 64 + r["exactly4120ByteScopes"] * 4120 + r["otherExclusiveBytes"]
                positive = r["exactly32ByteScopes"] + r["exactly64ByteScopes"] + r["exactly4120ByteScopes"] + r["otherAllocatingScopes"]
                if exact != r["exclusiveBytes"] or positive != r["allocatingScopes"] or positive > r["calls"] or r["inclusiveBytes"] < exact:
                    raise RuntimeError("inconsistent scope counters")
            accounted = sum(r["exclusiveBytes"] for r in sites)
            row.update({"scopedExclusiveBytes": accounted, "unscopedRemainderBytes": total - accounted,
                        "openScopesAtClose": s["probe"]["openScopesAtClose"],
                        "accountingStatus": "CONSISTENT" if 0 <= accounted <= total else "INCONCLUSIVE_COUNTER_BOUNDARY",
                        "sites": [r for r in sites if r["calls"] or r["arrayAllocatedEvents"]]})
            row["poolReceipt"] = pool_receipt(sites)
        output.append(row)
    return {"mode": expected_mode, "profile": profile, "concurrency": concurrency,
            "strictZeroRaw": raw["strictZero"], "windows": output,
            "wakeCalibration": wake_receipt(raw) if expected_mode == "scoped" else None,
            "note": "Exact dynamic-extent bytes in this instrumented run, not exact allocation type census or transferable site shares. No subtraction of harness or event overhead."}

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--profile", required=True, choices=("pending-c8", "pending-c1", "sync-c8"))
    a = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("requires clean evidence branch on exact merged #1068 dev")
    if git(root, "diff", "--name-only", BASE, head, "--", "src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json"):
        raise RuntimeError("evidence branch changed shipping inputs")
    out = a.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1", C03_WARMUP="32768")
    report = {"baseline": BASE, "evidenceHead": head, "status": "INCOMPLETE", "builds": {}, "runs": []}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    topology = {}
    for cpu in allowed:
        t = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        row = {n: (t / n).read_text().strip() for n in ("physical_package_id", "core_id", "thread_siblings_list") if (t / n).exists()}
        topology[str(cpu)] = row
        if "physical_package_id" in row and "core_id" in row:
            cores.setdefault((row["physical_package_id"], row["core_id"]), cpu)
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    os.sched_setaffinity(0, chosen)
    report["affinity"] = sorted(os.sched_getaffinity(0))
    report["topology"] = topology
    report["distinctPhysicalCores"] = len(cores)
    run(root, ["dotnet", "--info"], out / "dotnet-info.txt", env)
    run(root, ["lscpu"], out / "cpu.txt", env)
    save()
    with tempfile.TemporaryDirectory(prefix="c03-residual-") as tmp:
        dirs = {label: Path(tmp) / label for label in ("unmodified", "instrumented")}
        try:
            for label, directory in dirs.items():
                subprocess.run(["git", "worktree", "add", "--detach", str(directory), BASE], cwd=root, check=True)
                common(directory)
                if label == "instrumented":
                    instrument(directory)
                    deep(directory)
                patch = out / f"{label}.diff"
                patch.write_text(git(directory, "diff") + "\n")
                if label == "instrumented":
                    shutil.copy2(directory / "src/SharpLink.Abstractions/C03AllocationProbe.cs", out / "C03AllocationProbe.cs")
                run(directory, ["dotnet", "build", PROJECT, "-c", "Release", "-m:1", "/nodeReuse:false"], out / f"{label}-build.log", env)
                report["builds"][label] = {"patchSha256": digest(patch), "binaries": {f.name: digest(f) for f in (directory / DLL).parent.glob("SharpLink*.dll")}}
                save()
            # Fixed order, fresh process each time. Long-window c8 gives rare
            # events time to accumulate; c1 and sync c8 are independent controls.
            # Array events have their own perturbing listener; never mix bytes.
            profile, concurrency = {"pending-c8": ("pending-timed", 8),
                                    "pending-c1": ("pending-timed", 1),
                                    "sync-c8": ("sync-timed", 8)}[a.profile]
            for profile, concurrency in ((profile, concurrency),):
                for mode in ("unmodified", "off", "scoped", "array-events"):
                    directory = dirs["unmodified" if mode == "unmodified" else "instrumented"]
                    name = f"{profile}-c{concurrency}-{mode}"
                    raw = out / (name + ".json")
                    run(directory, ["dotnet", DLL, "--rpc-allocation-baseline", "--profile", profile,
                                    "--concurrency", str(concurrency), "--per-worker", "32768",
                                    "--repeats", "4", "--meter", "off", "--output", raw],
                        out / (name + ".log"), dict(env, C03_PROBE_MODE=mode))
                    data = json.loads(raw.read_text())
                    if data["warmupOperationsPerWorker"] != 32768:
                        raise RuntimeError("warmup provenance mismatch")
                    result = summarize(data, mode, profile, concurrency)
                    result["warmupOperationsPerWorker"] = 32768
                    result["rawSha256"] = digest(raw)
                    report["runs"].append(result)
                    save()
                    rpc = [s for s in result["windows"] if s["kind"] == "rpc"]
                    print(name, "RPC windows", [{"requested": s["requested"], "totalBytes": s["totalBytes"], "scopedExclusiveBytes": s.get("scopedExclusiveBytes"), "unscopedRemainderBytes": s.get("unscopedRemainderBytes"), "openScopesAtClose": s.get("openScopesAtClose")} for s in rpc], flush=True)
                    if mode in ("scoped", "array-events"):
                        if mode == "scoped":
                            print(name, "actual wake calibration", json.dumps(result["wakeCalibration"]), flush=True)
                        for index, w in enumerate(rpc):
                            focused = {r["site"]: {"calls": r["calls"], "bytes": r["exclusiveBytes"],
                                                   "positive": r["allocatingScopes"], "b32": r["exactly32ByteScopes"]}
                                       for r in w["sites"] if r["exclusiveBytes"] or
                                       r["site"].startswith(("CallState", "ReadyDelegate", "WakeIdleRegister", "PacketWriter"))}
                            print(name, "window detail", json.dumps({"index": index,
                                  "requested": w["requested"], "raw": w["totalBytes"],
                                  "logical": w["logicalBytes"], "tail": w["tailBytes"],
                                  "unassigned": w["unscopedRemainderBytes"], "pool": w["poolReceipt"],
                                  "sites": focused}), flush=True)
                        totals = {}
                        for window in rpc:
                            for site in window["sites"]:
                                target = totals.setdefault(site["site"], {k: 0 for k in site if k != "site"})
                                for key in target:
                                    target[key] += site[key]
                        print(name, "site totals", json.dumps(totals), flush=True)
            # Additional uninstrumented fresh-process warmup controls, fixed in advance.
            # Preserve every size/repeat and raw strict-zero outcome; never subtract controls.
            if a.profile == "pending-c8":
                for warmup in (4096, 131072):
                    directory = dirs["unmodified"]
                    name = f"pending-timed-c8-unmodified-warmup-{warmup}"
                    raw = out / (name + ".json")
                    run(directory, ["dotnet", DLL, "--rpc-allocation-baseline", "--profile", profile,
                                    "--concurrency", str(concurrency), "--per-worker", "32768",
                                    "--repeats", "4", "--meter", "off", "--output", raw],
                        out / (name + ".log"), dict(env, C03_PROBE_MODE="unmodified", C03_WARMUP=str(warmup)))
                    data = json.loads(raw.read_text())
                    if data["warmupOperationsPerWorker"] != warmup:
                        raise RuntimeError("warmup provenance mismatch")
                    result = summarize(data, "unmodified", profile, concurrency)
                    result["warmupOperationsPerWorker"] = warmup
                    result["rawSha256"] = digest(raw)
                    report["runs"].append(result)
                    save()
                    print(name, "RPC windows", [s for s in result["windows"] if s["kind"] == "rpc"], flush=True)
            report["status"] = "DIAGNOSTIC_COMPLETE_REVIEW_REQUIRED"
            save()
        finally:
            for directory in dirs.values():
                if directory.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)

if __name__ == "__main__":
    main()
