#!/usr/bin/env python3
"""Exact ReadStart subscopes on the frozen retained-reader prototype."""
import argparse
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
PRIOR = HERE.parent / "c03-tcp-retained-read"
spec = importlib.util.spec_from_file_location("c03_retained_read_prototype", PRIOR / "run.py")
if spec is None or spec.loader is None:
    raise RuntimeError("cannot load frozen prototype driver")
prototype = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = prototype
spec.loader.exec_module(prototype)
from c03_retained_read_prototype import BASE, READER, PROBE, TRANSPORT, SOCKET, stable, git, run, digest, edit

FROZEN = "09138c25659819034edfb028c57e92bf78838b2e"
CROSSING = Path("src/SharpLink.Runtime/Transport/C03ReadCrossingCensus.cs")
CALIBRATION = Path("test/SharpLink.Benchmarks/C03SocketCrossingCalibration.cs")
PROGRAM = Path("test/SharpLink.Benchmarks/Program.cs")
REPEATS = 8
SITES = ("callerRegistration", "getMemory", "socketReadStart", "initialStatus", "arm",
         "subscribe", "synchronousFinish", "prefix", "wholeReadStart", "readForward", "asyncFinish")
FIELDS = ("scopes", "bytes", "32Scopes", "80Scopes", "216Scopes", "otherScopes")
REGISTRATION_FIELDS = ("calls", "alreadyComplete", "32Scopes", "32AlreadyComplete")
ORIGINAL_COUNT = len(prototype.KEYS)
COUNTER_COUNT = ORIGINAL_COUNT + len(SITES) * len(FIELDS) + len(REGISTRATION_FIELDS)


def copy_new(root, target):
    path = root / target
    if path.exists():
        raise RuntimeError("unexpected diagnostic overlay collision")
    path.write_bytes((HERE / target.name).read_bytes())
    subprocess.run(["git", "add", "-N", str(target)], cwd=root, check=True)


def calibration_overlay(root):
    copy_new(root, CALIBRATION)
    edit(root, PROGRAM, [
        ("    public static async Task Main(string[] args)\n    {",
         """    public static async Task Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--c03-socket-crossing-calibration")
        {
            C03SocketCrossingCalibration.Run(args[1]);
            return;
        }"""),
    ])
    return {CALIBRATION, PROGRAM}


