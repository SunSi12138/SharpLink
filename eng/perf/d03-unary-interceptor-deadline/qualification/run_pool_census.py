#!/usr/bin/env python3
"""Instrumented production rent/return census + separate drained GC heap census."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time

import run_matrix as matrix
import run_paired as paired

RACE = Path("src/SharpLink.Abstractions/UnaryInterceptorDeadlineRace.cs")
SCHED = Path("src/SharpLink.Abstractions/UnaryInterceptorDeadlineScheduler.cs")
KEYS = ("hit", "miss", "returned", "fullDrop", "privateTimer",
        "sharedRegistered", "sharedOverflow", "retained", "occupied", "maxShardOccupancy",
        "initializedShards", "donorRegistered", "shardRejected")
def instrument(root):
    r = root / RACE
    s = r.read_text()
    for old, new in (
        ("    private RpcDeadline _deadline;", """    internal static long QHit, QMiss, QReturned, QFullDrop, QPrivateTimer;
    internal static long QSharedRegistered, QSharedOverflow, QDonorRegistered, QShardRejected;

    internal static long[] CaptureQualificationCensus()
    {
        var stock = SharedPool.Scheduler!.QualificationStock();
        return [Volatile.Read(ref QHit), Volatile.Read(ref QMiss), Volatile.Read(ref QReturned),
            Volatile.Read(ref QFullDrop), Volatile.Read(ref QPrivateTimer),
            Volatile.Read(ref QSharedRegistered), Volatile.Read(ref QSharedOverflow),
            SharedPool.QualificationRetained(), stock.Occupied, stock.HighWater, stock.Shards,
            Volatile.Read(ref QDonorRegistered), Volatile.Read(ref QShardRejected)];
    }

    private RpcDeadline _deadline;"""),
        ("                    _timer = _timeProvider.CreateTimer(", "                    Interlocked.Increment(ref QPrivateTimer);\n                    if (_scheduler is not null) Interlocked.Increment(ref QSharedOverflow);\n                    _timer = _timeProvider.CreateTimer("),
        ("                    race.Initialize(invocation, deadline);", "                    Interlocked.Increment(ref QHit);\n                    race.Initialize(invocation, deadline);"),
        ("            var created = new UnaryInterceptorDeadlineRace(timeProvider, this);",
         "            Interlocked.Increment(ref QMiss);\n            var created = new UnaryInterceptorDeadlineRace(timeProvider, this);"),
        ("        internal void Return(UnaryInterceptorDeadlineRace race)", """        internal int QualificationRetained()
        {
            var count = 0;
            for (var i = 0; i < Capacity; i++)
                if (Volatile.Read(ref _items[i]) is not null) count++;
            return count;
        }

        internal void Return(UnaryInterceptorDeadlineRace race)"""),
        ("""                    Interlocked.CompareExchange(ref slot, race, null) is null)
                    return;""",
         """                    Interlocked.CompareExchange(ref slot, race, null) is null)
                {
                    Interlocked.Increment(ref QReturned);
                    return;
                }"""),
        ("            // Full: allow the extra owner to be collected.",
         "            Interlocked.Increment(ref QFullDrop);\n            // Full: allow the extra owner to be collected."),
    ):
        s = paired.edit_once(s, old, new)
    r.write_text(s)
    r = root / SCHED
    s = r.read_text()
    for old, new in (
        ("    public void Dispose()\n    {\n        lock (_initializationGate)", """    internal (int Occupied, int HighWater, int Shards) QualificationStock()
    {
        var occupied = 0;
        var high = 0;
        var initialized = 0;
        foreach (var shard in _shards)
        {
            if (shard is null) continue;
            var stock = shard.QualificationStock();
            occupied += stock.Occupied;
            high = Math.Max(high, stock.HighWater);
            initialized++;
        }
        return (occupied, high, initialized);
    }

    public void Dispose()
    {
        lock (_initializationGate)"""),
        ("""            if (shard is not null && shard.TryRegister(race, deadline, lease, out registration))
                return true;""",
         """            if (shard is not null && shard.TryRegister(race, deadline, lease, out registration))
            {
                Interlocked.Increment(ref UnaryInterceptorDeadlineRace.QDonorRegistered);
                return true;
            }"""),
        ("        private ulong _occupied;", "        private ulong _occupied;\n        private int _qualificationHighWater;"),
        ("        internal bool TryRegister(UnaryInterceptorDeadlineRace race, RpcDeadline deadline,",
         """        internal (int Occupied, int HighWater) QualificationStock()
        {
            lock (_gate) return (BitOperations.PopCount(_occupied), _qualificationHighWater);
        }

        internal bool TryRegister(UnaryInterceptorDeadlineRace race, RpcDeadline deadline,"""),
        ("                if (_disposed || _occupied == ulong.MaxValue)\n                {",
         "                if (_disposed || _occupied == ulong.MaxValue)\n                {\n                    Interlocked.Increment(ref UnaryInterceptorDeadlineRace.QShardRejected);"),
        ("                registration = new Registration(this, index, lease);",
         """                _qualificationHighWater = Math.Max(_qualificationHighWater, BitOperations.PopCount(_occupied));
                Interlocked.Increment(ref UnaryInterceptorDeadlineRace.QSharedRegistered);
                registration = new Registration(this, index, lease);"""),
    ):
        if "QDonorRegistered" in new:
            if s.count(old) != 2:
                raise RuntimeError("unexpected donor instrumentation anchors")
            s = s.replace(old, new)
        else:
            s = paired.edit_once(s, old, new)
    r.write_text(s)
    p = root / matrix.HARNESS / "QualificationProgram.cs"
    s = p.read_text()
    s = paired.edit_once(s, "                heap[2] = Heap(fixture);",
        """                heap[2] = Heap(fixture);
                File.WriteAllText(output + ".pool.json", "[" + string.Join(",",
                    global::SharpLink.Abstractions.UnaryInterceptorDeadlineRace.CaptureQualificationCensus()) + "]");""")
    p.write_text(s)

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = paired.git(root, "rev-parse", "HEAD")
    if paired.git(root, "status", "--porcelain") or paired.git(root, "diff", "--name-only", matrix.PIN, head, "--", "src"):
        raise RuntimeError("requires exact R8 product")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_ROLL_FORWARD="Major")
    if hasattr(os, "sched_getaffinity"):
        os.sched_setaffinity(0, sorted(os.sched_getaffinity(0))[:4])
    paired.run(["dotnet", "--info"], root, out / "runtime.txt", env)
    report = {"candidate": head, "product": matrix.PIN, "status": "INCOMPLETE",
              "note": "instrumented counters and heap type counts are diagnostic, never paired timing/bytes",
              "runs": []}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    with tempfile.TemporaryDirectory(prefix="r7-pool-census-") as tmp:
        directory = Path(tmp) / "work"
        tool_path = Path(tmp) / "tools"
        tool = tool_path / "dotnet-gcdump"
        subprocess.run(["git", "worktree", "add", "--detach", str(directory), head], cwd=root, check=True)
        try:
            matrix.overlay(directory, Path(__file__).resolve().parent)
            instrument(directory)
            (out / "instrumentation.diff").write_text(paired.git(directory, "diff", "--", str(RACE), str(SCHED)) + "\n")
            paired.run(["dotnet", "tool", "install", "dotnet-gcdump", "--tool-path", tool_path,
                        "--version", "10.0.750501"], root, out / "gcdump-install.log", env)
            project = directory / matrix.HARNESS / "Qualification.csproj"
            binary_dir = directory / "qualification-published"
            paired.run(["dotnet", "build", project, "-c", "Release", "-p:QualificationFramework=net10.0",
                        "-o", binary_dir, "-m:1", "/nodeReuse:false"], directory, out / "build.log", env)
            binary = binary_dir / "SharpLink.Benchmarks.dll"
            report["binarySha256"] = {p.name: paired.digest(p) for p in sorted(binary_dir.iterdir()) if p.is_file()}
            for transport in ("tcp", "sharedmemory"):
                for c in (8, 32, 128):
                    for meter in ("off", "on"):
                        name = f"{transport}-c{c}-{meter}"
                        raw = out / (name + ".json")
                        ready = Path(str(raw) + ".heap-ready")
                        release = Path(str(raw) + ".heap-release")
                        census_file = Path(str(raw) + ".pool.json")
                        dump = out / (name + ".gcdump")
                        child_env = dict(env, SHARPLINK_R7_HEAP_CENSUS="1")
                        with (out / (name + ".log")).open("w") as log:
                            child = subprocess.Popen(["dotnet", str(binary), transport, str(c), meter,
                                                      "pending-timed", head, str(raw)], cwd=directory,
                                                     env=child_env, stdout=log, stderr=subprocess.STDOUT)
                            try:
                                deadline = time.monotonic() + 600
                                while not ready.exists():
                                    if child.poll() is not None or time.monotonic() >= deadline:
                                        raise RuntimeError("did not reach drained heap census boundary")
                                    time.sleep(.1)
                                if int(ready.read_text()) != child.pid:
                                    raise RuntimeError("heap rendezvous PID mismatch")
                                paired.run([tool, "collect", "--process-id", str(child.pid), "--output", dump],
                                           root, out / (name + ".gcdump.log"), env)
                                paired.run([tool, "report", dump], root, out / (name + ".types.txt"), env)
                            finally:
                                release.write_text("release")
                                try:
                                    code = child.wait(timeout=30)
                                except subprocess.TimeoutExpired:
                                    child.kill()
                                    child.wait()
                                    raise
                        if code != 0:
                            raise RuntimeError(f"child failed: {code}")
                        data = json.loads(raw.read_text())
                        if data["status"] != "VALID" or data["revision"] != head or data["concurrency"] != c:
                            raise RuntimeError("invalid census workload")
                        values = json.loads(census_file.read_text())
                        if len(values) != len(KEYS) or any(type(v) is not int or v < 0 for v in values):
                            raise RuntimeError("invalid owner census")
                        row = dict(zip(KEYS, values))
                        if (row["retained"] > 64 or row["occupied"] != 0 or row["maxShardOccupancy"] > 64 or
                                row["initializedShards"] > 8 or row["hit"] + row["miss"] == 0 or
                                row["returned"] + row["fullDrop"] > row["hit"] + row["miss"] or
                                row["sharedRegistered"] + row["privateTimer"] > row["hit"] + row["miss"] or
                                row["privateTimer"] != row["sharedOverflow"] or
                                row["donorRegistered"] > row["sharedRegistered"] or
                                row["shardRejected"] < row["donorRegistered"] + row["sharedOverflow"]):
                            raise RuntimeError("owner/registration bound violated")
                        row.update({"transport": transport, "concurrency": c, "meter": meter,
                                    "heap": data["heap"], "heapDump": dump.name,
                                    "selectedTypeRows": [line.strip() for line in (out / (name + ".types.txt")).read_text().splitlines()
                                        if any(t in line for t in ("UnaryInterceptorDeadlineRace", "UnaryInterceptorDeadlineScheduler",
                                            "AwaitSystemUnaryDeadlineAsync", "RunPooledTypedChainAsync",
                                            "InvokePooledTerminalAsync"))]})
                        if row["retained"] and not any("UnaryInterceptorDeadlineRace" in line for line in row["selectedTypeRows"]):
                            raise RuntimeError("drained heap report missing live retained owner types")
                        report["runs"].append(row)
                        save()
                        print(name, json.dumps(row), flush=True)
            report["status"] = "VALID_DIAGNOSTIC_REVIEW_REQUIRED"
            save()
            return 0
        finally:
            subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)
if __name__ == "__main__":
    raise SystemExit(main())
