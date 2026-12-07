#!/usr/bin/env python3
"""D03 final review on one exact upstream revision; no historical gate waivers."""
import argparse
import json
import math
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "duration-window"))
import run_duration as duration
import run_matrix as matrix
import run_paired as paired
import run_snapshot_diagnostic as snapshot

DEV = "a5bd951c4dd72d4306ecc2f362c1db0bb12845c2"
CANDIDATE = "09744dd8de6fa1cc6d385fcb994a755d8be5ed97"
HISTORICAL = "b8a8df99d0df7d549b6c9bae7baad3d1919cfc42"
SCHEDULER = "src/SharpLink.Abstractions/UnaryInterceptorDeadlineScheduler.cs"
R7_SCHEDULER_BLOB = "b00799f79acd5b34967d2135805aecd8a359be58"
R8_SCHEDULER_BLOB = "732ebf66fda641610a69a52ba00106905e7a3570"
ORDER = ("PILOT-A", "PILOT-B", "AA1", "AA2", "AB-A", "AB-B", "BA-B", "BA-A")
EXPECTED_UNIT = 2409
EXPECTED_INTEGRATION = 773


def frozen_root():
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = paired.git(root, "rev-parse", "HEAD")
    prior = HERE.parent.relative_to(root)
    frozen = ["src", "test", "global.json", "Directory.Build.props", "Directory.Packages.props",
              *[str(prior / name) for name in (
                  "run_paired.py", "run_trace.py", "trace-reader", "qualification",
                  "long-window", "duration-window", "baseline-attribution",
                  "residual-allocation", "read-phase-attribution")]]
    if (paired.git(root, "status", "--porcelain") or
            paired.git(root, "merge-base", CANDIDATE, head) != CANDIDATE or
            paired.git(root, "merge-base", DEV, CANDIDATE) != DEV or
            paired.git(root, "merge-base", HISTORICAL, CANDIDATE) != HISTORICAL or
            paired.git(root, "diff", "--name-only", CANDIDATE, head, "--", *frozen)):
        raise RuntimeError("requires exact integrated product and frozen historical measurement inputs")
    if paired.git(root, "diff", "--name-only", DEV, CANDIDATE, "--", "src").splitlines() != paired.PRODUCT_FILES:
        raise RuntimeError("unexpected D03 production scope")
    if paired.git(root, "diff", "--name-only", matrix.R7_PIN, matrix.PIN, "--", "src") != SCHEDULER:
        raise RuntimeError("historical R7/R8 difference is not scheduler-only")
    for revision, blob in ((matrix.R7_PIN, R7_SCHEDULER_BLOB), (matrix.PIN, R8_SCHEDULER_BLOB),
                           (CANDIDATE, R8_SCHEDULER_BLOB)):
        if paired.git(root, "rev-parse", f"{revision}:{SCHEDULER}") != blob:
            raise RuntimeError("scheduler pin mismatch")
    paired.check_benchmark_inputs(root, DEV, CANDIDATE)
    return root, head


def overlay(work):
    duration.overlay(work)
    program = work / matrix.HARNESS / "QualificationProgram.cs"
    code = program.read_text()
    for old, new in (
        ('if (args.Length != 8)', 'if (args.Length != 9)'),
        ('output measured warmup");', 'output measured warmup postHeapWarmup");'),
        ("        var totalWarmup = int.Parse(args[7], CultureInfo.InvariantCulture);",
         """        var totalWarmup = int.Parse(args[7], CultureInfo.InvariantCulture);
        var postHeapWarmup = int.Parse(args[8], CultureInfo.InvariantCulture);
        if (postHeapWarmup < totalWarmup || postHeapWarmup > totalMeasured ||
            postHeapWarmup % concurrency != 0)
            throw new ArgumentException("invalid post-heap warmup count");"""),
        ("        var measurements = new Window[2];",
         "        var postHeapWarmups = new Window[1];\n        var measurements = new Window[2];"),
        ("""                heap[0] = Heap(fixture);
                _ = Measure(fixture, workers, meter, warm, concurrency, true, false, pending, meterEnabled, false);""",
         """                heap[0] = Heap(fixture);
                postHeapWarmups[0] = Measure(fixture, workers, meter, postHeapWarmup / concurrency,
                    concurrency, true, false, pending, meterEnabled, false);"""),
        ('            writer.WriteNumber("warmupTotal", totalWarmup);',
         """            writer.WriteNumber("warmupTotal", totalWarmup);
            writer.WriteNumber("postHeapWarmupTotal", postHeapWarmup);
            WriteWindows(writer, "postHeapWarmups", postHeapWarmups);"""),
    ):
        code = paired.edit_once(code, old, new)
    program.write_text(code)
    return {p.name: paired.digest(p) for p in sorted((work / matrix.HARNESS).iterdir())}