def scope_overlay(root, status):
    prototype.candidate(root)
    stable.overlay(root)
    prototype.instrument(root, True)
    copy_new(root, CROSSING)
    edit(root, PROBE, [
        ("        if (bytes <= 0)\n            return;\n        Interlocked.Increment(ref Counters[offset]);",
         """        if (bytes <= 0)
            return;
        C03ReadCrossingCensus.Record(8 + offset / 4, bytes);
        Interlocked.Increment(ref Counters[offset]);"""),
        ("        var result = new long[Counters.Length];",
         "        var result = new long[Counters.Length + C03ReadCrossingCensus.Length];"),
        ("        for (var i = 0; i < result.Length; i++)",
         "        for (var i = 0; i < Counters.Length; i++)"),
        ("        return result;",
         "        C03ReadCrossingCensus.CopyTo(result, Counters.Length);\n        return result;"),
    ])
    subscription = """        var beforeSubscribe = C03ReadCrossingCensus.Start();
        awaiter.UnsafeOnCompleted(_resume);
        C03ReadCrossingCensus.Stop(5, beforeSubscribe);"""
    if status:
        subscription = """        var completedBeforeSubscribe = awaiter.IsCompleted;
        var beforeSubscribe = C03ReadCrossingCensus.Start();
        awaiter.UnsafeOnCompleted(_resume);
        var subscribeBytes = C03ReadCrossingCensus.Stop(5, beforeSubscribe);
        C03ReadCrossingCensus.Registration(subscribeBytes, completedBeforeSubscribe);"""
    edit(root, READER, [
        ("""        ThrowIfCompleted();
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<ReadResult>(cancellationToken);
        var source = GetCancellationSource();
        if (TryBuffered(source, out var buffered))
            return new(buffered);""",
         """        var beforePrefix = C03ReadCrossingCensus.Start();
        ThrowIfCompleted();
        if (cancellationToken.IsCancellationRequested)
        {
            var canceled = ValueTask.FromCanceled<ReadResult>(cancellationToken);
            C03ReadCrossingCensus.Stop(7, beforePrefix);
            return canceled;
        }
        var source = GetCancellationSource();
        var hasBuffered = TryBuffered(source, out var buffered);
        C03ReadCrossingCensus.Stop(7, beforePrefix);
        if (hasBuffered)
            return new(buffered);"""),
        ("""            if (cancellationToken.CanBeCanceled)
                _registration = cancellationToken.UnsafeRegister(
                    static state => ((RetainedTcpPipeReader)state!).CancelPendingRead(), this);
            var memory = _storage.Writer.GetMemory(1024);
            _writing = true;
            awaiter = _stream.ReadAsync(memory, source.Token).ConfigureAwait(false).GetAwaiter();""",
         """            var beforeCallerRegistration = C03ReadCrossingCensus.Start();
            if (cancellationToken.CanBeCanceled)
                _registration = cancellationToken.UnsafeRegister(
                    static state => ((RetainedTcpPipeReader)state!).CancelPendingRead(), this);
            C03ReadCrossingCensus.Stop(0, beforeCallerRegistration);
            var beforeMemory = C03ReadCrossingCensus.Start();
            var memory = _storage.Writer.GetMemory(1024);
            C03ReadCrossingCensus.Stop(1, beforeMemory);
            _writing = true;
            var beforeSocket = C03ReadCrossingCensus.Start();
            awaiter = _stream.ReadAsync(memory, source.Token).ConfigureAwait(false).GetAwaiter();
            C03ReadCrossingCensus.Stop(2, beforeSocket);"""),
        ("""        if (awaiter.IsCompleted)
            return new(FinishRead(awaiter));

        _awaiter = awaiter;
        var pending = _completion.Arm();""",
         """        var beforeStatus = C03ReadCrossingCensus.Start();
        var completed = awaiter.IsCompleted;
        C03ReadCrossingCensus.Stop(3, beforeStatus);
        if (completed)
        {
            var beforeSynchronousFinish = C03ReadCrossingCensus.Start();
            try
            {
                return new(FinishRead(awaiter));
            }
            finally
            {
                C03ReadCrossingCensus.Stop(6, beforeSynchronousFinish);
            }
        }

        var beforeArm = C03ReadCrossingCensus.Start();
        _awaiter = awaiter;
        var pending = _completion.Arm();
        C03ReadCrossingCensus.Stop(4, beforeArm);"""),
        ("        awaiter.UnsafeOnCompleted(_resume);", subscription),
    ])
    return {*stable.HARNESS_FILES, *prototype.PRODUCT, PROBE, CROSSING}


def delta(sample):
    a, b = sample["readBefore"], sample["readAfter"]
    if len(a) != COUNTER_COUNT or len(b) != COUNTER_COUNT:
        raise RuntimeError("unexpected crossing census shape")
    if any(type(v) is not int or v < 0 for v in a + b):
        raise RuntimeError("invalid census counter")
    d = [y-x for x, y in zip(a, b)]
    if any(v < 0 for v in d):
        raise RuntimeError("census counter regressed")
    sites = {}
    cursor = ORIGINAL_COUNT
    for site in SITES:
        values = dict(zip(FIELDS, d[cursor:cursor + len(FIELDS)]))
        cursor += len(FIELDS)
        if (sum(values[k] for k in ("32Scopes", "80Scopes", "216Scopes", "otherScopes"))
                != values["scopes"] or
                32 * values["32Scopes"] + 80 * values["80Scopes"] +
                216 * values["216Scopes"] > values["bytes"]):
            raise RuntimeError("inconsistent site histogram " + site)
        sites[site] = values
    return {"original": dict(zip(prototype.KEYS, d[:ORIGINAL_COUNT])), "sites": sites,
            "registration": dict(zip(REGISTRATION_FIELDS, d[cursor:]))}


