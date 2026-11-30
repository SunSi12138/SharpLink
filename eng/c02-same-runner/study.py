"""Frozen C02 study for one native hosted Windows runner. Standard library only."""
import ctypes
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import statistics
import subprocess
import sys
import time

ROOT = Path.cwd()
OUT = ROOT / "c02-results"
ARMS = {"A": ("008489317b8e1744440845c32dc329176043d140", "5de476220a23f7a9261956c94f536eca640a3785"),
        "B": ("f40e945c235e92ce5764436430f09123952eca32", "ac5884bcb214005edabf8d52e15953d80f6227c0")}
APP = Path("test/SharpLink.LoadTest/bin/Release/net10.0/SharpLink.LoadTest.dll")
WARM, DURATION, LIMIT = 15, 25, 0.02
METRICS = ("qps", "cpuUsPerRpc", "p99Us")
ENV = dict(os.environ)
CORES = 4  # Guest logical processors, not a claim of physical SMT isolation.


def require(value, reason):
    if not value:
        raise ValueError(reason)


def write(file, value):
    (OUT / file).write_text(json.dumps(value, indent=2, allow_nan=False) + "\n", encoding="utf-8")


def output(cmd, cwd=ROOT):
    return subprocess.check_output(cmd, cwd=cwd, env=ENV, text=True, errors="replace",
                                   stderr=subprocess.STDOUT, timeout=180).strip()


def logged(cmd, root, file, env=ENV, timeout=900):
    with (OUT / file).open("wb") as log:
        subprocess.run(cmd, cwd=root, env=env, stdout=log, stderr=subprocess.STDOUT,
                       timeout=timeout, check=True)


def sha256(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()


def warm_host_then_build():
    require(os.name == "nt" and platform.machine().upper() in ("AMD64", "X86_64"),
            "This profile is native Windows x64 only")
    host = ctypes.WinDLL("kernel32", use_last_error=True)
    host.GetProcessAffinityMask.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_size_t),
                                          ctypes.POINTER(ctypes.c_size_t)]
    host.GetProcessAffinityMask.restype = ctypes.c_int
    host.GetCurrentProcess.restype = ctypes.c_void_p
    process_mask, system_mask = ctypes.c_size_t(), ctypes.c_size_t()
    require(host.GetProcessAffinityMask(host.GetCurrentProcess(), ctypes.byref(process_mask),
                                        ctypes.byref(system_mask)), "Unable to verify Windows process affinity")
    require(process_mask.value.bit_count() == CORES, f"Not the frozen four-vCPU allocation: {process_mask.value:#x}")
    work = Path(os.environ["RUNNER_TEMP"]) / "c02-pristine"
    work.mkdir(exist_ok=False)
    dotnet = Path(os.environ["DOTNET_INSTALL_DIR"]) / "dotnet.exe"
    require(dotnet.is_file(), "Isolated dotnet.exe not installed")
    logged([dotnet, "--info"], ROOT, "dotnet-info.txt")
    manifest = {"platform": platform.platform(), "host": platform.node(), "processMask": hex(process_mask.value),
                "systemMask": hex(system_mask.value), "runner": ENV.get("RUNNER_NAME"), "ImageVersion": ENV.get("ImageVersion"),
                "attempt": ENV.get("GITHUB_RUN_ATTEMPT"), "run": ENV.get("GITHUB_RUN_ID"), "arms": {}}
    for label, (commit, tree) in ARMS.items():
        root = work / label
        # Rely on the exact candidate ref being reachable when this validation branch was pushed.
        require(output(["git", "rev-parse", f"{commit}^{{tree}}"]) == tree, f"{label} does not identify reviewed tree")
        logged(["git", "worktree", "add", "--detach", str(root), commit], ROOT, f"{label}-checkout.log")
        require(output(["git", "rev-parse", "HEAD"], root) == commit, f"{label} wrong checkout")
        require(output([dotnet, "--version"], root) == "10.0.115", "Wrong SDK patch")
        logged([dotnet, "build", "test/SharpLink.LoadTest/SharpLink.LoadTest.csproj", "-c", "Release",
                "-m:1", "-p:UseSharedCompilation=false", "--disable-build-servers"], root, f"{label}-build.log")
        require(not output(["git", "status", "--porcelain"], root), f"{label} has uncommitted source changes")
        files = {f.name: sha256(f) for f in sorted((root / APP).parent.glob("*.dll"))}
        manifest["arms"][label] = {"sha": commit, "tree": tree, "dllSha256": files}
    write("manifest.json", manifest)
    require(manifest["arms"]["A"]["dllSha256"]["SharpLink.Server.dll"] !=
            manifest["arms"]["B"]["dllSha256"]["SharpLink.Server.dll"], "Both server binaries are identical")
    time.sleep(10)  # All restore/build/metadata work ends before measurements.
    return work, dotnet