def validate_post_heap(raw, count, pending):
    rows = raw["postHeapWarmups"]
    if raw["postHeapWarmupTotal"] != count or len(rows) != 1:
        raise RuntimeError("wrong post-heap warmup count")
    row = rows[0]
    if (any(row[k] != count for k in ("completed", "handlerCalls", "interceptorCalls")) or
            any(row[k] != (count if pending else 0) for k in ("registered", "published", "consumed")) or
            not math.isfinite(row["seconds"]) or row["seconds"] <= 0 or row["cpuTicks"] <= 0 or
            min(row["bytes"], row["logicalBytes"], row["tailBytes"]) < 0 or
            row["logicalBytes"] + row["tailBytes"] != row["bytes"]):
        raise RuntimeError("invalid post-heap warmup receipt")
    return row


def write_json(path, data):
    path.write_text(json.dumps(data, indent=2) + "\n")


def correctness(args):
    root, head = frozen_root()
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    revision = DEV if args.arm == "dev" else CANDIDATE
    report = {"driver": head, "revision": revision, "arm": args.arm,
              "status": "INCOMPLETE", "runs": [],
              "sourceTree": paired.git(root, "rev-parse", revision + ":src"),
              "testTree": paired.git(root, "rev-parse", revision + ":test")}
    def save():
        write_json(out / "summary.json", report)
    save()
    env = dict(os.environ, TESTINGPLATFORM_TELEMETRY_OPTOUT="1", TUNIT_MAX_PARALLEL_TESTS="8")
    for key in ("SHARPLINK_READ_ALLOCATION_DIAGNOSTIC", "SHARPLINK_READ_PHASE_OUTPUT",
                "SHARPLINK_R7_HEAP_CENSUS", "SHARPLINK_R8_RESIDUAL_TRACE"):
        env.pop(key, None)
    paired.run(["dotnet", "--info"], root, out / "runtime.txt", env)
    with tempfile.TemporaryDirectory(prefix="d03-final-correctness-") as tmp:
        work = Path(tmp) / "work"
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(work), revision], cwd=root, check=True)
            if paired.git(work, "status", "--porcelain"):
                raise RuntimeError("dirty correctness worktree")
            valid = True
            # Both suites run even when one fails; no retries and no waiver.
            for name, expected, cmd in (
                ("unit", EXPECTED_UNIT, ["dotnet", "test", "--project", str(snapshot.UNIT), "-c", "Release"]),
                ("integration", EXPECTED_INTEGRATION, ["dotnet", "run", "--project",
                    "test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj", "-c", "Release"]),
            ):
                log = out / (name + ".log")
                row = {"suite": name, "expected": expected}
                try:
                    with log.open("w") as stream:
                        code = subprocess.run(cmd, cwd=work, env=env, stdout=stream,
                                              stderr=subprocess.STDOUT, timeout=1200).returncode
                    receipt = snapshot.test_receipt(log)
                    row.update(exit=code, counts=receipt, logSha256=paired.digest(log))
                    ok = code == 0 and receipt == dict(total=expected, failed=0, succeeded=expected, skipped=0)
                except Exception as error:
                    row["error"] = repr(error)
                    ok = False
                row["valid"] = ok
                valid &= ok
                report["runs"].append(row)
                save()
                print("correctness", json.dumps(row), flush=True)
                if not ok and log.is_file():
                    print(log.read_text(errors="replace")[-18000:], flush=True)
            report["status"] = "VALID" if valid else "FAILED_OR_INCOMPLETE"
            save()
            return 0 if valid else 1
        finally:
            if work.exists():
                subprocess.run(["git", "worktree", "remove", "--force", str(work)], cwd=root, check=False)


