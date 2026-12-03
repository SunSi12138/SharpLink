#!/usr/bin/env python3
"""C03 independent synchronous guard with longer fixed windows; no rerun of pending AB/BA.

This is a directional same-host qualification, not a strict 0GC or release gate.
A/A failure prevents the corresponding A/B. Preserve every receipt, including failures.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

BASELINE = "48c621b6f1fa30dd0795160cce4d550ca41bab1b"
PRODUCT_CANDIDATE = "7aa4a5953a2c476c97d236092cc5d162bb132de8"
REPEATS = 6
RUNNER = Path("test/SharpLink.Benchmarks/RpcAllocationBaselineRunner.cs")
FIXTURE = Path("test/SharpLink.Benchmarks/RpcAllocationBaselineFixture.cs")
HARNESS_FILES = (RUNNER, FIXTURE)
PROJECT = Path("test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj")
BIN = Path("test/SharpLink.Benchmarks/bin/Release/net10.0")
DLL = BIN / "SharpLink.Benchmarks.dll"
ALLOCATION_NOISE = 8.0
MINIMUM_SAVING = 24.0
TIMING_BAND = 0.03


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def run(cmd, cwd, log, env=None):
    with log.open("w") as stream:
        return subprocess.run(cmd, cwd=cwd, stdout=stream, stderr=subprocess.STDOUT,
                              env=env, check=True)


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def collect(report, pending):
    if report["receipt"] != "PASS" or report["error"] is not None:
        raise RuntimeError("M01 correctness/physical drain/positive-control receipt failed")
    samples = report["samples"]
    if not samples or not all(s["valid"] for s in samples):
        raise RuntimeError("invalid or missing raw windows")
    rpc = [s for s in samples if s["kind"] == "rpc"]
    if not rpc:
        raise RuntimeError("no RPC windows")
    longest = max(s["requested"] for s in rpc)
    windows = [s for s in rpc if s["requested"] == longest]
    if len(windows) < 2:
        raise RuntimeError("missing independent long-window measurements")
    for s in windows:
        if s["initial"]["serverBindingUsers"] != 0 or s["final"]["serverBindingUsers"] != 0:
            raise RuntimeError("original server binding borrower did not drain")
        if s["completed"] != s["requested"] or s["elapsedSeconds"] <= 0 or s["processCpuTicks"] <= 0:
            raise RuntimeError("bad completed count or timing")
        h = s["handlerCounts"]
        expected = s["completed"] if pending else 0
        if h["calls"] != s["completed"] or any(h[k] != expected for k in ("registered", "published", "consumed")):
            raise RuntimeError("handler suspension proof mismatch")
    count = sum(s["completed"] for s in windows)
    return {
        "completed": count,
        "bytesPerRpc": sum(s["totalBytes"] for s in windows) / count,
        "qps": count / sum(s["elapsedSeconds"] for s in windows),
        "cpuUsPerRpc": sum(s["processCpuTicks"] for s in windows) / (10 * count),
        "allocationWindows": [s["totalBytes"] / s["completed"] for s in windows],
        "clientPendingObserved": sum(s["clientPendingObserved"] for s in windows),
        "strictZero": report["strictZero"],
    }


def aa(a, b):
    windows = a["allocationWindows"] + b["allocationWindows"]
    return {
        "allocationSpread": max(windows) - min(windows),
        "qpsRatio": b["qps"] / a["qps"],
        "cpuRatio": b["cpuUsPerRpc"] / a["cpuUsPerRpc"],
    }


def aa_ok(r):
    return (r["allocationSpread"] <= ALLOCATION_NOISE and
            abs(r["qpsRatio"] - 1) <= TIMING_BAND and
            abs(r["cpuRatio"] - 1) <= TIMING_BAND)


def ab(a, b):
    return {
        "savedBytes": a["bytesPerRpc"] - b["bytesPerRpc"],
        "qpsRatio": b["qps"] / a["qps"],
        "cpuRatio": b["cpuUsPerRpc"] / a["cpuUsPerRpc"],
    }


def ab_ok(r, pending):
    return ((r["savedBytes"] > MINIMUM_SAVING if pending else r["savedBytes"] >= -ALLOCATION_NOISE)
            and r["qpsRatio"] >= 1 - TIMING_BAND
            and r["cpuRatio"] <= 1 + TIMING_BAND)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--concurrency", type=int, choices=(1, 8), default=8)
    args = parser.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain"):
        raise RuntimeError("candidate checkout must be clean")
    # The previously tested product and M01 fixture must be byte-identical.
    if git(root, "diff", "--name-only", PRODUCT_CANDIDATE, "--", "src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json"):
        raise RuntimeError("guard changed the previously tested product or benchmark")
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    report = {"baseline": BASELINE, "candidate": head, "productCandidate": PRODUCT_CANDIDATE, "runnerSha256": digest(root / RUNNER), "fixtureSha256": digest(root / FIXTURE),
              "concurrency": args.concurrency, "perWorker": 8192, "repeats": REPEATS,
              "thresholds": {"aaSpreadB": ALLOCATION_NOISE, "minSavingB": MINIMUM_SAVING,
                             "timingBand": TIMING_BAND},
              "timingBoundary": "M01 start to enumerated drained including original binding borrowers; process-wide CPU",
              "status": "INCOMPLETE", "profiles": []}

    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")

    save()
    if hasattr(os, "sched_getaffinity"):
        allowed = sorted(os.sched_getaffinity(0))
        chosen = allowed[:4]
        os.sched_setaffinity(0, chosen)
        report["affinity"] = {"available": allowed, "used": chosen}
        report["cpuTopology"] = {str(cpu): {name: (Path(f"/sys/devices/system/cpu/cpu{cpu}/topology") / name).read_text().strip()
                                            for name in ("physical_package_id", "core_id", "thread_siblings_list")
                                            if (Path(f"/sys/devices/system/cpu/cpu{cpu}/topology") / name).exists()}
                                 for cpu in chosen}
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    if shutil.which("lscpu"):
        run(["lscpu"], root, out / "cpu.txt")
    with tempfile.TemporaryDirectory(prefix="sharplink-c03-") as temp:
        baseline = Path(temp) / "baseline"
        subprocess.run(["git", "worktree", "add", "--detach", str(baseline), BASELINE], cwd=root, check=True)
        try:
            # Only identical benchmark instrumentation is overlaid onto A. Product files are untouched.
            for file in HARNESS_FILES:
                shutil.copy2(root / file, baseline / file)
            (out / "baseline-harness.diff").write_text(git(baseline, "diff", "--", *(str(f) for f in HARNESS_FILES)) + "\n")
            if set(git(baseline, "diff", "--name-only").splitlines()) != {str(f) for f in HARNESS_FILES}:
                raise RuntimeError("unexpected baseline source modification")
            roots = {"A": baseline, "B": root}
            report["binarySha256"] = {}
            for label, directory in roots.items():
                run(["dotnet", "build", str(PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"],
                    directory, out / f"build-{label}.log", env)
                report["binarySha256"][label] = {
                    dll.name: digest(dll) for dll in (directory / BIN).glob("SharpLink*.dll")}
                if "SharpLink.Server.dll" not in report["binarySha256"][label]:
                    raise RuntimeError("server binary missing")
            save()

            # The original pending experiment passed; it is not reopened.
            for profile in ("sync-timed",):
                pending = profile == "pending-timed"
                record = {"profile": profile, "status": "INCOMPLETE", "windows": {}}
                report["profiles"].append(record)
                save()

                def window(name, arm):
                    raw = out / f"{profile}-{name}-{arm}.json"
                    run(["dotnet", str(DLL), "--rpc-allocation-baseline", "--profile", profile,
                         "--concurrency", str(args.concurrency), "--per-worker", "8192",
                         "--repeats", str(REPEATS), "--output", str(raw)],
                        roots[arm], raw.with_suffix(".log"), env)
                    data = collect(json.loads(raw.read_text()), pending)
                    if len(data["allocationWindows"]) != REPEATS:
                        raise RuntimeError("missing fixed long windows")
                    record["windows"][name] = data
                    save()
                    print(profile, name, data, flush=True)
                    return data

                aa_result = aa(window("AA1", "A"), window("AA2", "A"))
                record["AA"] = aa_result
                if not aa_ok(aa_result):
                    record["status"] = report["status"] = "INCONCLUSIVE_AA"
                    save()
                    return 2
                ab_result = ab(window("AB-A", "A"), window("AB-B", "B"))
                record["AB"] = ab_result
                if not ab_ok(ab_result, pending):
                    record["status"] = report["status"] = "STOP_AB"
                    save()
                    return 3
                b, a = window("BA-B", "B"), window("BA-A", "A")
                record["BA"] = ab(a, b)
                if not ab_ok(record["BA"], pending):
                    record["status"] = report["status"] = "STOP_BA"
                    save()
                    return 3
                record["status"] = "DIRECTIONAL_PASS"
                save()
            report["status"] = "SYNC_GUARD_DIRECTIONAL_PASS_NOT_MERGE_QUALIFICATION"
            save()
            return 0
        finally:
            subprocess.run(["git", "worktree", "remove", "--force", str(baseline)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
