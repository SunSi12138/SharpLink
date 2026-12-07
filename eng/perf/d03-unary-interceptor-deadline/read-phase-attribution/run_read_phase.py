#!/usr/bin/env python3
"""Independent full-suite localization of the historical exact 98352 B read failure."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "qualification"))
import run_snapshot_diagnostic as snapshot

PIN = "067e095fd5b262b44dc9d399e1bb3443a948410f"
DEV = "bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077"
TEST = Path("test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs")
PRODUCT = Path("src/SharpLink.Runtime/Transport/TransportConnection.cs")
TEST_BLOB = "5926ba01fc0b63c6adfb97ed61d521b0acf757bf"
PRODUCT_BLOB = "af574acec59bd3aed1f58a93d0e9e94dc3f79ecc"
TARGETS = {
    "success": ("SuccessfulSuspensionsShouldNotAllocateAfterWarmup",
                "successful suspended read/release must allocate 0 bytes, got ",
                ("round-start", "read", "publish", "get-result", "advance", "round-end")),
    "registered": ("RegisteredConsumerSuspensionsShouldNotAllocateAfterWarmup",
                   "suspended reads with a cached consumer must allocate 0 bytes, got ",
                   ("round-start", "read", "register", "callback-entry", "get-result",
                    "advance", "publish-return", "round-end")),
}
ANSI = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")
TRACE_VERSION = "10.0.750501"
EXPECTED = 2408
REPEATS = 3


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def edit_once(code, old, new):
    if code.count(old) != 1:
        raise RuntimeError("unexpected fixture source: " + old[:120])
    return code.replace(old, new)


def overlay(work, out):
    target = work / TEST
    code = target.read_text()
    # Keep each existing test and exact-zero assertion. Only the temporary
    # diagnostic copy gets a preallocated phase ledger and extra counter reads.
    code = edit_once(code, """        var allocated = MeasureWarmSuspensionsWithoutCollection(Round);
        Ensure(allocated == 0, $"successful suspended read/release must allocate 0 bytes, got {allocated}");

        void Round()
        {
            var read = reader.ReadAsync();
            fake.Publish();
            reader.AdvanceTo(read.GetAwaiter().GetResult().Buffer.End);
        }""", """        var probe = new ReadPhaseProbe("success", "round-start", "read", "publish", "get-result", "advance", "round-end");
        var allocated = MeasureWarmSuspensionsWithoutCollection(Round, probe);
        Ensure(allocated == 0, $"successful suspended read/release must allocate 0 bytes, got {allocated}");

        void Round()
        {
            var read = reader.ReadAsync();
            probe.Record();
            fake.Publish();
            probe.Record();
            var result = read.GetAwaiter().GetResult();
            probe.Record();
            reader.AdvanceTo(result.Buffer.End);
            probe.Record();
        }""")
    code = edit_once(code, """        var consumed = 0;
        Action continuation = () =>
        {
            var result = current.GetAwaiter().GetResult();
            reader.AdvanceTo(result.Buffer.End);
            consumed++;
        };
        var allocated = MeasureWarmSuspensionsWithoutCollection(Round);""",
        """        var consumed = 0;
        var probe = new ReadPhaseProbe("registered", "round-start", "read", "register", "callback-entry",
            "get-result", "advance", "publish-return", "round-end");
        Action continuation = () =>
        {
            probe.Record();
            var result = current.GetAwaiter().GetResult();
            probe.Record();
            reader.AdvanceTo(result.Buffer.End);
            consumed++;
            probe.Record();
        };
        var allocated = MeasureWarmSuspensionsWithoutCollection(Round, probe);""")
    code = edit_once(code, """            current = reader.ReadAsync();
            Ensure(!current.IsCompleted, "the consumer must register before inner completion");
            current.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);
            fake.Publish();""",
        """            current = reader.ReadAsync();
            probe.Record();
            Ensure(!current.IsCompleted, "the consumer must register before inner completion");
            current.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(continuation);
            probe.Record();
            fake.Publish();
            probe.Record();""")
    code = edit_once(code,
        "private static long MeasureWarmSuspensionsWithoutCollection(Action round)",
        "private static long MeasureWarmSuspensionsWithoutCollection(Action round, ReadPhaseProbe probe)")
    code = edit_once(code, """        long allocated;
        long positiveBytes;
        try""",
        """        long allocated;
        long positiveBytes;
        long phaseBefore, phaseAfter, phaseProcessBefore, phaseProcessAfter;
        int phaseGen0, phaseGen1, phaseGen2;
        try""")
    code = edit_once(code, """            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
                round();
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;""",
        """            phaseGen0 = gen0;
            phaseGen1 = gen1;
            phaseGen2 = gen2;
            phaseProcessBefore = GC.GetTotalAllocatedBytes(precise: true);
            probe.Start();
            phaseBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10_000; i++)
            {
                probe.Record();
                round();
                probe.Record();
            }
            phaseAfter = GC.GetAllocatedBytesForCurrentThread();
            allocated = phaseAfter - phaseBefore;
            probe.Stop();
            phaseProcessAfter = GC.GetTotalAllocatedBytes(precise: true);""")
    code = edit_once(code,
        """        Ensure(positiveBytes >= 128, "the independent injected allocation must be visible");
        return allocated;""",
        """        probe.Write(phaseBefore, phaseAfter, phaseProcessBefore, phaseProcessAfter,
            phaseGen0, phaseGen1, phaseGen2, positiveBytes);
        Ensure(positiveBytes >= 128, "the independent injected allocation must be visible");
        return allocated;""")
    target.write_text(code)
    shutil.copyfile(HERE / "ReadPhaseProbe.cs", target.with_name("ReadPhaseProbe.cs"))
    (out / "test-overlay.diff").write_text(git(work, "diff", "--", str(TEST)) + "\n")
    shutil.copyfile(target.with_name("ReadPhaseProbe.cs"), out / "ReadPhaseProbe.cs")


def classify_suite(code, log):
    content = ANSI.sub("", log.read_text(errors="replace"))
    census = snapshot.test_receipt(log)
    if (not census or census["total"] != EXPECTED or census["skipped"] != 0 or
            census["failed"] + census["succeeded"] != EXPECTED):
        raise RuntimeError("incomplete full suite test census")
    failure_names = re.findall(r"(?m)^\s*(?:\d{4}-\d{2}-\d{2}T\S+\s+)?failed\s+(\w+)", content)
    amounts = {}
    for key, (_, error, _) in TARGETS.items():
        matches = re.findall(re.escape(error) + r"(\d+)", content)
        if matches:
            if len(set(matches)) != 1 or int(matches[0]) <= 0:
                raise RuntimeError("contradictory zero assertion evidence")
            amounts[key] = int(matches[0])
    names = {TARGETS[key][0] for key in amounts}
    if (len(amounts) != census["failed"] or set(failure_names) != names or
            (census["failed"] == 0 and code != 0) or (census["failed"] != 0 and code == 0)):
        raise RuntimeError("non-target failure, incomplete assertion or inconsistent exit")
    return {"exit": code, "tests": census, "allocationFailures": amounts,
            "historical98352": any(v == 98352 for v in amounts.values())}


def analyze_phase(data, key):
    boundaries = TARGETS[key][2]
    rounds = 10_000
    n = len(boundaries)
    values = data["samples"]
    before, after = data["threadBefore"], data["threadAfter"]
    if (data["name"] != key or data["rounds"] != rounds or tuple(data["boundaries"]) != boundaries or
            data["recorded"] != rounds*n or len(values) != rounds*n or data["wrongThread"] or
            data["overflow"] or data["positiveBytes"] < 128 or
            any(type(v) is not int or v < 0 for v in [before, *values, after])):
        raise RuntimeError("invalid exact phase ledger")
    all_values = [before, *values, after]
    if any(b < a for a, b in zip(all_values, all_values[1:])):
        raise RuntimeError("thread allocation counter decreased")
    totals = {name: 0 for name in ("inter-round", *boundaries[1:], "window-tail")}
    nonzero = {k: 0 for k in totals}
    events = []
    previous = before
    for i, value in enumerate(values):
        name = "inter-round" if i % n == 0 else boundaries[i % n]
        delta = value - previous
        totals[name] += delta
        if delta:
            nonzero[name] += 1
            events.append({"round": i // n, "phase": name, "bytes": delta})
        previous = value
    delta = after - previous
    totals["window-tail"] = delta
    if delta:
        nonzero["window-tail"] = 1
        events.append({"round": rounds, "phase": "window-tail", "bytes": delta})
    total = after - before
    if sum(totals.values()) != total:
        raise RuntimeError("phase sum did not reconcile exact original thread delta")
    # No offset subtraction. Process counter has other threads and a slightly
    # larger boundary; do not claim that an isolated large delta is one object.
    return {"threadBytes": total, "processBytes": data["processAfter"] - data["processBefore"],
            "phaseBytes": totals, "nonzeroIntervals": nonzero,
            "largestIntervals": sorted(events, key=lambda x: -x["bytes"])[:20],
            "intervalCount": len(events), "maxIntervalBytes": max((e["bytes"] for e in events), default=0),
            "historical98352": total == 98352}


def self_test():
    samples = [1000] * (10_000 * len(TARGETS["success"][2]))
    # Single 98352 counter jump in publication, known positive control.
    samples[2:] = [99_352] * (len(samples) - 2)
    data = dict(name="success", rounds=10_000, boundaries=TARGETS["success"][2],
                recorded=len(samples), samples=samples, wrongThread=False, overflow=False,
                positiveBytes=152, threadBefore=1000, threadAfter=99_352,
                processBefore=0, processAfter=98_352)
    r = analyze_phase(data, "success")
    if r["threadBytes"] != 98352 or r["phaseBytes"]["publish"] != 98352 or r["intervalCount"] != 1:
        raise RuntimeError("phase ledger self-test failed")
    try:
        analyze_phase(dict(data, wrongThread=True), "success")
    except RuntimeError:
        pass
    else:
        raise RuntimeError("accepted cross-thread ledger")
    print("read-phase self-tests passed", flush=True)


def execute(command, cwd, log, env):
    with log.open("w") as stream:
        return subprocess.run(command, cwd=cwd, env=env, stdout=stream,
                              stderr=subprocess.STDOUT, timeout=900).returncode


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tier", choices=("0", "1"), required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    parent = HERE.parent.relative_to(root)
    if (git(root, "status", "--porcelain") or git(root, "merge-base", PIN, head) != PIN or
            git(root, "diff", "--name-only", PIN, head, "--", "src", "test", "global.json",
                "Directory.Build.props", "Directory.Packages.props", str(parent / "qualification"),
                str(parent / "duration-window"), str(parent / "baseline-attribution"),
                str(parent / "residual-allocation"), str(parent / "long-window"))):
        raise RuntimeError("requires frozen product, tests and previous protocols")
    if (git(root, "rev-parse", f"{PIN}:{TEST}") != TEST_BLOB or
            git(root, "rev-parse", f"{PIN}:{PRODUCT}") != PRODUCT_BLOB or
            git(root, "rev-parse", f"{DEV}:{PRODUCT}") != PRODUCT_BLOB):
        raise RuntimeError("frozen fixture or shared dev reader identity mismatch")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, TESTINGPLATFORM_TELEMETRY_OPTOUT="1",
               TUNIT_MAX_PARALLEL_TESTS="8", DOTNET_TieredCompilation=args.tier)
    env.pop("SHARPLINK_READ_ALLOCATION_DIAGNOSTIC", None)
    env.pop("SHARPLINK_READ_PHASE_OUTPUT", None)
    report = {"status": "INCOMPLETE", "driver": head, "candidate": PIN, "dev": DEV,
              "tier": args.tier, "fixtureBlob": TEST_BLOB, "readerBlob": PRODUCT_BLOB,
              "order": ["original-1", "phase-1", "phase-2", "original-2",
                        "original-3", "phase-3", "phase-trace"],
              "runs": [], "note": "Diagnostic only; no waiver of strict-zero gates."}

    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    if execute(["dotnet", "--info"], root, out / "runtime.txt", env):
        return 1
    with tempfile.TemporaryDirectory(prefix="read-phase-attribution-") as tmp:
        tmp = Path(tmp)
        original, phase = tmp / "original", tmp / "phase"
        try:
            for work in (original, phase):
                subprocess.run(["git", "worktree", "add", "--detach", str(work), PIN], cwd=root, check=True)
            overlay(phase, out)
            for name, work in (("original", original), ("phase", phase)):
                if git(work, "diff", "--name-only", "HEAD", "--", "src"):
                    raise RuntimeError("production changed")
                if execute(["dotnet", "build", snapshot.UNIT, "-c", "Release"],
                           work, out / (name + "-build.log"), env):
                    print((out / (name + "-build.log")).read_text(errors="replace")[-12000:], flush=True)
                    return 1
            import hashlib
            report["binarySha256"] = {name: hashlib.sha256((work / snapshot.DLL).read_bytes()).hexdigest()
                                      for name, work in (("original", original), ("phase", phase))}
            save()

            tools = tmp / "tools"
            tool = tools / "dotnet-trace"
            tool_env = dict(env, DOTNET_ROLL_FORWARD="Major")
            if execute(["dotnet", "tool", "install", "dotnet-trace", "--tool-path", tools,
                        "--version", TRACE_VERSION], root, out / "install.log", env):
                return 1
            reader = tmp / "reader"
            shutil.copytree(HERE.parent / "qualification/read-trace", reader)
            shutil.copyfile(root / "global.json", reader / "global.json")
            if execute(["dotnet", "build", "ReadTrace.csproj", "-c", "Release"],
                       reader, out / "reader-build.log", env):
                return 1

            errors = False
            for name in report["order"]:
                traced = name == "phase-trace"
                instrumented = name.startswith("phase")
                work = phase if instrumented else original
                arm = out / name
                arm.mkdir()
                log = arm / "run.log"
                row = {"name": name, "instrumented": instrumented, "traced": traced}
                report["runs"].append(row)
                save()
                try:
                    child_env = dict(env)
                    if instrumented:
                        child_env["SHARPLINK_READ_PHASE_OUTPUT"] = str(arm)
                    command = ["dotnet", str(snapshot.DLL)]
                    if traced:
                        child_env.update(tool_env, SHARPLINK_READ_ALLOCATION_DIAGNOSTIC="1",
                                         SHARPLINK_READ_PHASE_OUTPUT=str(arm))
                        command = [tool, "collect", "--profile", "gc-verbose", "--providers",
                                   "SharpLink-ReadAllocationDiagnostic:0xffffffffffffffff:5",
                                   "--buffersize", "256", "--show-child-io", "--output",
                                   arm / "full.nettrace", "--"] + command
                    code = execute(command, work, log, child_env)
                    row["exit"] = code
                    # dotnet-trace may report its own exit rather than the
                    # child's exit. Full test census and target assertion are
                    # the independent child evidence; preserve collector code.
                    suite_code = code
                    if traced:
                        child = snapshot.test_receipt(log)
                        if child and child["failed"]:
                            suite_code = 2
                        elif code:
                            raise RuntimeError("trace collector failed after successful child")
                    row.update(classify_suite(suite_code, log))
                    row["collectorExit"] = code if traced else None
                    if instrumented:
                        row["phases"] = {}
                        for key in TARGETS:
                            raw = json.loads((arm / (key + ".phase.json")).read_text())
                            receipt = analyze_phase(raw, key)
                            row["phases"][key] = receipt
                            if receipt["threadBytes"] != row["allocationFailures"].get(key, 0):
                                raise RuntimeError("phase receipt disagrees with exact zero assertion")
                    if traced:
                        trace_summary = arm / "trace-summary.json"
                        reader_code = execute(["dotnet", reader / "bin/Release/net10.0/ReadTrace.dll",
                                               arm / "full.nettrace", trace_summary],
                                              root, arm / "reader.log", env)
                        row["readerExit"] = reader_code
                        if trace_summary.is_file():
                            trace_data = json.loads(trace_summary.read_text())
                            row["traceStatus"] = trace_data["status"]
                            row["traceEventsLost"] = trace_data["EventsLost"]
                            observed = sorted(w["End"]["ThreadBytes"] for w in trace_data["windows"]
                                if w["Start"]["Phase"] == "read-start" and w["End"] is not None)
                            expected = sorted(p["threadBytes"] for p in row["phases"].values())
                            row["traceReadThreadBytes"] = observed
                            if observed != expected:
                                raise RuntimeError("trace markers disagree with exact phase ledger")
                        if reader_code != 0 or not trace_summary.is_file():
                            raise RuntimeError("sampled trace incomplete")
                except Exception as error:
                    row["error"] = repr(error)
                    errors = True
                finally:
                    save()
                    print("read-phase", json.dumps(row), flush=True)
            reproduced = any(row.get("historical98352") for row in report["runs"])
            report["status"] = ("INCOMPLETE_DIAGNOSTIC" if errors else
                                "HISTORICAL_98352_REPRODUCED_REVIEW_REQUIRED" if reproduced else
                                "NO_HISTORICAL_REPRODUCTION_ROOT_CAUSE_OPEN")
            save()
            return 1 if errors else 0
        finally:
            for work in (phase, original):
                if work.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(work)], cwd=root, check=False)


if __name__ == "__main__":
    self_test()
    if sys.argv[1:] != ["--self-test"]:
        raise SystemExit(main())