def summarize(raw, pending, status_mode):
    common = stable.collect(raw, pending)
    rows = []
    for s in raw["samples"]:
        rows.append({"ordinal": s["ordinal"], "kind": s["kind"], "requested": s["requested"],
                     "rawBytes": s["totalBytes"], **delta(s)})
    warmup = [{"ordinal": s["ordinal"], "kind": s["kind"], **delta(s)} for s in raw["warmupSamples"]]
    rpc = [r for r in rows if r["kind"] == "rpc"]
    totals = {site: {field: sum(r["sites"][site][field] for r in rpc) for field in FIELDS}
              for site in SITES}
    original = {k: sum(r["original"][k] for r in rpc) for k in prototype.KEYS}
    registration = {k: sum(r["registration"][k] for r in rpc) for k in REGISTRATION_FIELDS}
    outside = {site: {field: sum(r["sites"][site][field] for r in rows if r["kind"] != "rpc")
                      for field in FIELDS} for site in SITES}
    # Compare only separately observed synchronous extents. A boundary can
    # cut an in-progress start; neither a negative difference nor an unknown
    # scope is dropped, and no raw allocation is subtracted.
    sub = {field: sum(totals[site][field] for site in SITES[:8]) for field in FIELDS}
    whole = totals["wholeReadStart"]
    subscribe = totals["subscribe"]
    aligned = all(original[prefix + "Scopes"] == totals[site]["scopes"] and
                  original[prefix + "Bytes"] == totals[site]["bytes"] and
                  original[prefix + "216Scopes"] == totals[site]["216Scopes"] and
                  original[prefix + "80Scopes"] == totals[site]["80Scopes"]
                  for prefix, site in (("readStart", "wholeReadStart"), ("readForward", "readForward"),
                                       ("readFinish", "asyncFinish")))
    witness_valid = (registration["32Scopes"] == subscribe["32Scopes"] and
                     0 <= registration["32AlreadyComplete"] <= registration["32Scopes"] <=
                     registration["calls"] and
                     registration["32AlreadyComplete"] <= registration["alreadyComplete"] <=
                     registration["calls"]) if status_mode else not any(registration.values())
    if not aligned or not witness_valid:
        decision = "INCONCLUSIVE_COUNTER_BOUNDARY"
    elif whole["32Scopes"] == 0:
        decision = "INCONCLUSIVE_TARGET_NOT_REPRODUCED"
    elif subscribe["32Scopes"] > 0 and subscribe["32Scopes"] == whole["32Scopes"] and (
            sub["bytes"] == whole["bytes"] and sub["32Scopes"] == whole["32Scopes"]):
        decision = "REGISTRATION_SCOPE_SUPPORTED"
    elif subscribe["32Scopes"] > 0:
        decision = "PARTIAL_REGISTRATION_SCOPE_EVIDENCE"
    else:
        decision = "OTHER_OR_UNRESOLVED_SCOPE"
    return {"status": decision, "raw": common, "original": original, "sites": totals,
            "registration": registration, "siteTotalsAligned": aligned,
            "registrationWitnessAligned": witness_valid, "startSubscopeTotals": sub,
            "wholeMinusSubscopeBytes": whole["bytes"] - sub["bytes"],
            "wholeMinusSubscope32Scopes": whole["32Scopes"] - sub["32Scopes"],
            "outsideRpcSites": outside, "windows": rows, "warmup": warmup}


