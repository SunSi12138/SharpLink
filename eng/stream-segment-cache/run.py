#!/usr/bin/env python3
"""Exact-source shared-segment-cache allocation experiment; GitHub Actions only."""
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
PROBE = Path("eng/stream-segment-cache")
RUNTIME = Path("src/SharpLink.Runtime/PooledAsyncStreamDispatcher.cs")
BASELINE = "59c7ad57025e4058e15e40edf1f0412cf2d6f7a7"
ENV = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_gcServer="0",
           DOTNET_CLI_TELEMETRY_OPTOUT="1")
CASES = {"first-use-257", "empty-driver", "held-crossing", "lifecycle-16",
         "lifecycle-65", "lifecycle-257", "cold-cache-257",
         "saturated-32x4096", "concurrent-16x257"}
WORKLOAD_KEYS = ("SuccessfulOperations", "Items", "Streams", "SegmentExpansions",
                 "SegmentRecycles", "RetainedCapacity", "PeakCapacity",
                 "CreditedBytes", "PhysicalReturns", "WarmupStreams", "WarmupItems")


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run(command, cwd, log):
    with log.open("w") as output:
        result = subprocess.run(command, cwd=cwd, env=ENV, stdout=output,
                                stderr=subprocess.STDOUT, text=True, timeout=900)
    if result.returncode:
        raise RuntimeError(f"exit {result.returncode}: {command!r}; see {log}")


def git(*args, cwd=ROOT):
    return subprocess.check_output(["git", *args], cwd=cwd, text=True).strip()


def instrument(tree, evidence):
    # Hash every pristine runtime .cs file, including the candidate's additional
    # partial/cache/budget files. No runtime source is copied between A and B.
    tracked = git("ls-files", "src/SharpLink.Runtime", cwd=tree).splitlines()
    pristine = {name: digest(tree / name) for name in tracked if name.endswith(".cs")}
    path = tree / RUNTIME
    source = path.read_text()
    enqueue_start = source.index("private void Enqueue(")
    dequeue_start = source.index("private bool TryDequeueCore(")
    enqueue_anchor = "            Volatile.Write(ref segment.Next, next);"
    dequeue_anchor = "                Volatile.Write(ref segment.Published, 0);"
    enqueue_at = source.index(enqueue_anchor, enqueue_start)
    dequeue_at = source.index(dequeue_anchor, dequeue_start)
    insertions = (
        (enqueue_at, "            Interlocked.Increment(ref EvidenceSegmentExpansions);\n"),
        (dequeue_at, "                Interlocked.Increment(ref EvidenceSegmentRecycles);\n"),
    )
    for offset, text in sorted(insertions, reverse=True):
        source = source[:offset] + text + source[offset:]
    creation = "internal readonly T[] Items = new T[capacity];"
    if source.count(creation) != 1:
        raise RuntimeError("The exact segment-construction instrumentation anchor changed")
    source = source.replace(creation, "internal readonly T[] Items = EvidenceCreateItems(capacity);")
    path.write_text(source)
    helper = tree / "src/SharpLink.Runtime/PooledAsyncStreamDispatcher.AllocationEvidence.cs"
    shutil.copy2(ROOT / PROBE / "Instrumentation.cs.txt", helper)
    destination = tree / PROBE
    destination.mkdir(parents=True, exist_ok=True)
    for name in ("Probe.csproj", "Program.cs"):
        shutil.copy2(ROOT / PROBE / name, destination / name)
    patch = git("diff", "--", "src/SharpLink.Runtime", cwd=tree)
    helper_diff = subprocess.run(
        ["git", "diff", "--no-index", "/dev/null", str(helper)],
        cwd=tree, text=True, capture_output=True, check=False)
    if helper_diff.returncode != 1:
        raise RuntimeError("The new evidence overlay diff was not captured")
    (evidence / "instrumentation.patch").write_text(patch + "\n" + helper_diff.stdout)
    return {
        "pristineRuntimeSourceSha256": pristine,
        "instrumentedRuntimeSourceSha256": {
            name: digest(tree / name) for name in pristine},
        "runtimeOverlaySha256": digest(helper),
        "probeSourceSha256": digest(destination / "Program.cs"),
        "probeProjectSha256": digest(destination / "Probe.csproj"),
        "instrumentationPatchSha256": digest(evidence / "instrumentation.patch"),
    }