def parse(report, arm, c):
    r, = report["Results"]
    cfg = report["Configuration"]
    require(report["SourceCommit"] == ARMS[arm][0] and report["ProcessArchitecture"] == "X64"
            and "Windows" in report["OperatingSystem"] and report["OsArchitecture"] == "X64"
            and report["ProcessorCount"] == CORES and report["Runtime"] == ".NET 10.0.15"
            and not report["ServerGc"], "Incorrect binary identity/runtime shape")
    require(report["Workload"] == "SharpLink.LoadTest" and cfg["Mode"] == 0 and cfg["Transport"] == 0
            and cfg["MinConnections"] == cfg["MaxConnections"] == 1
            and cfg["Host"] == cfg["BindIp"] == "127.0.0.1" and cfg["ConcurrencyConfig"] == [c]
            and cfg["RequestTimeoutMode"] == cfg["AdmissionMode"] == "disabled"
            and cfg["DurationSeconds"] == DURATION and cfg["WarmupSeconds"] == WARM
            and cfg["Operation"] == r["Operation"] == "add" and not cfg["TailObserver"], "Unexpected workload")
    n = r["OperationsCompleted"]
    require(r["FormalComparable"] and r["RecorderMode"] == "formal" and r["Concurrency"] == c and
            r["Success"] == r["OperationsStartedDuringMeasurement"] == n == r["SampleCount"] and n >= 10000
            and r["Failure"] == r["SendQueueBackpressureRetries"] == 0 and
            WARM * .99 <= r["WarmupDurationSeconds"] <= WARM * 1.05 and
            DURATION * .99 <= r["MeasurementDurationSeconds"] <= DURATION * 1.05, "Invalid window or incomplete accounting")
    metrics = dict(zip(METRICS, (r["Qps"], 1000 * r["Evidence"]["CpuMilliseconds"] / n, r["P99Us"])))
    require(all(x > 0 and math.isfinite(x) for x in metrics.values()), "Invalid raw metric")
    return metrics


def measure(work, dotnet, c, stage, block, index, arm):
    name = f"c{c}-{stage}-{block}-{index}-{arm}"
    root = work / arm
    raw = OUT / (name + ".json")
    args = [dotnet, "--fx-version", "10.0.15", str(root / APP), "--mode", "local", "--transport", "tcp",
            "--host", "127.0.0.1", "--bind-ip", "127.0.0.1", "--operation", "add", "--concurrency", str(c),
            "--duration", str(DURATION), "--warmup", str(WARM), "--request-timeout", "disabled",
            "--admission", "disabled", "--recording", "formal", "--min-connections", "1", "--max-connections", "1",
            "--json-output", str(raw)]
    logged(args, root, name + ".log", env=dict(ENV, SHARPLINK_COMMIT=ARMS[arm][0]), timeout=WARM+DURATION+60)
    result = parse(json.loads(raw.read_text(encoding="utf-8-sig")), arm, c)
    print(name, result, flush=True)
    return result


