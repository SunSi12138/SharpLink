#!/usr/bin/env python3
"""Exact-source A/A then A/B dispatcher allocation evidence; run only in Actions."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys


ROOT = Path(__file__).resolve().parents[2]
PROBE = Path("eng/stream-segment-allocation")
RUNTIME = Path("src/SharpLink.Runtime/PooledAsyncStreamDispatcher.cs")
BASELINE = "008489317b8e1744440845c32dc329176043d140"
ENV = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_gcServer="0",
           DOTNET_CLI_TELEMETRY_OPTOUT="1")


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run(command, cwd, log):
    with log.open("w") as output:
        result = subprocess.run(command, cwd=cwd, env=ENV, stdout=output,
                                stderr=subprocess.STDOUT, text=True, timeout=600)
    if result.returncode:
        raise RuntimeError(f"exit {result.returncode}: {command!r}; see {log}")


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()


def instrument(tree, evidence):
    # Identical source-local increments; no production test hook or per-object
    # field is introduced. Neither source snapshot is replaced with the other.
    path = tree / RUNTIME
    source = path.read_text()
    enqueue_start = source.index("private void Enqueue(")
    dequeue_start = source.index("private bool TryDequeueCore(")
    enqueue_anchor = "            Volatile.Write(ref segment.Next, next);"
    dequeue_anchor = "                Volatile.Write(ref segment.Published, 0);"
    enqueue_at = source.index(enqueue_anchor, enqueue_start)
    dequeue_at = source.index(dequeue_anchor, dequeue_start)
    insertions = (
        (enqueue_at, "            EvidenceSegmentExpansions++;\n"),
        (dequeue_at, "                EvidenceSegmentRecycles++;\n"),
    )
    for offset, text in sorted(insertions, reverse=True):
        source = source[:offset] + text + source[offset:]
    path.write_text(source)
    helper = tree / "src/SharpLink.Runtime/PooledAsyncStreamDispatcher.AllocationEvidence.cs"
    shutil.copy2(ROOT / PROBE / "Instrumentation.cs.txt", helper)
    destination = tree / PROBE
    destination.mkdir(parents=True, exist_ok=True)
    for name in ("Probe.csproj", "Program.cs"):
        shutil.copy2(ROOT / PROBE / name, destination / name)
    patch = subprocess.check_output(["git", "diff", "--", str(RUNTIME)], cwd=tree, text=True)
    (evidence / "instrumentation.patch").write_text(patch)
    return {
        "instrumentedRuntimeSourceSha256": digest(path),
        "runtimeOverlaySha256": digest(helper),
        "probeSourceSha256": digest(destination / "Program.cs"),
        "probeProjectSha256": digest(destination / "Probe.csproj"),
        "instrumentationPatchSha256": digest(evidence / "instrumentation.patch"),
    }


def load_rows(path):
    data = json.loads(path.read_text())
    rows = {row["Case"]: row for row in data["rows"]}
    expected = {"empty-driver", "held-crossing", "lifecycle-16", "lifecycle-65",
                "lifecycle-257", "cold-dispatcher-warm-type"}
    if set(rows) != expected:
        raise RuntimeError(f"Wrong case census in {path}")
    for row in rows.values():
        if row["SuccessfulOperations"] <= 0:
            raise RuntimeError("An allocation row has no successful operations")
    return data, rows


def allocation_signature(rows):
    return {
        case: (row["ActiveWindow"], row["ReturnWindow"], row["SuccessfulOperations"],
               row["Items"], row["Streams"], row["SegmentExpansions"], row["SegmentRecycles"],
               row["RetainedCapacity"], row["PeakCapacity"])
        for case, row in rows.items()
    }


def zero(row):
    return row["ActiveWindow"]["ProcessBytes"] == 0 and row["ActiveWindow"]["ThreadBytes"] == 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", default=BASELINE)
    parser.add_argument("--candidate", default="HEAD")
    parser.add_argument("--out", default="artifacts/stream-segment-allocation")
    args = parser.parse_args()
    if os.environ.get("GITHUB_ACTIONS") != "true":
        raise SystemExit("Allocation evidence is intentionally restricted to GitHub Actions.")
    output = Path(args.out).resolve()
    output.mkdir(parents=True, exist_ok=True)
    summary = {"schema": 1, "status": "INCOMPLETE", "scope": "dispatcher allocation only",
               "baseline": git("rev-parse", args.baseline + "^{commit}"),
               "candidate": git("rev-parse", args.candidate + "^{commit}"), "runs": []}
    (output / "host.json").write_text(json.dumps({
        "platform": platform.platform(), "machine": platform.machine(),
        "cpuCount": os.cpu_count(), "runId": os.environ.get("GITHUB_RUN_ID"),
        "runAttempt": os.environ.get("GITHUB_RUN_ATTEMPT"),
        "processor": platform.processor(), "environment": {
            key: ENV[key] for key in ("DOTNET_TieredCompilation", "DOTNET_gcServer")},
    }, indent=2))
    shutil.copy2(ROOT / PROBE / "Instrumentation.cs.txt", output / "Instrumentation.cs.txt")
    shutil.copy2(ROOT / PROBE / "Program.cs", output / "Program.cs")
    shutil.copy2(ROOT / PROBE / "Probe.csproj", output / "Probe.csproj")
    shutil.copy2(ROOT / PROBE / "run.py", output / "run.py")
    summary["harnessSha256"] = {name: digest(output / name)
                                for name in ("Program.cs", "Probe.csproj", "run.py", "Instrumentation.cs.txt")}
    run(["dotnet", "--info"], ROOT, output / "dotnet-info.txt")
    if Path("/proc/cpuinfo").exists():
        shutil.copy2("/proc/cpuinfo", output / "cpuinfo.txt")
    try:
        trees = {}
        for label, sha in (("A", summary["baseline"]), ("B", summary["candidate"])):
            evidence = output / label
            evidence.mkdir()
            tree = output / ("tree-" + label)
            run(["git", "worktree", "add", "--detach", str(tree), sha], ROOT, evidence / "checkout.log")
            identities = instrument(tree, evidence)
            identities.update(sourceCommit=sha,
                              sourceTree=git("rev-parse", sha + "^{tree}"),
                              instrumentation="identical two counter increments and partial-class overlay",
                              pristineBinary=False)
            run(["dotnet", "build", str(PROBE / "Probe.csproj"), "-c", "Release", "-v", "minimal"],
                tree, evidence / "build.log")
            binary = tree / PROBE / "bin/Release/net10.0/SharpLink.UnitTests.dll"
            identities["probeDllSha256"] = digest(binary)
            identities["runtimeDllSha256"] = digest(binary.parent / "SharpLink.Runtime.dll")
            (evidence / "identities.json").write_text(json.dumps(identities, indent=2))
            trees[label] = (tree, binary, identities)
        for key in ("runtimeOverlaySha256", "probeSourceSha256", "probeProjectSha256"):
            if trees["A"][2][key] != trees["B"][2][key]:
                raise RuntimeError("The two arms do not use the same measurement overlay")

        def sample(name, arm, inject=False):
            tree, binary, _ = trees[arm]
            path = output / (name + ".json")
            run(["dotnet", str(binary), str(path), "inject" if inject else "normal"],
                tree, output / (name + ".log"))
            metadata, rows = load_rows(path)
            summary["runs"].append({"name": name, "arm": arm, "sourceCommit": summary[
                "baseline" if arm == "A" else "candidate"], "raw": path.name})
            for key in ("runtime", "runtimeVersion", "os", "architecture", "serverGc", "gcLatencyMode"):
                previous = summary.setdefault("runtime", {}).setdefault(key, metadata[key])
                if previous != metadata[key]:
                    raise RuntimeError(f"Runtime mismatch: {key}")
            for case, row in rows.items():
                print("RAW " + json.dumps({"sample": name, "arm": arm, "case": case,
                    "activeProcessBytes": row["ActiveWindow"]["ProcessBytes"],
                    "returnProcessBytes": row["ReturnWindow"]["ProcessBytes"],
                    "activeThreadBytes": row["ActiveWindow"]["ThreadBytes"],
                    "returnThreadBytes": row["ReturnWindow"]["ThreadBytes"],
                    "operations": row["SuccessfulOperations"], "items": row["Items"],
                    "streams": row["Streams"], "recycles": row["SegmentRecycles"],
                    "injectedObjects": row["InjectedObjects"]}), flush=True)
            return rows

        # A/A is a real repeated baseline, not a copy of a previous output.
        aa = [sample(f"aa-{index}", "A") for index in range(4)]
        for pair in range(2):
            if allocation_signature(aa[pair * 2]) != allocation_signature(aa[pair * 2 + 1]):
                summary["status"] = "INCONCLUSIVE"
                raise RuntimeError("A/A allocation windows differ; inspect raw samples before any A/B claim")
        if any(not zero(rows["empty-driver"]) for rows in aa):
            summary["status"] = "INCONCLUSIVE"
            raise RuntimeError("The no-work driver allocates; no constant is subtracted")
        if any(zero(rows["held-crossing"]) for rows in aa):
            raise RuntimeError("The baseline did not expose its known segment-node allocation")

        positive = sample("positive-control", "B", inject=True)
        control = positive["held-crossing"]
        detected = (not zero(control) and control["InjectedObjects"] == control["Items"] and
                    control["ActiveWindow"]["ProcessBytes"] >= 64 * control["InjectedObjects"] and
                    control["ActiveWindow"]["ThreadBytes"] >= 64 * control["InjectedObjects"])
        summary["positiveControlRejectedByZeroGate"] = detected
        if not detected:
            raise RuntimeError("Injected allocations escaped the strict zero-allocation gate")

        pairs = []
        for pair in range(4):
            observations = {}
            for arm in (("A", "B") if pair % 2 == 0 else ("B", "A")):
                observations[arm] = sample(f"ab-{pair}-{arm}", arm)
            for arm, rows in observations.items():
                if not zero(rows["empty-driver"]):
                    summary["status"] = "INCONCLUSIVE"
                    raise RuntimeError(f"The {arm} no-work driver allocates; no subtraction is allowed")
            if not zero(observations["B"]["held-crossing"]):
                summary["status"] = "INCONCLUSIVE"
                raise RuntimeError("Candidate retained crossing is not exactly zero; inspect attribution")
            comparisons = {}
            for case in observations["A"]:
                a, b = observations["A"][case], observations["B"][case]
                for key in ("SuccessfulOperations", "Items", "Streams", "SegmentExpansions",
                            "SegmentRecycles", "RetainedCapacity", "PeakCapacity", "CreditedBytes",
                            "PhysicalReturns"):
                    if a[key] != b[key]:
                        raise RuntimeError(f"A/B workload mismatch: {case}/{key}")
                delta = (b["ActiveWindow"]["ProcessBytes"] + b["ReturnWindow"]["ProcessBytes"] -
                         a["ActiveWindow"]["ProcessBytes"] - a["ReturnWindow"]["ProcessBytes"])
                comparisons[case] = {
                    "candidateMinusBaselineBytes": delta,
                    "successfulOperations": a["SuccessfulOperations"],
                    "bytesPerOperationDelta": delta / a["SuccessfulOperations"],
                    "items": a["Items"], "streams": a["Streams"],
                    "bytesPerItemDelta": delta / a["Items"] if a["Items"] else None,
                    "bytesPerStreamDelta": delta / a["Streams"] if a["Streams"] else None,
                }
            pairs.append(comparisons)
            print("PAIR " + json.dumps({"pair": pair, "candidateMinusBaseline": comparisons}), flush=True)
        summary["pairedDifferences"] = pairs
        summary["status"] = "PASS"
        summary["qualification"] = (
            "Zero managed allocation verified only for the instrumented, warm, synchronous, "
            "single-worker held-crossing window. Lifecycle, cold and shrink rows include all "
            "observed costs. This is not an RPC, concurrency, latency or throughput qualification.")
        return 0
    except (RuntimeError, subprocess.SubprocessError, OSError, ValueError) as error:
        if summary["status"] == "INCOMPLETE":
            summary["status"] = "FAILED"
        summary["error"] = str(error)
        print(str(error), file=sys.stderr)
        return 1
    finally:
        (output / "summary.json").write_text(json.dumps(summary, indent=2))
        print(json.dumps({"status": summary["status"], "baseline": summary["baseline"],
                          "candidate": summary["candidate"], "summary": str(output / "summary.json")}))


if __name__ == "__main__":
    sys.exit(main())
