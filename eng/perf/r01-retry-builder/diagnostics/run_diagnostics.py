#!/usr/bin/env python3
"""Independent R01 diagnostics. Never performance or zero-allocation qualification."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import run_paired as paired

BASELINE = paired.BASELINE
# The later ALC regression changed two transitive benchmark build dependencies.
PRODUCT = "62180a231df9b200c89cfef7d658baa5cc869efb"
WORKERS = Path("test/SharpLink.Benchmarks/RpcAllocationBaselineWorkers.cs")
PROGRAM = Path("test/SharpLink.Benchmarks/Program.cs")
NEW = Path("test/SharpLink.Benchmarks/R01DiagnosticsRunner.cs")
FILES = (*paired.HARNESS_FILES, WORKERS, PROGRAM)
INPUTS = (
    "test/SharpLink.Benchmarks", "test/SharpLink.DynamicContracts",
    "test/SharpLink.DynamicServices", "test/SharpLink.LoadTestBase",
    "test/SharpLink.UnitTests/TestOnlyCodecBuilderExtensions.cs",
    "test/SharpLink.UnitTests/TestOnlyRpcSessionSendExtensions.cs",
    "global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
)
ORDER = (("AA1", "A"), ("AA2", "A"), ("AB-A", "A"), ("AB-B", "B"),
         ("BA-B", "B"), ("BA-A", "A"))


def save(path, value):
    path.write_text(json.dumps(value, indent=2) + "\n")


def overlay(root):
    paired.overlay(root, review_warmup=True)
    p = root / PROGRAM
    # Anchor to the unique Main declaration, not the formatting of an
    # unrelated command's multiline string.Equals condition.
    main = "    public static async Task Main(string[] args)\n    {"
    p.write_text(paired.edit_once(p.read_text(), main,
        main + '\n        if (args.Length > 0 && args[0] == "--r01-diagnostics")\n'
        '        {\n            await R01DiagnosticsRunner.RunAsync(args[1..]);\n            return;\n        }'))
    p = root / WORKERS
    c = p.read_text()
    for old, new in (
        ("using System;", "using System;\nusing System.Diagnostics;"),
        ("    public async ValueTask DisposeAsync()", """    internal long[][] CaptureLatencySamples()
    {
        var result = new long[_workers.Length][];
        for (var i = 0; i < _workers.Length; i++)
            result[i] = _workers[i].CaptureLatencySamples();
        return result;
    }

    public async ValueTask DisposeAsync()"""),
        ("        private bool _invokeRpc;", """        private bool _invokeRpc;
        private readonly bool _sampleLatency = Environment.GetEnvironmentVariable("R01_DIAGNOSTIC_KIND") == "tail";
        private readonly long[] _latencyTicks = Environment.GetEnvironmentVariable("R01_DIAGNOSTIC_KIND") == "tail" ? new long[8192] : Array.Empty<long>();
        private int _latencyCount;
        internal long[] CaptureLatencySamples() => _latencyTicks[.._latencyCount];"""),
        ("                PendingObserved = 0;", "                PendingObserved = 0;\n                _latencyCount = 0;"),
        ("                            var result = rpc.AddAsync(slot, i);", """                            var sample = _sampleLatency && (i & 15) == 0;
                            var start = sample ? Stopwatch.GetTimestamp() : 0;
                            var result = rpc.AddAsync(slot, i);"""),
        ('                                throw new InvalidOperationException("The generated call returned an incorrect result.");',
         '                                throw new InvalidOperationException("The generated call returned an incorrect result.");\n'
         '                            if (sample)\n                                _latencyTicks[_latencyCount++] = Stopwatch.GetTimestamp() - start;'),
    ):
        c = paired.edit_once(c, old, new)
    p.write_text(c)
    shutil.copyfile(HERE / "R01DiagnosticsRunner.cs", root / NEW)


def quantiles(ticks, frequency):
    if not ticks or frequency <= 0 or min(ticks) < 0:
        raise ValueError("invalid latency samples")
    ticks = sorted(ticks)
    def q(p):
        return ticks[max(0, math.ceil(p * len(ticks)) - 1)] * 1_000_000 / frequency
    return {"count": len(ticks), "p50Us": q(.5), "p95Us": q(.95),
            "p99Us": q(.99), "p999Us": q(.999), "maxUs": q(1)}


def collect_dump(tool, process, request, log_dir, env):
    name = request.name.removesuffix(".dump-request")
    if int(request.read_text()) != process.pid:
        raise RuntimeError("heap handshake PID mismatch")
    dump = log_dir / (name + ".dmp")
    ack = log_dir / (name + ".dump-ack")
    def acknowledge(value):
        tmp = ack.with_suffix(".tmp")
        tmp.write_text(value)
        tmp.replace(ack)
    try:
        paired.run([tool, "collect", "--process-id", str(process.pid),
                    "--type", "Heap", "--output", str(dump)], log_dir,
                   log_dir / (name + "-dump-collect.log"), env)
        if not dump.is_file() or dump.stat().st_size == 0:
            raise RuntimeError("missing heap dump")
        acknowledge("OK")
    except BaseException:
        acknowledge("FAIL")
        raise
    return dump


def analyze_dump(tool, dump, log_dir, env):
    # Analyze only after the child exits, so SOS does not compete with the
    # workload. Raw shallow-size statistics and root samples are not dominators.
    name = dump.stem
    for tag, type_name in (("retry", "InvokeUnaryWithRetryAsync"),
                           ("pooled-observer", "ObservePooledUnaryAsync"),
                           ("observer", "ObserveCallAsync")):
        log = log_dir / f"{name}-{tag}-objects.txt"
        paired.run([tool, "analyze", str(dump), "-c", f"dumpheap -type {type_name}",
                    "-c", "exit"], log_dir, log, env)
        rows = re.findall(r"(?m)^\s*([0-9a-fA-F]{8,16})\s+[0-9a-fA-F]{8,16}\s+\d+\s*$",
                          log.read_text())
        addresses = sorted(set(rows))[:8]
        if addresses:
            cmd = [tool, "analyze", str(dump)]
            for address in addresses:
                cmd += ["-c", f"gcroot {address}"]
            paired.run(cmd + ["-c", "exit"], log_dir,
                       log_dir / f"{name}-{tag}-roots.txt", env)
    paired.run([tool, "analyze", str(dump), "-c", "dumpheap -stat", "-c", "exit"],
               log_dir, log_dir / f"{name}-heap-stat.txt", env)
    h = hashlib.sha256()
    with dump.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(chunk)
    save(log_dir / f"{name}-dump-hash.json", {"sha256": h.hexdigest()})


def child_run(directory, arm_dir, args, env, dump_tool):
    arm_dir.mkdir()
    e = dict(env, R01_DIAGNOSTIC_KIND=args.kind, R01_HEAP_DUMP="1" if dump_tool else "0")
    if args.kind == "jit":
        # Include direct handoff and selector names, which *InvokeUnary* missed.
        e.update(DOTNET_JitDisasm="*Unary*", DOTNET_JitStdOutFile=str(arm_dir / "jit.txt"))
    cmd = ["dotnet", str(paired.DLL), "--r01-diagnostics", args.profile,
           str(args.concurrency), args.meter, str(4096 if args.smoke else 131072), str(arm_dir)]
    with (arm_dir / "child.log").open("w") as stream:
        process = subprocess.Popen(cmd, cwd=directory, env=e, stdout=stream, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 900
            seen = set()
            dumps = []
            while process.poll() is None:
                if time.monotonic() > deadline:
                    raise TimeoutError("diagnostic child exceeded fixed timeout")
                if dump_tool:
                    for request in sorted(arm_dir.glob("*.dump-request")):
                        if request not in seen:
                            dumps.append(collect_dump(dump_tool, process, request, arm_dir, env))
                            seen.add(request)
                time.sleep(.1)
            if process.returncode:
                raise RuntimeError(f"diagnostic child exit {process.returncode}; see child.log")
            if dump_tool and len(seen) != 2:
                raise RuntimeError("missing startup/post-full-GC dump")
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()
    for dump in dumps:
        analyze_dump(dump_tool, dump, arm_dir, env)
    conf = json.loads((arm_dir / "configuration.json").read_text())
    receipt = json.loads((arm_dir / "receipt.json").read_text())
    if (receipt["status"] != "DIAGNOSTIC_VALID_NOT_QUALIFICATION" or
            conf["kind"] != args.kind or conf["meter"] != args.meter or
            conf["profile"] != args.profile or conf["concurrency"] != args.concurrency or
            conf["operations"] != (4096 if args.smoke else 131072)):
        raise RuntimeError("invalid diagnostic provenance")
    summary = {"configuration": conf, "windows": {}}
    for name in ("warmup", "measured-0", "measured-1"):
        window = json.loads((arm_dir / (name + ".json")).read_text())
        count = (conf["warmupPerWorker"] if name == "warmup" else conf["operations"]) * args.concurrency
        if not window["valid"] or window["completed"] != count or window["requested"] != count:
            raise RuntimeError("invalid window witness")
        item = {"completed": count, "cpuUsPerRpc": window["processCpuTicks"] / (10 * count),
                "qps": count / window["elapsedSeconds"]}
        if args.kind == "tail":
            rows = window["sampleTicksByWorker"]
            if len(rows) != args.concurrency or any(len(row) != count // args.concurrency // 16 for row in rows):
                raise RuntimeError("wrong fixed per-worker sample count")
            item["latency"] = quantiles([tick for row in rows for tick in row], conf["stopwatchFrequency"])
        summary["windows"][name] = item
    if args.kind == "heap":
        summary["heap"] = {name: json.loads((arm_dir / (name + ".json")).read_text())
                           for name in ("startup", "after-warmup", "after-window-0",
                                        "after-window-1", "post-full-gc", "idle-250ms")}
        summary["fullHeapDumps"] = bool(dump_tool)
    if args.kind == "jit":
        jit = arm_dir / "jit.txt"
        if not jit.is_file() or "InvokeUnary" not in jit.read_text():
            raise RuntimeError("missing JIT disassembly")
        summary["jitFile"] = "jit.txt"
    save(arm_dir / "summary.json", summary)
    return summary


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--kind", required=True, choices=("tail", "heap", "jit"))
    p.add_argument("--mode", choices=("retry", "idempotent-off", "plain"), default="retry")
    p.add_argument("--meter", choices=("off", "on"), required=True)
    p.add_argument("--profile", choices=("pending-timed", "sync-timed"), required=True)
    p.add_argument("--concurrency", type=int, choices=(1, 8), required=True)
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--smoke", action="store_true")
    p.add_argument("--dump-tool", type=Path, help="Pinned externally installed dotnet-dump executable")
    args = p.parse_args()
    if args.dump_tool and args.kind != "heap":
        p.error("--dump-tool is only for separate heap processes")
    if args.kind == "heap" and not args.smoke and not args.dump_tool:
        p.error("full retention run requires --dump-tool; smoke can omit full dumps")
    dump_tool = str(args.dump_tool.resolve(strict=True)) if args.dump_tool else None
    paired.MODE, paired.METER = args.mode, args.meter
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = paired.git(root, "rev-parse", "HEAD")
    if paired.git(root, "status", "--porcelain") or paired.git(root, "diff", "--name-only", PRODUCT, head, "--", "src"):
        raise RuntimeError("clean diagnostic checkout with exact pinned product required")
    if paired.git(root, "diff", "--name-only", BASELINE, PRODUCT, "--", *INPUTS):
        raise RuntimeError("frozen benchmark or transitive dependency inputs changed")
    if paired.git(root, "diff", "--name-only", BASELINE, PRODUCT, "--", "src").splitlines() != paired.PRODUCT_FILES:
        raise RuntimeError("unexpected product source difference")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    for key in ("DOTNET_JitDisasm", "DOTNET_JitStdOutFile", "COMPlus_JitDisasm", "COMPlus_JitStdOutFile"):
        env.pop(key, None)
    order = (("smoke-A", "A"), ("smoke-B", "B")) if args.smoke else ORDER
    report = {"status": "INCOMPLETE_DIAGNOSTIC", "driverHead": head, "baseline": BASELINE,
              "productCandidate": PRODUCT, "kind": args.kind, "mode": args.mode,
              "meter": args.meter, "profile": args.profile, "concurrency": args.concurrency,
              "smoke": args.smoke, "order": order, "runs": {}, "dumpTool": dump_tool,
              "runnerSha256": paired.digest(HERE / "R01DiagnosticsRunner.cs")}
    save(out / "comparison.json", report)
    if not args.smoke and not hasattr(os, "sched_getaffinity"):
        raise RuntimeError("full diagnostic requires Linux CPU affinity")
    if hasattr(os, "sched_getaffinity"):
        allowed = sorted(os.sched_getaffinity(0))
        cores = {}
        for cpu in allowed:
            path = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
            if (path / "physical_package_id").exists() and (path / "core_id").exists():
                key = ((path / "physical_package_id").read_text().strip(),
                       (path / "core_id").read_text().strip())
                cores.setdefault(key, cpu)
        chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
        if not args.smoke and len(cores) < 4:
            raise RuntimeError("full diagnostic requires four distinct physical cores")
        os.sched_setaffinity(0, chosen)
        report["affinity"] = {"allowed": allowed, "used": chosen, "distinctCoreCount": len(cores)}
    paired.run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    if dump_tool:
        paired.run([dump_tool, "--version"], root, out / "dump-tool-version.txt", env)
    if shutil.which("lscpu"):
        paired.run(["lscpu"], root, out / "cpu.txt", env)
    for name, path in (("proc-stat", "/proc/stat"), ("cpu-max", "/sys/fs/cgroup/cpu.max"),
                       ("load", "/proc/loadavg")):
        if Path(path).is_file():
            (out / (name + "-start.txt")).write_text(Path(path).read_text())
    with tempfile.TemporaryDirectory(prefix="r01-diagnostics-") as temp:
        roots = {label: Path(temp) / label for label in ("A", "B")}
        try:
            for label, ref in (("A", BASELINE), ("B", PRODUCT)):
                subprocess.run(["git", "worktree", "add", "--detach", str(roots[label]), ref],
                               cwd=root, check=True)
                overlay(roots[label])
            for f in (*FILES, NEW):
                if paired.digest(roots["A"] / f) != paired.digest(roots["B"] / f):
                    raise RuntimeError(f"nonidentical diagnostic overlay: {f}")
            report["overlaySha256"] = {str(f): paired.digest(roots["A"] / f) for f in (*FILES, NEW)}
            report["binarySha256"] = {}
            for label, directory in roots.items():
                (out / f"{label}-overlay.diff").write_text(paired.git(directory, "diff") + "\n")
                paired.run(["dotnet", "build", str(paired.PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"],
                           directory, out / f"{label}-build.log", env)
                report["binarySha256"][label] = {f.name: paired.digest(f) for f in (directory / paired.BIN).glob("SharpLink*.dll")}
            save(out / "comparison.json", report)
            for name, label in order:
                summary = child_run(roots[label], out / name, args, env, dump_tool)
                report["runs"][name] = summary
                save(out / "comparison.json", report)
                print(name, json.dumps(summary["windows"]), flush=True)
            report["status"] = "DIAGNOSTIC_SMOKE_VALID_NOT_QUALIFICATION" if args.smoke else "DIAGNOSTIC_VALID_NOT_QUALIFICATION"
            save(out / "comparison.json", report)
        finally:
            for directory in roots.values():
                if directory.exists():
                    subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)


if __name__ == "__main__":
    main()