def pairs(rows, reverse):
    # Each neighboring A and B is one comparison; two reciprocal pairs cancel linear order drift.
    # First AA/AB block gets ABBA labels; second gets BAAB, etc.
    return [{k: rows[b][k] / rows[a][k] for k in METRICS}
            for a, b in ([(1, 0), (2, 3)] if reverse else [(0, 1), (3, 2)])]


def assess(blocks):
    require(len(blocks) == 4, "All four predeclared A/B blocks required")
    results = {}
    for metric in METRICS:
        x = [statistics.mean(math.log(pair[metric]) for pair in block) for block in blocks]
        center = statistics.mean(x)
        # Independent units are four alternating-order blocks, not eight pairs or individual RPCs.
        # t(3,.95); endpoints are one-sided 95% limits (equivalently a two-sided 90% interval).
        half = 2.3533634348 * statistics.stdev(x) / math.sqrt(len(x))
        lower, upper = math.expm1(center-half), math.expm1(center+half)
        passes = lower >= -LIMIT if metric == "qps" else upper <= LIMIT
        adverse = upper < -LIMIT if metric == "qps" else lower > LIMIT
        results[metric] = dict(estimate=math.expm1(center), lower=lower, upper=upper, passes=passes,
                               adverse=adverse, blockLogRatios=x)
    return results


def main():
    OUT.mkdir(exist_ok=True)
    summary = {"base": ARMS["A"][0], "candidate": ARMS["B"][0], "limitsFraction": LIMIT,
               "scope": "hosted Windows guest; warmed TCP Add with c1/c8, one connection; no deadline/admission",
               "profiles": {}, "status": "RUNNING", "warmup": WARM, "duration": DURATION,
               "aaBlocks": ["AAAA","AAAA"], "abBlocks": ["ABBA","BAAB","ABBA","BAAB"]}
    write("summary.json", summary)
    try:
        work, dotnet = warm_host_then_build()
        for c in (1, 8):
            d = {"aa": [], "ab": [], "status": "RUNNING"}
            summary["profiles"][f"c{c}"] = d
            for block in range(2):
                windows = [measure(work,dotnet,c,"aa",block,i,"A") for i in range(4)]
                ratios = pairs(windows, bool(block % 2))
                d["aa"].append(ratios)
                if any(abs(v-1) > LIMIT + 1e-12 for pair in ratios for v in pair.values()):
                    d["status"] = "INCONCLUSIVE_AA"
                    break  # Distinct profile may still be measured; no A/B here, no retries.
            write("summary.json", summary)
            if d["status"] == "INCONCLUSIVE_AA":
                continue
            for block, order in enumerate(summary["abBlocks"]):
                windows = [measure(work,dotnet,c,"ab",block,i,arm) for i,arm in enumerate(order)]
                d["ab"].append(pairs(windows, bool(block % 2)))
                write("summary.json", summary)
            d["effect"] = assess(d["ab"])
            if all(v["passes"] for v in d["effect"].values()):
                d["status"] = "SCOPED_NO_REGRESSION"
            elif any(v["adverse"] for v in d["effect"].values()):
                d["status"] = "ADVERSE_SIGNAL"
            else:
                d["status"] = "INCONCLUSIVE_AB"
            write("summary.json", summary)
        summary["status"] = "SCOPED_NO_REGRESSION" if all(
            v["status"] == "SCOPED_NO_REGRESSION" for v in summary["profiles"].values()) else "NOT_QUALIFIED"
    except Exception as error:
        summary["status"] = "INVALID_RUN"
        summary["error"] = repr(error)
        raise
    finally:
        write("summary.json", summary)
        if ENV.get("GITHUB_STEP_SUMMARY"):
            with open(ENV["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as f:
                print(f"**C02:** {summary['status']} (not a timing PASS unless both profiles qualify).", file=f)
                for name, cell in summary["profiles"].items():
                    print(f"- {name}: {cell['status']}", file=f)
    return 0 if summary["status"] == "SCOPED_NO_REGRESSION" else 2


if __name__ == "__main__":
    sys.exit(main())