def load_rows(path):
    data = json.loads(path.read_text())
    rows = {row["Case"]: row for row in data["rows"]}
    if set(rows) != CASES or len(data["rows"]) != len(CASES):
        raise RuntimeError(f"Wrong case census in {path}")
    for row in rows.values():
        if row["SuccessfulOperations"] <= 0:
            raise RuntimeError("An allocation row has no successful operations")
        if row["Items"] != row["CreditedBytes"] or row["Streams"] != row["PhysicalReturns"]:
            raise RuntimeError("Item/credit or stream/physical-return counts differ")
    return data, rows


def total(row, counter="ProcessBytes"):
    return row["ActiveWindow"][counter] + row["ReturnWindow"][counter]


def zero(row):
    return row["ActiveWindow"]["ProcessBytes"] == 0 and row["ActiveWindow"]["ThreadBytes"] == 0


def signature(row):
    # Warmup/first-use costs are preserved as raw windows. They are not silently
    # subtracted, nor required to be identical for a warm steady-state claim.
    return (row["ActiveWindow"], row["ReturnWindow"], row["WorkerThreadBytes"],
            row["SegmentCreations"], *(row[key] for key in WORKLOAD_KEYS))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", default=BASELINE)
    parser.add_argument("--candidate", default="HEAD")
    parser.add_argument("--out", default="artifacts/stream-segment-cache")
    args = parser.parse_args()
    if os.environ.get("GITHUB_ACTIONS") != "true":
        raise SystemExit("Allocation evidence is intentionally restricted to GitHub Actions.")
    output = Path(args.out).resolve()
    output.mkdir(parents=True, exist_ok=True)
    summary = {"schema": 2, "status": "INCOMPLETE", "scope": "dispatcher allocation only",
               "baseline": git("rev-parse", args.baseline + "^{commit}"),
               "candidate": git("rev-parse", args.candidate + "^{commit}"), "runs": []}
    (output / "host.json").write_text(json.dumps({
        "platform": platform.platform(), "machine": platform.machine(),
        "cpuCount": os.cpu_count(), "runId": os.environ.get("GITHUB_RUN_ID"),
        "runAttempt": os.environ.get("GITHUB_RUN_ATTEMPT"),
        "processor": platform.processor(), "environment": {
            key: ENV[key] for key in ("DOTNET_TieredCompilation", "DOTNET_gcServer")},
    }, indent=2))
    artifacts = ("Instrumentation.cs.txt", "Program.cs", "Probe.csproj", "run.py")
    for name in artifacts:
        shutil.copy2(ROOT / PROBE / name, output / name)
    summary["harnessSha256"] = {name: digest(output / name) for name in artifacts}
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
                              instrumentation="identical three Interlocked counters and partial-class overlay",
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
                    "processBytes": total(row), "threadBytes": total(row, "ThreadBytes"),
                    "workerThreadBytes": row["WorkerThreadBytes"],
                    "warmupProcessBytes": row["WarmupWindow"]["ProcessBytes"],
                    "operations": row["SuccessfulOperations"], "items": row["Items"],
                    "streams": row["Streams"], "recycles": row["SegmentRecycles"],
                    "segmentCreations": row["SegmentCreations"],
                    "cacheAfter": row["CacheAfter"],
                    "injectedObjects": row["InjectedObjects"]}), flush=True)
            return rows

        # Two real A/A pairs; noisy cases stay visible and become INCONCLUSIVE.
        # Both A and B already contain the node-free P01 implementation.
        aa = [sample(f"aa-{index}", "A") for index in range(4)]
        summary["aaPairsStableByCase"] = {
            case: [signature(aa[2 * pair][case]) == signature(aa[2 * pair + 1][case])
                   for pair in range(2)] for case in sorted(CASES)}
        aa_stable = {case: all(signature(aa[0][case]) == signature(observation[case])
                               for observation in aa[1:]) for case in sorted(CASES)}
        summary["aaStableByCase"] = aa_stable
        if any(not zero(rows["empty-driver"]) for rows in aa):
            raise RuntimeError("The no-work driver allocates; no constant is subtracted")

        positive = sample("positive-control", "B", inject=True)
        control = positive["held-crossing"]
        detected = (control["InjectedObjects"] == control["Items"] and
                    control["ActiveWindow"]["ProcessBytes"] >= 64 * control["InjectedObjects"] and
                    control["ActiveWindow"]["ThreadBytes"] >= 64 * control["InjectedObjects"])
        summary["positiveControlRejectedByZeroGate"] = detected
        if not detected:
            raise RuntimeError("Injected allocations escaped the strict zero-allocation gate")

        pairs = []
        all_observations = []
        for pair in range(4):
            observations = {}
            for arm in (("A", "B") if pair % 2 == 0 else ("B", "A")):
                observations[arm] = sample(f"ab-{pair}-{arm}", arm)
            for arm, rows in observations.items():
                if not zero(rows["empty-driver"]):
                    raise RuntimeError(f"The {arm} no-work driver allocates; no subtraction is allowed")
            comparisons = {}
            for case in sorted(CASES):
                a, b = observations["A"][case], observations["B"][case]
                for key in WORKLOAD_KEYS:
                    if a[key] != b[key]:
                        raise RuntimeError(f"A/B workload mismatch: {case}/{key}")
                if case != "empty-driver" and not b["CacheAfter"]["HasSharedCache"]:
                    raise RuntimeError("Candidate cache evidence API was not present")
                delta = total(b) - total(a)
                comparisons[case] = {
                    "baselineProcessBytes": total(a), "candidateProcessBytes": total(b),
                    "candidateMinusBaselineBytes": delta,
                    "successfulOperations": a["SuccessfulOperations"],
                    "bytesPerOperationDelta": delta / a["SuccessfulOperations"],
                    "items": a["Items"], "streams": a["Streams"],
                    "bytesPerItemDelta": delta / a["Items"] if a["Items"] else None,
                    "bytesPerStreamDelta": delta / a["Streams"] if a["Streams"] else None,
                    "baselineSegmentCreations": a["SegmentCreations"],
                    "candidateSegmentCreations": b["SegmentCreations"],
                }
            pairs.append(comparisons)
            all_observations.append(observations)
            print("PAIR " + json.dumps({"pair": pair, "candidateMinusBaseline": comparisons}), flush=True)
        summary["pairedDifferences"] = pairs
        verdicts = {}
        for case in sorted(CASES):
            differences = [pair[case]["candidateMinusBaselineBytes"] for pair in pairs]
            stable = (aa_stable[case] and len(set(differences)) == 1 and
                      all(signature(aa[0][case]) == signature(observation["A"][case])
                          for observation in all_observations) and
                      all(signature(all_observations[0][arm][case]) == signature(observation[arm][case])
                          for arm in ("A", "B") for observation in all_observations))
            verdict = ("IMPROVED" if differences[0] < 0 else "REGRESSED" if differences[0] > 0
                       else "UNCHANGED") if stable else "INCONCLUSIVE"
            verdicts[case] = {"status": verdict, "aaStable": aa_stable[case],
                              "pairedProcessByteDifferences": differences,
                              "candidateSegmentCreations": [observation["B"][case]["SegmentCreations"]
                                                            for observation in all_observations]}
        summary["caseVerdicts"] = verdicts
        summary["heldCrossingBothArmsExactlyZero"] = all(
            zero(observation[arm]["held-crossing"]) for observation in all_observations for arm in ("A", "B"))
        summary["warm257CandidateNoNewSegments"] = all(
            observation["B"]["lifecycle-257"]["SegmentCreations"] == 0 for observation in all_observations)
        summary["status"] = "COMPLETE"
        summary["qualification"] = (
            "Pristine correctness is a separate CI step. Only individually stable A/A and A/B cases "
            "support precise allocation differences; noisy rows remain INCONCLUSIVE without subtraction. "
            "First-use, cold-cache and all warmup windows are retained. Concurrent allocations include "
            "all process activity during the window; worker-thread bytes are attribution only. "
            "Cache payload accounting excludes metadata and is not a heap/RSS measurement. "
            "No throughput, P99, pending-wait, wire-codec, AOT or end-to-end RPC claim follows.")
        return 0
    except (RuntimeError, subprocess.SubprocessError, OSError, ValueError) as error:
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