def measure(args):
    root, head = frozen_root()
    if (args.comparison == "r7" and (args.concurrency != 128 or args.runtime != "jit")) or (
            args.comparison == "dev" and args.concurrency != 8):
        raise RuntimeError("fixed 24-cell protocol requires R7 c128 JIT or dev c8 JIT/AOT")
    paired.ALLOCATION_NOISE = 8.0
    paired.MINIMUM_SAVING = 24.0
    paired.SYNC_ALLOCATION_INCREASE = 8.0
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    revisions = {"A": DEV if args.comparison == "dev" else CANDIDATE, "B": CANDIDATE}
    report = {"protocol": "d03-r8-integrated-long-warmup-v1", "driver": head,
              "revisions": revisions, "upstream": DEV, "historicalR7": matrix.R7_PIN,
              "comparison": args.comparison, "transport": args.transport, "concurrency": args.concurrency,
              "runtime": args.runtime, "meter": args.meter, "host": args.host, "framework": "net10.0",
              "order": ORDER, "thresholds": {"aaAllocationSpreadB": 8, "minSavingB": 24,
                   "nonRegressionB": 8, "timingBand": paired.TIMING_BAND, "tailBand": duration.TAIL_BAND},
              "status": "INCOMPLETE", "cells": [],
              "note": "Hosted directional; retained heap and independent review required even after a paired pass. Historical failures retained."}
    def save():
        write_json(out / "summary.json", report)
    save()
    if args.host == "dedicated" and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted":
        raise RuntimeError("hosted runner cannot be labeled dedicated")
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    for cpu in allowed:
        topology = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        if (topology / "physical_package_id").exists() and (topology / "core_id").exists():
            key = ((topology / "physical_package_id").read_text().strip(),
                   (topology / "core_id").read_text().strip())
            cores.setdefault(key, cpu)
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    report["affinity"] = {"available": allowed, "used": chosen, "physicalCores": len(cores)}
    if args.host == "dedicated" and len(cores) < 4:
        report["status"] = "INCONCLUSIVE_HOST_TOPOLOGY"
        save()
        return 2
    os.sched_setaffinity(0, chosen)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    for key in ("SHARPLINK_R7_HEAP_CENSUS", "SHARPLINK_R8_RESIDUAL_TRACE"):
        env.pop(key, None)
    paired.run(["dotnet", "--info"], root, out / "runtime.txt", env)
    paired.run(["lscpu"], root, out / "cpu.txt", env)
    save()

    with tempfile.TemporaryDirectory(prefix="d03-final-paired-") as tmp:
        roots = {label: Path(tmp) / label for label in ("A", "B")}
        try:
            for label, work in roots.items():
                subprocess.run(["git", "worktree", "add", "--detach", str(work), revisions[label]],
                               cwd=root, check=True)
            if args.comparison == "r7":
                # Synthetic R7 control on the exact current integrated base:
                # replace only the historical scheduler blob, not old retry,
                # stream or test code. The JSON revision identifies the parent;
                # sourceVariant and the complete source diff identify the binary.
                subprocess.run(["git", "restore", "--source", matrix.R7_PIN, "--", SCHEDULER],
                               cwd=roots["A"], check=True)
                if paired.git(roots["A"], "diff", "--name-only", "HEAD", "--", "src") != SCHEDULER:
                    raise RuntimeError("R7 control is not scheduler-only")
            report["sourceVariants"] = {}
            for label, work in roots.items():
                expected = SCHEDULER if label == "A" and args.comparison == "r7" else ""
                if paired.git(work, "diff", "--name-only", "HEAD", "--", "src") != expected:
                    raise RuntimeError("unexpected source overlay")
                variant = {"parent": revisions[label],
                           "kind": "integrated-r7-scheduler-control" if expected else "exact-commit",
                           "parentSourceTree": paired.git(work, "rev-parse", "HEAD:src")}
                if (work / SCHEDULER).is_file():
                    blob = paired.git(work, "hash-object", SCHEDULER)
                    if blob != (R7_SCHEDULER_BLOB if expected else R8_SCHEDULER_BLOB):
                        raise RuntimeError("actual scheduler variant mismatch")
                    variant["schedulerBlob"] = blob
                (out / f"source-{label}.diff").write_text(paired.git(work, "diff", "--", "src") + "\n")
                report["sourceVariants"][label] = variant
            report["normalization"] = paired.normalize_benchmark_inputs(roots["A"], roots["B"], out)
            hashes = {label: overlay(work) for label, work in roots.items()}
            if hashes["A"] != hashes["B"]:
                raise RuntimeError("common final measurement harness differs")
            report["harnessSha256"] = hashes["A"]
            report["binarySha256"] = {}
            commands = {}
            for label, work in roots.items():
                project = work / matrix.HARNESS / "Qualification.csproj"
                publish = work / "qualification-published"
                if args.runtime == "aot":
                    build = ["dotnet", "publish", project, "-c", "Release", "-p:QualificationFramework=net10.0",
                             "-r", "linux-x64", "-p:PublishAot=true", "-o", publish, "-m:1", "/nodeReuse:false"]
                    binary = publish / "SharpLink.Benchmarks"
                    commands[label] = [str(binary)]
                else:
                    build = ["dotnet", "build", project, "-c", "Release", "-p:QualificationFramework=net10.0",
                             "-o", publish, "-m:1", "/nodeReuse:false"]
                    binary = publish / "SharpLink.Benchmarks.dll"
                    commands[label] = ["dotnet", str(binary)]
                log = out / f"build-{label}.log"
                try:
                    paired.run(build, work, log, env)
                except subprocess.CalledProcessError:
                    print(log.read_text(errors="replace")[-16000:], flush=True)
                    raise
                if not binary.is_file():
                    raise RuntimeError("missing executable")
                report["binarySha256"][label] = {p.name: paired.digest(p) for p in sorted(publish.iterdir()) if p.is_file()}
                save()

            failed = False
            for profile in duration.PROFILES:
                cell = {"profile": profile, "status": "INCOMPLETE", "pilots": {}, "arms": {}}
                report["cells"].append(cell)
                save()

                def arm(name, label, total, warmup, pilot=False):
                    post = warmup if pilot else total
                    stem = f"{args.meter}-{profile}-{name}"
                    raw = out / (stem + ".json")
                    duration.host_snapshot(out, stem + ".before")
                    try:
                        paired.run(commands[label] + [args.transport, str(args.concurrency), args.meter, profile,
                                   revisions[label], str(raw), str(total), str(warmup), str(post)],
                                   roots[label], raw.with_suffix(".log"), env)
                    except subprocess.CalledProcessError:
                        print(raw.with_suffix(".log").read_text(errors="replace")[-8000:], flush=True)
                        raise
                    finally:
                        duration.host_snapshot(out, stem + ".after")
                    actual = json.loads(raw.read_text())
                    data = duration.collect(actual, args, revisions[label], profile, total, warmup, raw)
                    data["postHeapWarmup"] = validate_post_heap(actual, post, profile == "pending-timed")
                    data["sourceVariant"] = report["sourceVariants"][label]
                    cell["pilots" if pilot else "arms"][name] = data
                    save()
                    print(profile, name, json.dumps(data), flush=True)
                    if not pilot and min(data["windowSeconds"] + data["latencyWindowSeconds"]) < duration.MIN_SECONDS:
                        raise duration.DurationInsufficient("formal window below minimum seconds")
                    return data

                try:
                    pa = arm("PILOT-A", "A", duration.PILOT_TOTAL, duration.PILOT_WARMUP, pilot=True)
                    pb = arm("PILOT-B", "B", duration.PILOT_TOTAL, duration.PILOT_WARMUP, pilot=True)
                    total, warmup, fastest = duration.choose_count([pa, pb])
                    cell["plan"] = {"rpcPerWindow": total, "initialAndLatencyWarmup": warmup,
                                    "postHeapWarmup": total, "fastestPilotQps": fastest,
                                    "minimumSeconds": duration.MIN_SECONDS, "targetSeconds": duration.TARGET_SECONDS}
                    save()
                    print(profile, "frozen-plan", json.dumps(cell["plan"]), flush=True)
                    a1, a2 = arm("AA1", "A", total, warmup), arm("AA2", "A", total, warmup)
                    cell["aa"] = paired.aa(a1, a2)
                    cell["aaTail"] = duration.tail_bounds(a1, a2)
                    if not paired.aa_ok(cell["aa"]) or not duration.tail_ok(cell["aaTail"], True):
                        cell["status"] = "INCONCLUSIVE_AA"
                        failed = True
                        continue
                    target = args.comparison == "dev" and profile != "sync-untimed"
                    a, b = arm("AB-A", "A", total, warmup), arm("AB-B", "B", total, warmup)
                    cell["ab"] = paired.ab(a, b)
                    cell["abTail"] = duration.tail_bounds(a, b)
                    if not paired.ab_ok(cell["ab"], target) or not duration.tail_ok(cell["abTail"], False):
                        cell["status"] = "STOP_AB"
                        failed = True
                        continue
                    b, a = arm("BA-B", "B", total, warmup), arm("BA-A", "A", total, warmup)
                    cell["ba"] = paired.ab(a, b)
                    cell["baTail"] = duration.tail_bounds(a, b)
                    if not paired.ab_ok(cell["ba"], target) or not duration.tail_ok(cell["baTail"], False):
                        cell["status"] = "STOP_BA"
                        failed = True
                        continue
                    cell["status"] = "PAIRED_PASS_RETAINED_REVIEW_REQUIRED"
                except duration.DurationInsufficient as error:
                    cell["status"], cell["error"] = "INCONCLUSIVE_DURATION", str(error)
                    failed = True
                except Exception as error:
                    cell["status"], cell["error"] = "INCOMPLETE_ERROR", repr(error)
                    failed = True
                finally:
                    save()
                    print(profile, "decision", json.dumps({k: v for k, v in cell.items() if k not in ("arms", "pilots")}), flush=True)
            report["status"] = "FAILED_OR_INCONCLUSIVE" if failed else "PAIRED_PASS_RETAINED_REVIEW_REQUIRED"
            save()
            return 1 if failed else 0
        except Exception as error:
            report["status"], report["error"] = "FAILED_OR_INCOMPLETE", repr(error)
            save()
            raise
        finally:
            for work in roots.values():
                if work.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(work)], cwd=root, check=False)