def summarize_calibration(receipt):
    rows = receipt["rows"]
    n = receipt["repetitionsPerMode"]
    counts = {}
    if n != 128:
        raise RuntimeError("unexpected calibration workload")
    for mode, expected in (("early", 0), ("late", 32)):
        subset = [r for r in rows if r["mode"] == mode]
        hist = {}
        for r in subset:
            key = str(r["registrationBytes"])
            hist[key] = hist.get(key, 0) + 1
        good = (len(subset) == n and [r["index"] for r in subset] == list(range(n)) and
                all(r["initialPending"] and r["callbackExactlyOnce"] and r["result"] == 1 and
                    r["payload"] == 0x5a and r["completedBeforeRegistration"] == (mode == "late") and
                    r["registrationBytes"] == expected for r in subset))
        counts[mode] = {"count": len(subset), "histogram": hist, "matches": good}
    success = (receipt["status"] == "CALIBRATED_SOCKET_CROSSING" and receipt["error"] is None and
               len(rows) == 2 * n and all(c["matches"] for c in counts.values()))
    return {k: v for k, v in receipt.items() if k != "rows"} | {
        "modes": counts, "calibrationSupported": success}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--mode", required=True, choices=("calibration", "sites", "status"))
    p.add_argument("--profile", choices=("pending-timed", "sync-timed"))
    p.add_argument("--output", required=True, type=Path)
    args = p.parse_args()
    if args.mode != "calibration" and args.profile is None:
        raise RuntimeError("RPC diagnostic requires profile")
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("expected clean evidence branch on frozen base")
    for path in ("src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json",
                 "eng/perf/c03-callstate-pool-contended-retry", "eng/perf/c03-tcp-retained-read"):
        expected = FROZEN if path == "eng/perf/c03-tcp-retained-read" else BASE
        if git(root, "rev-parse", f"{expected}:{path}") != git(root, "rev-parse", f"{head}:{path}"):
            raise RuntimeError("shipping or frozen prototype drift: " + path)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    stable.PENDING_REPEATS = stable.SYNC_REPEATS = REPEATS
    stable.WARMUP = 32768
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    report = {"baseline": BASE, "prototype": FROZEN, "evidence": head, "mode": args.mode,
              "profile": args.profile, "status": "INCOMPLETE", "affinity": prototype.configure_affinity(),
              "prototypeSha256": digest(PRIOR / READER.name), "repeats": REPEATS,
              "perWorker": stable.PER_WORKER, "warmupPerWorker": stable.WARMUP}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    stable.host_receipt(out, "before")
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    run(["lscpu"], root, out / "cpu.txt", env)
    with tempfile.TemporaryDirectory(prefix="c03-tcp-crossing-") as tmp:
        source = Path(tmp) / "source"
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(source), BASE], cwd=root, check=True)
            calibration = args.mode == "calibration"
            expected = calibration_overlay(source) if calibration else scope_overlay(source, args.mode == "status")
            prototype.check_paths(source, expected)
            patch = out / "overlay.diff"
            patch.write_text(git(source, "diff") + "\n")
            report["overlaySha256"] = digest(patch)
            save()
            prototype.run_checked(["dotnet", "build", str(stable.PROJECT), "-c", "Release", "-m:1",
                                   "/nodeReuse:false"], source, out / "build.log", env)
            report["binaries"] = {f.name: digest(f) for f in (source / stable.BIN).glob("SharpLink*.dll")}
            save()
            receipt = out / "receipt.json"
            command = ["dotnet", str(stable.DLL)]
            if calibration:
                command += ["--c03-socket-crossing-calibration", str(receipt)]
            else:
                command += ["--rpc-allocation-baseline", "--profile", args.profile, "--concurrency", "8",
                            "--per-worker", str(stable.PER_WORKER), "--repeats", str(REPEATS),
                            "--meter", "off", "--output", str(receipt)]
            log = out / "run.log"
            with log.open("w") as f:
                completed = subprocess.run(command, cwd=source, env=env, stdout=f, stderr=subprocess.STDOUT)
            report["exitCode"] = completed.returncode
            if not receipt.exists():
                print(log.read_text(errors="replace")[-20000:], flush=True)
                raise RuntimeError("missing diagnostic receipt")
            raw = json.loads(receipt.read_text())
            report["receiptSha256"] = digest(receipt)
            if calibration:
                result = summarize_calibration(raw)
                report["status"] = raw["status"]
                report["result"] = result
                save()
                print("Calibration", json.dumps(result), flush=True)
                return 0 if completed.returncode == 0 and result["calibrationSupported"] else 2
            if completed.returncode:
                print(log.read_text(errors="replace")[-20000:], flush=True)
                raise RuntimeError("RPC correctness receipt failed")
            result = summarize(raw, args.profile == "pending-timed", args.mode == "status")
            report["result"] = result
            report["status"] = result["status"]
            save()
            print("Crossing", json.dumps({k: v for k, v in result.items()
                                         if k not in ("windows", "warmup", "raw")}), flush=True)
            print("Raw", json.dumps(result["raw"]), flush=True)
            # Only complete and aligned diagnostic receipts are success.
            # Attribution status remains explicit, even when no target
            # was reproduced. This is not a product/site/performance gate.
            return 0 if result["status"] != "INCONCLUSIVE_COUNTER_BOUNDARY" else 2
        finally:
            stable.host_receipt(out, "after")
            if source.exists():
                subprocess.run(["git", "worktree", "remove", "--force", str(source)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
