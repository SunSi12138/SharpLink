#!/usr/bin/env python3
"""Frozen candidate experiment, no shipping source changes in evidence branch."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "c03-callstate-pool-contended-retry"))
import run_stability as stable
from run_paired import git, run, digest, edit_once, aa, aa_ok, ab, TIMING_BAND

BASE = "d42cd5f499b76baf0c6a026e3c46df35db21d15f"
V1_BASE = "6a955b662f396074195057318dedb075f9271d85"
FROZEN_PROTOTYPE = "09138c25659819034edfb028c57e92bf78838b2e"
FROZEN_READER_BLOB = "af2a81ea09726f5403d9198a96ecff7747a724ea"
FROZEN_READER_PATH = "eng/perf/c03-tcp-retained-read/RetainedTcpPipeReader.cs"
PREPARE_REPAIR = "dcea6065c85940dc30801e8083c460fcfeb7d051"
PREPARE_ORIGINAL_BLOB = "fb9353da55eda5daad78ed2d4446ba0bdc809804"
PREPARE_REPAIRED_BLOB = "c9c890f31612534aafcd1326ba5173b9616c1458"
TRANSPORT = Path("src/SharpLink.Runtime/Transport/TransportConnection.cs")
SOCKET = Path("src/SharpLink.Runtime/Transport/SocketTransportV2.cs")
READER = Path("src/SharpLink.Runtime/Transport/RetainedTcpPipeReader.cs")
PROBE = Path("src/SharpLink.Runtime/Transport/C03RetainedReadCensus.cs")
FOCUSED = Path("test/SharpLink.UnitTests/Runtime/RetainedTcpPipeReaderEvidenceTests.cs")
PREPARE = Path("test/SharpLink.IntegrationTests/RuntimeMultiClusterIntegrationTests.cs")
UNIT = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
INTEGRATION = "test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj"
FULL_UNIT_COUNT = 2409
EXTRA_UNIT_COUNT = 11
FULL_INTEGRATION_COUNT = 773
REPEATS = 8
TOTAL_INCREASE = 0.001
ORDERS = (("AB-A", "A"), ("AB-B", "B"), ("BA-B", "B"), ("BA-A", "A"))
READ_SITES = ("readStart", "readForward", "readFinish")
EXTRA_READ_SITES = ("workerIdle", "workerDequeue", "readAdvance")
SITES = (*READ_SITES, "subscribe", "workerIdle", "workerDequeue", "handoff", "readAdvance")
KEYS = tuple(prefix + suffix for prefix in SITES
             for suffix in ("Scopes", "Bytes", "216Scopes", "80Scopes", "32Scopes"))
PRODUCT = (TRANSPORT, SOCKET, READER)
OLD_FORWARD = """        return read.IsCompletedSuccessfully
            ? read
            : AwaitReadAsync(read);"""
NEW_FORWARD = """        if (!read.IsCompletedSuccessfully)
            return AwaitReadAsync(read);

        // The retained inner source is private. A successful crossing
        // completion must be consumed here, never escape to a public awaiter.
        return inner is RetainedTcpPipeReader ? new ValueTask<ReadResult>(read.Result) : read;"""


def edit(root, path, pairs):
    target = root / path
    text = target.read_text()
    for old, new in pairs:
        text = edit_once(text, old, new)
    target.write_text(text)


def copy_new(root, target):
    path = root / target
    if path.exists():
        raise RuntimeError("unexpected candidate overlay collision")
    path.write_bytes((HERE / target.name).read_bytes())
    subprocess.run(["git", "add", "-N", str(target)], cwd=root, check=True)


def candidate(root):
    copy_new(root, READER)
    edit(root, TRANSPORT, [
        ("    public StreamTransportConnection(Stream stream, EndPoint? localEndPoint = null, EndPoint? remoteEndPoint = null)",
         """    public StreamTransportConnection(Stream stream, EndPoint? localEndPoint = null, EndPoint? remoteEndPoint = null,
        bool useRetainedTcpReader = false)"""),
        ("""        Input = new ReadOwnershipPipeReader(PipeReader.Create(
            stream,
            new StreamPipeReaderOptions(bufferSize: ReadBufferBytes, leaveOpen: true)));""",
         """        Input = new ReadOwnershipPipeReader(useRetainedTcpReader
            ? new RetainedTcpPipeReader(stream)
            : PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: ReadBufferBytes, leaveOpen: true)));"""),
        (OLD_FORWARD, NEW_FORWARD),
    ])
    source = (root / SOCKET).read_text()
    old = "new StreamTransportConnection(stream, socket.LocalEndPoint, socket.RemoteEndPoint)"
    if source.count(old) != 2:
        raise RuntimeError("expected exactly client and accept plaintext socket paths")
    source = source.replace(old, """new StreamTransportConnection(stream, socket.LocalEndPoint, socket.RemoteEndPoint,
                    useRetainedTcpReader: socket.ProtocolType == ProtocolType.Tcp &&
                        socket.LocalEndPoint is IPEndPoint && socket.RemoteEndPoint is IPEndPoint)""")
    (root / SOCKET).write_text(source)


def instrument(root, variant):
    if variant not in ("dev", "v1", "v4"):
        raise RuntimeError("invalid read census variant")
    is_candidate = variant != "dev"
    copy_new(root, PROBE)
    forward = NEW_FORWARD if is_candidate else OLD_FORWARD
    # Inclusive ReadStart measures a synchronously completing inner operation.
    # Suppress a same-thread nested ResumeRead scope; on a different thread
    # measure FinishRead independently before continuation dispatch.
    wrapped = ("""        var beforeForward = GC.GetAllocatedBytesForCurrentThread();
        ValueTask<ReadResult> forwarded;
        if (!read.IsCompletedSuccessfully)
            forwarded = AwaitReadAsync(read);
        else
            forwarded = inner is RetainedTcpPipeReader ? new ValueTask<ReadResult>(read.Result) : read;"""
               if is_candidate else
               """        var beforeForward = GC.GetAllocatedBytesForCurrentThread();
        var forwarded = read.IsCompletedSuccessfully ? read : AwaitReadAsync(read);""")
    wrapped += """
        C03RetainedReadCensus.Record(5, GC.GetAllocatedBytesForCurrentThread() - beforeForward);
        return forwarded;"""
    edit(root, TRANSPORT, [
        ("            read = inner.ReadAsync(cancellationToken);",
         """            var beforeRead = C03RetainedReadCensus.Start();
            try
            {
                read = inner.ReadAsync(cancellationToken);
            }
            finally
            {
                C03RetainedReadCensus.EndStart(beforeRead);
            }"""),
        (forward, wrapped),
        ("            inner.AdvanceTo(consumed, examined);",
         """            var beforeAdvance = C03RetainedReadCensus.BeginFinish();
            try
            {
                inner.AdvanceTo(consumed, examined);
            }
            finally
            {
                C03RetainedReadCensus.EndOutsideStart(35, beforeAdvance);
            }"""),
    ])
    if variant == "v1":
        edit(root, READER, [
            ("        Exception? failure = null;\n        try",
             "        Exception? failure = null;\n        var beforeFinish = C03RetainedReadCensus.BeginFinish();\n        try"),
            ("        _completion.Publish(result, failure);",
             "        C03RetainedReadCensus.EndFinish(beforeFinish);\n        _completion.Publish(result, failure);"),
            ("        awaiter.UnsafeOnCompleted(_resume);",
             """        var beforeSubscribe = GC.GetAllocatedBytesForCurrentThread();
        awaiter.UnsafeOnCompleted(_resume);
        C03RetainedReadCensus.Record(15, GC.GetAllocatedBytesForCurrentThread() - beforeSubscribe);"""),
        ])
    elif variant == "v4":
        edit(root, READER, [
            ("                Exception? failure = null;\n                try",
             "                Exception? failure = null;\n                var beforeFinish = C03RetainedReadCensus.BeginFinish();\n                try"),
            ("                _completion.Publish(result, failure);",
             "                C03RetainedReadCensus.EndFinish(beforeFinish);\n                _completion.Publish(result, failure);"),
            ("        SubmitRead(read);",
             """        var beforeHandoff = GC.GetAllocatedBytesForCurrentThread();
        SubmitRead(read);
        C03RetainedReadCensus.Record(30, GC.GetAllocatedBytesForCurrentThread() - beforeHandoff);"""),
            ("    private ValueTask<bool> WaitForCommands() => _commands.Reader.WaitToReadAsync();",
             """    private ValueTask<bool> WaitForCommands()
    {
        var before = C03RetainedReadCensus.BeginFinish();
        try { return _commands.Reader.WaitToReadAsync(); }
        finally { C03RetainedReadCensus.EndOutsideStart(20, before); }
    }"""),
            ("    private bool TryTakeCommand(out ValueTask<int> read)\n        => _commands.Reader.TryRead(out read);",
             """    private bool TryTakeCommand(out ValueTask<int> read)
    {
        var before = C03RetainedReadCensus.BeginFinish();
        try { return _commands.Reader.TryRead(out read); }
        finally { C03RetainedReadCensus.EndOutsideStart(25, before); }
    }"""),
        ])
    edit(root, stable.RUNNER, [
        ("    private static int s_sampleOrdinal;",
         """    private static int s_sampleOrdinal;
    private static readonly Func<long[]> CaptureReadCensus =
        typeof(global::SharpLink.Runtime.SharpLinkBufferWriterPool).Assembly
            .GetType("SharpLink.Runtime.C03RetainedReadCensus", throwOnError: true)!
            .GetMethod("Capture", System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Func<long[]>>();"""),
        ("        var start = GC.GetTotalAllocatedBytes(precise: true);",
         """        var readBefore = CaptureReadCensus();
        var start = GC.GetTotalAllocatedBytes(precise: true);"""),
        ("        var drained = GC.GetTotalAllocatedBytes(precise: true);",
         """        var drained = GC.GetTotalAllocatedBytes(precise: true);
        var readAfter = CaptureReadCensus();"""),
        ("cpuTicks, boundaryBefore, boundaryAfter, result.Error?.ToString(),",
         "cpuTicks, boundaryBefore, boundaryAfter, readBefore, readAfter, result.Error?.ToString(),"),
        ("DiagnosticBoundary BoundaryBefore, DiagnosticBoundary BoundaryAfter, string? WorkerError,",
         "DiagnosticBoundary BoundaryBefore, DiagnosticBoundary BoundaryAfter, long[] ReadBefore, long[] ReadAfter, string? WorkerError,"),
    ])


def check_paths(root, expected):
    actual = set(git(root, "diff", "--name-only").splitlines())
    if actual != {p.as_posix() if isinstance(p, Path) else p for p in expected}:
        raise RuntimeError(f"unexpected overlay paths: {actual}")


def prepare_repair(root):
    # Exact #1075 test-only fix applied to both correctness arms. It is
    # independent of the prototype; verify the before and after Git blob.
    if git(root, "hash-object", PREPARE.as_posix()) != PREPARE_ORIGINAL_BLOB:
        raise RuntimeError("original integration fixture drift")
    edit(root, PREPARE, [
        ("        var proxy = client.CreateProxy<IConnectionBehaviorService>();\n        Ensure(selector.Calls == 0 && admission.Attempts.IsEmpty && first.OpenBindings == 0 && second.OpenBindings == 0,\n            \"factory and Ready require neither endpoint selection nor Bind nor call admission\");\n        Record(\"ResolverStartsTwoLiveUnpreparedEndpoints\");\n\n        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);\n        var alreadyReady = proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);\n        Ensure(alreadyReady.IsCompletedSuccessfully && selector.Calls == 1 && selector.LastOptions == 2 &&\n               admission.Attempts.IsEmpty && first.OpenBindings == 1 && second.OpenBindings == 0,\n            \"public Prepare uses one normal selector, no call policy and one actual binding on the chosen peer\");\n        await alreadyReady;\n        Record(\"ExplicitPrepareSelectsAndBindsOnlyFirst\", \"resolver-first\");\n\n        admission.PauseFirst = true;\n        var denied = await CaptureExceptionAsync(proxy.Service.GetEndpointIdAsync().AsTask());\n        Ensure(denied is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } &&\n               admission.Attempts.Count == 1 && admission.Attempts.Single().Id == \"resolver-first\" &&\n               admission.Reports.IsEmpty && selector.Calls == 1 && second.OpenBindings == 0,\n            \"ordinary endpoint admission rejection does not try another Ready endpoint\");\n        admission.PauseFirst = false;\n        Ensure(await proxy.Service.GetEndpointIdAsync() == \"resolver-first\", \"the admitted call uses the same prepared Session\");\n        await WaitUntilAsync(() => admission.Reports.Count == 1, ct);\n        Record(\"AttemptPolicyGovernsOnlyPreparedEndpoint\", \"resolver-first\");\n\n        resolver.Publish(new SharpLinkEndpointSnapshot(\n            2,\n            [Endpoint(\"resolver-second\", second.Port)]));\n        await WaitUntilAsync(() => first.ActiveConnections == 1, ct);",
         "\n        // Slot readiness means at least one usable client connection. The server's\n        // accepted connection counts can precede the child's selection publication.\n        // This fixture requires both endpoints in the selector's actual snapshot.\n        var runtimeSlot = (SharpLinkClusterSlot)typeof(SharpLinkMultiClusterClient)\n            .GetMethod(\"GetSlot\", BindingFlags.Instance | BindingFlags.NonPublic)!\n            .Invoke(client, [new SharpLinkClusterKey(\"runtime\")])!;\n        var runtimeChild = runtimeSlot.Client;\n        var bothReady = await runtimeChild.WaitForReadinessAsync(2, ct);\n        Ensure(bothReady is { ActiveEndpoints: 2, ReadyEndpoints: 2, ReadyConnections: 2 },\n            $\"both resolver endpoints must be published before Prepare: {bothReady}\");\n        var proxy = client.CreateProxy<IConnectionBehaviorService>();\n        Ensure(selector.Calls == 0 && admission.Attempts.IsEmpty && first.OpenBindings == 0 && second.OpenBindings == 0,\n            \"factory and Ready require neither endpoint selection nor Bind nor call admission\");\n        Record(\"ResolverStartsTwoLiveUnpreparedEndpoints\");\n\n        await proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);\n        var alreadyReady = proxy.PrepareAsync(TimeSpan.FromSeconds(4), ct);\n        var completedSynchronously = alreadyReady.IsCompletedSuccessfully;\n        var calls = selector.Calls;\n        var options = selector.LastOptions;\n        var attemptsBeforeCall = admission.Attempts.Count;\n        var firstBindings = first.OpenBindings;\n        var secondBindings = second.OpenBindings;\n        var readiness = runtimeChild.GetReadinessSnapshot();\n        Ensure(completedSynchronously && calls == 1 && options == 2 &&\n               attemptsBeforeCall == 0 && firstBindings == 1 && secondBindings == 0,\n            $\"public Prepare uses one normal selector, no call policy and one actual binding on the chosen peer: \" +\n            $\"sync={completedSynchronously}, calls={calls}, options={options}, admission={attemptsBeforeCall}, \" +\n            $\"bindings={firstBindings}/{secondBindings}, readiness={readiness}\");\n        await alreadyReady;\n        Record(\"ExplicitPrepareSelectsAndBindsOnlyFirst\", \"resolver-first\");\n\n        admission.PauseFirst = true;\n        var denied = await CaptureExceptionAsync(proxy.Service.GetEndpointIdAsync().AsTask());\n        Ensure(denied is SharpLinkException { Code: SharpLinkErrorCode.Unavailable } &&\n               admission.Attempts.Count == 1 && admission.Attempts.Single().Id == \"resolver-first\" &&\n               admission.Reports.IsEmpty && selector.Calls == 1 && second.OpenBindings == 0,\n            \"ordinary endpoint admission rejection does not try another Ready endpoint\");\n        admission.PauseFirst = false;\n        Ensure(await proxy.Service.GetEndpointIdAsync() == \"resolver-first\", \"the admitted call uses the same prepared Session\");\n        await WaitUntilAsync(() => admission.Reports.Count == 1, ct);\n        Record(\"AttemptPolicyGovernsOnlyPreparedEndpoint\", \"resolver-first\");\n\n        resolver.Publish(new SharpLinkEndpointSnapshot(\n            2,\n            [Endpoint(\"resolver-second\", second.Port)]));\n        await WaitUntilAsync(() => first.ActiveConnections == 1 &&\n            runtimeChild.GetReadinessSnapshot() is { ActiveEndpoints: 1, ReadyEndpoints: 1, ReadyConnections: 1 }, ct);"),
    ])
    if git(root, "hash-object", PREPARE.as_posix()) != PREPARE_REPAIRED_BLOB:
        raise RuntimeError("integration fixture copy mismatch")


def test_summary(log, expected):
    text = re.sub(r"\x1b\[[0-9;]*[A-Za-z]", "", log.read_text(errors="replace"))
    result = {}
    for key in ("total", "failed", "succeeded", "skipped"):
        matches = re.findall(r"\b" + key + r":\s*(\d+)", text, re.I)
        if not matches:
            raise RuntimeError("missing test census " + key)
        result[key] = int(matches[-1])
    if result != dict(total=expected, failed=0, succeeded=expected, skipped=0):
        raise RuntimeError(f"unexpected test census: {result}, expected {expected}")
    return result


def run_checked(cmd, root, log, env):
    try:
        run(cmd, root, log, env)
    except subprocess.CalledProcessError:
        print(log.read_text(errors="replace")[-24000:], flush=True)
        raise


def correctness(root, source, out, mode, env):
    is_candidate = mode != "integration-baseline"
    if is_candidate:
        candidate(source)
    paths = set(PRODUCT) if is_candidate else set()
    if mode in ("unit", "windows-focused"):
        copy_new(source, FOCUSED)
        paths.add(FOCUSED)
        cmd = ["dotnet", "test", "--project", UNIT, "-c", "Release"]
        expected = FULL_UNIT_COUNT + EXTRA_UNIT_COUNT
    else:
        prepare_repair(source)
        paths.add(PREPARE)
        cmd = ["dotnet", "run", "--project", INTEGRATION, "-c", "Release"]
        expected = FULL_INTEGRATION_COUNT
    check_paths(source, paths)
    (out / "overlay.diff").write_text(git(source, "diff") + "\n")
    if mode == "windows-focused":
        # Keep the 11 deterministic worker tests and the 17 real transport
        # ownership cases. No platform-dependent full-suite count guess.
        results = {}
        for name, count in (("RetainedTcpPipeReaderEvidenceTests", EXTRA_UNIT_COUNT),
                            ("ReadOwnershipPipeReaderTransportTests", 17)):
            log = out / (name + ".log")
            focused_cmd = cmd + ["--treenode-filter", "/*/*/" + name + "/*"]
            run_checked(focused_cmd, source, log, env)
            results[name] = test_summary(log, count)
        result = dict(total=sum(x["total"] for x in results.values()),
                      failed=0, succeeded=sum(x["succeeded"] for x in results.values()), skipped=0)
        (out / "focused-counts.json").write_text(json.dumps(results, indent=2) + "\n")
    else:
        log = out / "test.log"
        run_checked(cmd, source, log, env)
        result = test_summary(log, expected)
    print("Correctness", json.dumps({"mode": mode, "counts": result}), flush=True)
    (out / "summary.json").write_text(json.dumps({"mode": mode, "counts": result,
        "baseline": BASE, "head": git(root, "rev-parse", "HEAD"),
        "overlaySha256": digest(out / "overlay.diff")}, indent=2) + "\n")


def counter_delta(sample):
    a, b = sample["readBefore"], sample["readAfter"]
    if len(a) != len(KEYS) or len(b) != len(KEYS):
        raise RuntimeError("invalid read census length")
    if any(type(v) is not int or v < 0 for v in a + b):
        raise RuntimeError("invalid read census counter")
    d = dict(zip(KEYS, (y - x for x, y in zip(a, b))))
    if any(v < 0 for v in d.values()):
        raise RuntimeError("read census counter regressed")
    for p in SITES:
        if d[p + "216Scopes"] + d[p + "80Scopes"] + d[p + "32Scopes"] > d[p + "Scopes"]:
            raise RuntimeError("read scope histogram exceeds allocating scopes")
        if d[p + "216Scopes"] * 216 + d[p + "80Scopes"] * 80 + d[p + "32Scopes"] * 32 > d[p + "Bytes"]:
            raise RuntimeError("read scope bytes inconsistent")
    return d


def census_summary(raw, pending):
    common = stable.collect(raw, pending)
    rows = [{"ordinal": s["ordinal"], "kind": s["kind"], "requested": s["requested"],
             "rawBytes": s["totalBytes"], "delta": counter_delta(s)} for s in raw["samples"]]
    warm = [{"ordinal": s["ordinal"], "kind": s["kind"], "delta": counter_delta(s)}
            for s in raw["warmupSamples"]]
    rpc = [r for r in rows if r["kind"] == "rpc"]
    counts = {k: sum(r["delta"][k] for r in rpc) for k in KEYS}
    # Subscription is nested in readStart. Never add it to the whole-read totals.
    counts["totalReadScopes"] = sum(counts[p + "Scopes"] for p in READ_SITES)
    counts["totalReadBytes"] = sum(counts[p + "Bytes"] for p in READ_SITES)
    counts["totalRead32Scopes"] = sum(counts[p + "32Scopes"] for p in READ_SITES)
    # Extra scopes are measured only outside readStart. Preserve the original
    # totals separately so an expanded census cannot weaken the old gate.
    observed = (*READ_SITES, *EXTRA_READ_SITES)
    for suffix in ("Scopes", "Bytes", "32Scopes", "216Scopes"):
        counts["observedRead" + suffix] = sum(counts[p + suffix] for p in observed)
    return {"rpcOperations": common["allRpcOperations"], "rawBytes": common["allRpcBytes"],
            "rawStrictZero": common["strictZero"], "counts": counts,
            "eventsPerMillionRpc": {k: v * 1_000_000 / common["allRpcOperations"]
                                    for k, v in counts.items() if not k.endswith("Bytes")},
            "outsideRpcCounts": {k: sum(r["delta"][k] for r in rows if r["kind"] != "rpc") for k in KEYS},
            "windows": rows, "warmup": warm,
            "rpcWindowsWithRawAllocation": sum(r["rawBytes"] > 0 for r in rpc),
            "rpcWindowCount": len(rpc)}


def raw_pair(a, b, aa_result, aa_all_difference):
    d = ab(a, b)
    d["allWindowIncreaseB"] = b["allRpcBytesPerRpc"] - a["allRpcBytesPerRpc"]
    d["allowedLongIncreaseB"] = max(TOTAL_INCREASE, aa_result["meanDifference"])
    d["allowedAllIncreaseB"] = max(TOTAL_INCREASE, aa_all_difference)
    d["passes"] = (d["savedBytes"] >= -d["allowedLongIncreaseB"]
                   and d["allWindowIncreaseB"] <= d["allowedAllIncreaseB"]
                   and d["qpsRatio"] >= 1 - TIMING_BAND
                   and d["cpuRatio"] <= 1 + TIMING_BAND)
    return d


def site_pair(a, b):
    x, y = a["counts"], b["counts"]
    return {"baseline216ReadStart": x["readStart216Scopes"],
            "candidate216ReadStart": y["readStart216Scopes"],
            "baselineReadScopes": x["totalReadScopes"], "candidateReadScopes": y["totalReadScopes"],
            "baselineReadBytes": x["totalReadBytes"], "candidateReadBytes": y["totalReadBytes"],
            "candidateFinishScopes": y["readFinishScopes"],
            "candidateFinishBytes": y["readFinishBytes"],
            "baselineObservedReadScopes": x["observedReadScopes"],
            "candidateObservedReadScopes": y["observedReadScopes"],
            "baselineObservedReadBytes": x["observedReadBytes"],
            "candidateObservedReadBytes": y["observedReadBytes"],
            "candidateObserved216": y["observedRead216Scopes"],
            "passes": (x["readStart216Scopes"] > 0 and y["readStart216Scopes"] == 0
                       and y["totalReadScopes"] < x["totalReadScopes"]
                       and y["totalReadBytes"] < x["totalReadBytes"]
                       and y["observedRead216Scopes"] == 0
                       and y["observedReadScopes"] < x["observedReadScopes"]
                       and y["observedReadBytes"] < x["observedReadBytes"])}


def site_status(comparisons):
    if any(v["baseline216ReadStart"] == 0 for v in comparisons.values()):
        return "INCONCLUSIVE_TARGET_NOT_REPRODUCED"
    if not all(v["passes"] for v in comparisons.values()):
        return "STOP_SITE_NO_NET_SAVING"
    return "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY"


def crossing_pair(a, b):
    x, y = a["counts"], b["counts"]
    return {"baselineSubscribe32": x["subscribe32Scopes"],
            "candidateSubscribe32": y["subscribe32Scopes"],
            "baselineSubscribeScopes": x["subscribeScopes"],
            "candidateSubscribeScopes": y["subscribeScopes"],
            "baselineSubscribeBytes": x["subscribeBytes"],
            "candidateSubscribeBytes": y["subscribeBytes"],
            "baselineRead32": x["totalRead32Scopes"], "candidateRead32": y["totalRead32Scopes"],
            "baselineReadScopes": x["totalReadScopes"], "candidateReadScopes": y["totalReadScopes"],
            "baselineReadBytes": x["totalReadBytes"], "candidateReadBytes": y["totalReadBytes"],
            "candidate216ReadStart": y["readStart216Scopes"],
            "baselineObservedRead32": x["observedRead32Scopes"],
            "candidateObservedRead32": y["observedRead32Scopes"],
            "baselineObservedReadScopes": x["observedReadScopes"],
            "candidateObservedReadScopes": y["observedReadScopes"],
            "baselineObservedReadBytes": x["observedReadBytes"],
            "candidateObservedReadBytes": y["observedReadBytes"],
            "candidateObserved216": y["observedRead216Scopes"],
            # V4 removes the manual subscription itself. Its absent
            # subscribe scope is not evidence of an allocation saving.
            # Also require a real reduction in whole observed 32 B events,
            # and no migration into the measured worker/advance extents.
            "passes": (x["subscribe32Scopes"] > 0
                       and y["subscribe32Scopes"] == 0
                       and y["subscribeScopes"] <= x["subscribeScopes"]
                       and y["subscribeBytes"] <= x["subscribeBytes"]
                       and y["totalRead32Scopes"] < x["totalRead32Scopes"]
                       and y["readStart216Scopes"] == 0
                       and y["totalReadScopes"] <= x["totalReadScopes"]
                       and y["totalReadBytes"] <= x["totalReadBytes"]
                       and y["observedRead32Scopes"] < x["observedRead32Scopes"]
                       and y["observedRead216Scopes"] == 0
                       and y["observedReadScopes"] <= x["observedReadScopes"]
                       and y["observedReadBytes"] <= x["observedReadBytes"])}


def crossing_status(comparisons):
    if any(v["baselineSubscribe32"] == 0 for v in comparisons.values()):
        return "INCONCLUSIVE_CROSSING_NOT_REPRODUCED"
    if not all(v["passes"] for v in comparisons.values()):
        return "STOP_CROSSING_NO_INCREMENTAL_SAVING"
    return "CROSSING_SAVING_SUPPORTED_DIAGNOSTIC_ONLY"


def restore_frozen_reader(root, source):
    rel = FROZEN_READER_PATH
    if git(root, "rev-parse", f"{FROZEN_PROTOTYPE}:{rel}") != FROZEN_READER_BLOB:
        raise RuntimeError("frozen prior reader blob drift")
    content = subprocess.check_output(["git", "show", f"{FROZEN_PROTOTYPE}:{rel}"], cwd=root)
    (source / READER).write_bytes(content)
    if git(source, "hash-object", READER.as_posix()) != FROZEN_READER_BLOB:
        raise RuntimeError("frozen prior reader copy mismatch")


def configure_affinity():
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    for cpu in allowed:
        t = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        if (t / "physical_package_id").exists() and (t / "core_id").exists():
            cores.setdefault(((t / "physical_package_id").read_text().strip(),
                              (t / "core_id").read_text().strip()), cpu)
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    os.sched_setaffinity(0, chosen)
    return {"available": allowed, "used": chosen, "distinctPhysicalCores": len(cores) >= 4}


def compare(root, dirs, out, args, env, head):
    pending = args.profile == "pending-timed"
    stable.PENDING_REPEATS = stable.SYNC_REPEATS = REPEATS
    stable.WARMUP = 32768
    report = {"baseline": BASE, "evidence": head, "mode": args.mode, "profile": args.profile,
              "host": "hosted", "status": "INCOMPLETE", "arms": {}, "builds": {},
              "schedule": stable.SCHEDULE, "perWorker": stable.PER_WORKER, "repeats": REPEATS,
              "warmupPerWorker": stable.WARMUP, "affinity": configure_affinity(),
              "thresholds": {"aaSpread": stable.ALLOCATION_NOISE, "timingBand": TIMING_BAND,
                             "totalIncreaseB": TOTAL_INCREASE, "exactSiteSavingRequired": True},
              "prototypeSha256": digest(HERE / READER.name),
              "comparisonBaseline": FROZEN_PROTOTYPE if args.mode == "crossing" else BASE,
              "frozenPrototypeBlob": FROZEN_READER_BLOB,
              "incremental32Gate": args.mode == "crossing",
              "scopeCoverage": ("original read start/forward/finish plus disjoint worker wait entry, "
                                "dequeue and advance; nested handoff/subscribe excluded from totals; "
                                "compiler-generated await registration/GetResult not separately measured")}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    run(["lscpu"], root, out / "cpu.txt", env)
    for arm, source in dirs.items():
        variant = "v4" if arm == "B" else ("v1" if args.mode == "crossing" else "dev")
        is_candidate = variant != "dev"
        if is_candidate:
            candidate(source)
            if variant == "v1":
                restore_frozen_reader(root, source)
        product_inputs = {str(f): digest(source / f) for f in PRODUCT if (source / f).is_file()}
        expected = set(stable.HARNESS_FILES)
        if is_candidate:
            expected.update(PRODUCT)
        stable.overlay(source)
        if args.mode in ("census", "crossing"):
            instrument(source, variant)
            expected.update((TRANSPORT, PROBE))
        check_paths(source, expected)
        patch = out / f"{arm}.diff"
        patch.write_text(git(source, "diff") + "\n")
        run_checked(["dotnet", "build", str(stable.PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"],
                    source, out / f"{arm}-build.log", env)
        report["builds"][arm] = {"variant": variant, "overlaySha256": digest(patch),
            "productInputs": product_inputs,
            "harness": {str(f): digest(source / f) for f in stable.HARNESS_FILES},
            "binaries": {f.name: digest(f) for f in (source / stable.BIN).glob("SharpLink*.dll")}}
        save()
    if report["builds"]["A"]["harness"] != report["builds"]["B"]["harness"]:
        raise RuntimeError("benchmark overlays differ")
    if args.mode == "crossing":
        a = report["builds"]["A"]["productInputs"]
        b = report["builds"]["B"]["productInputs"]
        if set(a) != set(b) or {k for k in a if a[k] != b[k]} != {str(READER)}:
            raise RuntimeError("incremental product overlay differs outside the reader")
    order = (("AA1", "A"), ("AA2", "A")) + ORDERS if args.mode == "paired" else ORDERS
    for name, arm in order:
        raw = out / f"{name}.json"
        stable.host_receipt(out, name + "-before")
        run_checked(["dotnet", str(stable.DLL), "--rpc-allocation-baseline", "--profile", args.profile,
                     "--concurrency", "8", "--per-worker", str(stable.PER_WORKER),
                     "--repeats", str(REPEATS), "--meter", "off", "--output", str(raw)],
                    dirs[arm], raw.with_suffix(".log"), env)
        stable.host_receipt(out, name + "-after")
        data = json.loads(raw.read_text())
        s = stable.collect(data, pending) if args.mode == "paired" else census_summary(data, pending)
        s["rawSha256"] = digest(raw)
        report["arms"][name] = s
        save()
        print(args.profile, name, json.dumps({k: v for k, v in s.items()
            if k not in ("windows", "allRpcWindows")}), flush=True)
    arms = report["arms"]
    if args.mode == "paired":
        a = aa(arms["AA1"], arms["AA2"])
        diff = abs(arms["AA1"]["allRpcBytesPerRpc"] - arms["AA2"]["allRpcBytesPerRpc"])
        report["AA"] = a
        report["AAAllMeanDifference"] = diff
        report["comparisons"] = {o: raw_pair(arms[o + "-A"], arms[o + "-B"], a, diff) for o in ("AB", "BA")}
        report["status"] = ("INCONCLUSIVE_AA" if not aa_ok(a, args.profile) else
            "RAW_NONREGRESSION_DIRECTIONAL_ONLY" if all(v["passes"] for v in report["comparisons"].values())
            else "STOP_PAIRED")
    elif args.mode == "crossing":
        report["comparisons"] = {o: crossing_pair(arms[o + "-A"], arms[o + "-B"]) for o in ("AB", "BA")}
        report["status"] = crossing_status(report["comparisons"])
    else:
        report["comparisons"] = {o: site_pair(arms[o + "-A"], arms[o + "-B"]) for o in ("AB", "BA")}
        report["status"] = site_status(report["comparisons"])
    save()
    print("Decision", json.dumps({k: v for k, v in report.items()
        if k not in ("arms", "builds", "affinity")}), flush=True)
    return 0 if report["status"] in ("RAW_NONREGRESSION_DIRECTIONAL_ONLY",
                                    "SITE_SAVING_SUPPORTED_DIAGNOSTIC_ONLY",
                                    "CROSSING_SAVING_SUPPORTED_DIAGNOSTIC_ONLY") else 2


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--mode", required=True, choices=("unit", "windows-focused", "integration", "integration-baseline", "paired", "census", "crossing"))
    p.add_argument("--profile", choices=("pending-timed", "sync-timed"))
    p.add_argument("--output", required=True, type=Path)
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("expected clean experiment branch from actual merged dev")
    for path in ("src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json",
                 "eng/perf/c03-callstate-pool-contended-retry"):
        if git(root, "rev-parse", f"{BASE}:{path}") != git(root, "rev-parse", f"{head}:{path}"):
            raise RuntimeError("evidence branch drift: " + path)
    if git(root, "merge-base", FROZEN_PROTOTYPE, BASE) != V1_BASE:
        raise RuntimeError("unexpected prior prototype ancestry")
    for path in (TRANSPORT, SOCKET):
        if git(root, "rev-parse", f"{BASE}:{path.as_posix()}") != git(
                root, "rev-parse", f"{V1_BASE}:{path.as_posix()}"):
            raise RuntimeError("transport selection source changed since V1")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1",
               TESTINGPLATFORM_TELEMETRY_OPTOUT="1", TUNIT_MAX_PARALLEL_TESTS="8")
    comparing = args.mode in ("paired", "census", "crossing")
    if comparing:
        env["DOTNET_TieredCompilation"] = "0"
    if comparing and args.profile is None:
        raise RuntimeError("comparison requires a fixed profile")
    with tempfile.TemporaryDirectory(prefix="c03-lifetime-read-") as tmp:
        dirs = {arm: Path(tmp) / arm for arm in (("A", "B") if comparing else ("test",))}
        try:
            for source in dirs.values():
                subprocess.run(["git", "worktree", "add", "--detach", str(source), BASE], cwd=root, check=True)
            if comparing:
                return compare(root, dirs, out, args, env, head)
            correctness(root, dirs["test"], out, args.mode, env)
            return 0
        finally:
            for source in dirs.values():
                if source.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(source)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