def self_test():
    duration.self_test()
    row = {"completed": 128, "handlerCalls": 128, "interceptorCalls": 128,
           "registered": 128, "published": 128, "consumed": 128, "seconds": 1,
           "cpuTicks": 10, "bytes": 1000, "logicalBytes": 999, "tailBytes": 1}
    raw = {"postHeapWarmupTotal": 128, "postHeapWarmups": [row]}
    if validate_post_heap(raw, 128, True) != row:
        raise RuntimeError("warmup self-test failed")
    try:
        validate_post_heap(raw, 256, True)
    except RuntimeError:
        pass
    else:
        raise RuntimeError("accepted wrong post-heap warmup")
    print("final review self-tests passed", flush=True)


def main():
    self_test()
    if sys.argv[1:] == ["--self-test"]:
        return 0
    p = argparse.ArgumentParser(description=__doc__)
    sub = p.add_subparsers(dest="action", required=True)
    c = sub.add_parser("correctness")
    c.add_argument("--arm", choices=("dev", "candidate"), required=True)
    c.add_argument("--output", type=Path, required=True)
    m = sub.add_parser("measure")
    m.add_argument("--comparison", choices=("dev", "r7"), required=True)
    m.add_argument("--transport", choices=("tcp", "sharedmemory"), required=True)
    m.add_argument("--concurrency", choices=(8, 128), type=int, required=True)
    m.add_argument("--runtime", choices=("jit", "aot"), required=True)
    m.add_argument("--meter", choices=("off", "on"), required=True)
    m.add_argument("--host", choices=("hosted", "dedicated"), required=True)
    m.add_argument("--output", type=Path, required=True)
    args = p.parse_args()
    return correctness(args) if args.action == "correctness" else measure(args)


if __name__ == "__main__":
    raise SystemExit(main())
