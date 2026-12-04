#!/usr/bin/env python3
"""Post-1073 residual census. No shipping changes; temporary source overlays only."""
import argparse
import collections
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "c03-callstate-pool-contended-retry"))
import run_stability as stable
from run_paired import git, run, digest, edit_once

BASE = "bd38fe250ac9d94fdf5bbf0ed81f0d2b81877077"
POOL = Path("src/SharpLink.Runtime/BufferWriterPool.cs")
WRITER = Path("src/SharpLink.Runtime/PooledByteBufferWriter.cs")
TRANSPORT = Path("src/SharpLink.Runtime/Transport/TransportConnection.cs")
RUNTIME_PROJECT = Path("src/SharpLink.Runtime/SharpLink.Runtime.csproj")
PROBE = Path("src/SharpLink.Runtime/C03ResidualProbe.cs")
REPEATS = 8
WARMUP_NORMAL = 32768
WARMUP_EXTENDED = 131072
MODES = ("raw", "rare", "inventory", "inventory-extended")
POOL_KEYS = ("newWriters", "shellBytes", "activationBytes", "rentStarts", "rentSucceeded",
             "returned", "directReleased", "drops", "drained", "ownershipMismatches",
             "leaseTicks", "publicationTicks")


def edit(root, path, changes):
    p = root / path
    text = p.read_text()
    for old, new in changes:
        text = edit_once(text, old, new)
    p.write_text(text)


def overlay_pool(root, inventory):
    c = (root / POOL).read_text()
    c = edit_once(c, "    private int _pooledCount;",
                  """    private int _pooledCount;
    private readonly C03PoolProbe _c03 = new(""" + ("true" if inventory else "false") + """);

    internal C03PoolSnapshot CaptureC03Pool() => _c03.Capture(Volatile.Read(ref _pooledCount));""")
    old = """        if (!pool.TryDequeue(out var writer))
            writer = PooledByteBufferWriter.CreateInactive();
        else
            Interlocked.Decrement(ref _pooledCount);

        writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);
        return writer;"""
    new = """        if (!pool.TryDequeue(out var writer))
        {
            var observation = _c03.ObserveMiss(Volatile.Read(ref _pooledCount));
            var before = GC.GetAllocatedBytesForCurrentThread();
            writer = PooledByteBufferWriter.CreateInactive();
            var shell = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);
            var activation = GC.GetAllocatedBytesForCurrentThread() - before;
            _c03.RecordNew(observation, shell, activation);
        }
        else
        {
            Interlocked.Decrement(ref _pooledCount);
            writer.Activate(Math.Min(_initialCapacity, maxWrittenBytes), maxWrittenBytes);
        }
"""
    if inventory:
        body = "\n".join("    " + line if line else line for line in new.rstrip().splitlines())
        new = """        _c03.StartRent();
        try
        {
""" + body + """
            writer.C03BeginLease(_c03);
            _c03.FinishRent();
            return writer;
        }
        finally
        {
            _c03.EndRent();
        }"""
    else:
        new += "        return writer;"
    c = edit_once(c, old, new)
    if inventory:
        c = edit_once(c, """        if (writer is not PooledByteBufferWriter pooledWriter)
        {
            writer.Dispose();""", """        if (writer is not PooledByteBufferWriter pooledWriter)
        {
            _c03.Mismatch();
            writer.Dispose();""")
        start = c.index("        var pool = Volatile.Read(ref _pool);", c.index("    public void Return("))
        end = c.index("\n    }\n\n    /// <summary>Releases", start)
        body = c[start:end]
        if body.count("pooledWriter.ReleaseRetainedBuffer();") != 2:
            raise RuntimeError("return drop anchors changed")
        # Count actual drops, not cap observations; account for an accepted
        # lease until its Return finally completes publication/cleanup.
        body = body.replace("            pooledWriter.ReleaseRetainedBuffer();",
                            "            _c03.Drop();\n            pooledWriter.ReleaseRetainedBuffer();", 1)
        body = edit_once(body, """                pooledWriter.ReleaseRetainedBuffer();
                return;""", """                _c03.Drop();
                pooledWriter.ReleaseRetainedBuffer();
                return;""")
        body = "\n".join("    " + line if line else line for line in body.splitlines())
        c = c[:start] + """        var returningAt = _c03.BeginReturn();
        try
        {
            pooledWriter.C03EndLease(_c03);
""" + body + """
        }
        finally
        {
            _c03.EndReturn(returningAt);
        }""" + c[end:]
        c = edit_once(c, """            Interlocked.Decrement(ref _pooledCount);
            writer.ReleaseRetainedBuffer();""", """            Interlocked.Decrement(ref _pooledCount);
            _c03.Drain();
            writer.ReleaseRetainedBuffer();""")
    (root / POOL).write_text(c)


def overlay_writer(root, inventory):
    changes = [
        ("                _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);",
         """                var beforeRent = GC.GetAllocatedBytesForCurrentThread();
                _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
                C03ArrayRentProbe.Record(false, GC.GetAllocatedBytesForCurrentThread() - beforeRent);"""),
        ("        var replacement = ArrayPool<byte>.Shared.Rent(newCapacity);",
         """        var beforeRent = GC.GetAllocatedBytesForCurrentThread();
        var replacement = ArrayPool<byte>.Shared.Rent(newCapacity);
        C03ArrayRentProbe.Record(true, GC.GetAllocatedBytesForCurrentThread() - beforeRent);"""),
    ]
    if inventory:
        changes += [
            ("    private byte[]? _buffer;", """    private byte[]? _buffer;
    private C03PoolProbe? _c03Owner;
    private long _c03LeaseStarted;

    internal void C03BeginLease(C03PoolProbe owner)
    {
        if (_c03Owner is not null)
            owner.Mismatch();
        _c03LeaseStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        _c03Owner = owner;
    }

    internal void C03EndLease(C03PoolProbe? returningTo)
    {
        var owner = Interlocked.Exchange(ref _c03Owner, null);
        if (returningTo is not null && !ReferenceEquals(owner, returningTo))
        {
            returningTo.Mismatch();
            owner?.Mismatch();
        }
        owner?.EndLease(returningTo is not null, _c03LeaseStarted);
    }"""),
            ("""        if (Interlocked.Exchange(ref _active, 0) == 0)
            return false;

        var buffer = Interlocked.Exchange(ref _buffer, null);""",
             """        if (Interlocked.Exchange(ref _active, 0) == 0)
            return false;

        C03EndLease(null);
        var buffer = Interlocked.Exchange(ref _buffer, null);"""),
        ]
    edit(root, WRITER, changes)


def instrument(root, inventory):
    overlay_pool(root, inventory)
    overlay_writer(root, inventory)
    edit(root, TRANSPORT, [
        ("    private readonly Lock _gate = new();",
         """    private readonly Lock _gate = new();
    private readonly C03ReadProbe _c03Read = new();
    internal C03ReadSnapshot CaptureC03Read() => _c03Read.Capture(inner.GetType().FullName ?? inner.GetType().Name);"""),
        ("            read = inner.ReadAsync(cancellationToken);",
         """            var beforeRead = GC.GetAllocatedBytesForCurrentThread();
            read = inner.ReadAsync(cancellationToken);
            var readBytes = GC.GetAllocatedBytesForCurrentThread() - beforeRead;
            if (readBytes > 0)
                _c03Read.Record("ReadStart", readBytes, read.IsCompletedSuccessfully);"""),
        ("""        return read.IsCompletedSuccessfully
            ? read
            : AwaitReadAsync(read);""",
         """        if (read.IsCompletedSuccessfully)
            return read;
        var beforeAwait = GC.GetAllocatedBytesForCurrentThread();
        var result = AwaitReadAsync(read);
        var awaitBytes = GC.GetAllocatedBytesForCurrentThread() - beforeAwait;
        if (awaitBytes > 0)
            _c03Read.Record("ReadAwaitStart", awaitBytes, result.IsCompletedSuccessfully);
        return result;"""),
    ])
    edit(root, RUNTIME_PROJECT, [
        ('      <InternalsVisibleTo Include="SharpLink.UnitTests" />',
         '      <InternalsVisibleTo Include="SharpLink.UnitTests" />\n      <InternalsVisibleTo Include="SharpLink.Benchmarks" />'),
    ])
    (root / PROBE).write_bytes((HERE / "C03ResidualProbe.cs").read_bytes())
    subprocess.run(["git", "add", "-N", str(PROBE)], cwd=root, check=True)
    edit(root, stable.FIXTURE, [
        ("using SharpLink.Server;", "using SharpLink.Server;\nusing SharpLink.Runtime;"),
        ("    internal HandlerCounts CaptureHandlerCounts() => _service.GetCounts();",
         """    internal C03ResidualSnapshot CaptureC03Residual()
        => new(_clientConnection.Session.RuntimeContext.Buffers.CaptureC03Pool(),
            _serverConnection.Session.RuntimeContext.Buffers.CaptureC03Pool(),
            ((ReadOwnershipPipeReader)_clientConnection.Session.Input).CaptureC03Read(),
            ((ReadOwnershipPipeReader)_serverConnection.Session.Input).CaptureC03Read(),
            C03ArrayRentProbe.Capture(), Stopwatch.Frequency);

    internal HandlerCounts CaptureHandlerCounts() => _service.GetCounts();"""),
    ])
    edit(root, stable.RUNNER, [
        ("        var start = GC.GetTotalAllocatedBytes(precise: true);",
         """        var censusBefore = fixture.CaptureC03Residual();
        var start = GC.GetTotalAllocatedBytes(precise: true);"""),
        ("        var drained = GC.GetTotalAllocatedBytes(precise: true);",
         """        var drained = GC.GetTotalAllocatedBytes(precise: true);
        var censusAfter = fixture.CaptureC03Residual();"""),
        ("cpuTicks, boundaryBefore, boundaryAfter, result.Error?.ToString(),",
         "cpuTicks, boundaryBefore, boundaryAfter, censusBefore, censusAfter, result.Error?.ToString(),"),
        ("DiagnosticBoundary BoundaryBefore, DiagnosticBoundary BoundaryAfter, string? WorkerError,",
         "DiagnosticBoundary BoundaryBefore, DiagnosticBoundary BoundaryAfter, global::SharpLink.Runtime.C03ResidualSnapshot CensusBefore, global::SharpLink.Runtime.C03ResidualSnapshot CensusAfter, string? WorkerError,"),
    ])


def difference(a, b, keys):
    d = {k: b[k] - a[k] for k in keys}
    if any(v < 0 for v in d.values()):
        raise RuntimeError("nonmonotone census")
    return d


def pool_settled(s):
    return (s["tracksOwnership"] and not (s["active"] or s["pending"] or s["returning"]
            or s["ownershipMismatches"]) and s["rentStarts"] == s["rentSucceeded"]
            and s["rentSucceeded"] == s["returned"] + s["directReleased"]
            and s["newWriters"] == s["retained"] + s["drops"] + s["drained"] + s["directReleased"])


def event_slice(a, b, count_key, list_key, lost_key):
    if a[lost_key] or b[lost_key]:
        raise RuntimeError("diagnostic event storage overflow; no exact occurrence conclusion")
    events = b[list_key][a[count_key]:b[count_key]]
    if len(b[list_key]) != b[count_key] or [e["ordinal"] for e in events] != list(
            range(a[count_key]+1, b[count_key]+1)):
        raise RuntimeError("missing or unordered diagnostic events")
    return events


def summarize_sample(s, inventory):
    a, b = s["censusBefore"], s["censusAfter"]
    if a["timestampFrequency"] <= 0 or a["timestampFrequency"] != b["timestampFrequency"]:
        raise RuntimeError("invalid monotonic clock")
    row = {"ordinal": s["ordinal"], "kind": s["kind"], "requested": s["requested"],
           "rawBytes": s["totalBytes"], "logicalBytes": s["logicalBytes"], "tailBytes": s["tailBytes"],
           "timestampFrequency": a["timestampFrequency"], "pools": {}, "read": {}}
    for name in ("clientPool", "serverPool"):
        x, y = a[name], b[name]
        if x["tracksOwnership"] != inventory or y["tracksOwnership"] != inventory:
            raise RuntimeError("inventory mode mismatch")
        d = difference(x, y, POOL_KEYS)
        misses = event_slice(x, y, "newWriters", "misses", "lostMisses")
        if sum(e["shellBytes"] for e in misses) != d["shellBytes"] or sum(
                e["activationBytes"] for e in misses) != d["activationBytes"]:
            raise RuntimeError("writer miss bytes do not reconcile")
        row["pools"][name] = {"delta": d, "misses": misses,
                              "before": {k: v for k, v in x.items() if k != "misses"},
                              "after": {k: v for k, v in y.items() if k != "misses"},
                              "settled": pool_settled(x) and pool_settled(y) if inventory else None}
    for name in ("clientRead", "serverRead"):
        x, y = a[name], b[name]
        d = difference(x, y, ("allocatingScopes", "bytes"))
        events = event_slice(x, y, "allocatingScopes", "events", "lostEvents")
        if x["innerType"] != y["innerType"] or sum(e["bytes"] for e in events) != d["bytes"]:
            raise RuntimeError("reader scope bytes or identity mismatch")
        row["read"][name] = {"innerType": y["innerType"], "delta": d, "events": events}
    row["arrayRents"] = difference(a["arrayRents"], b["arrayRents"], a["arrayRents"].keys())
    return row


def summarize(raw, mode, pending):
    common = stable.collect(raw, pending)
    if mode == "raw":
        return common
    inventory = mode.startswith("inventory")
    rows = [summarize_sample(s, inventory) for s in raw["samples"]]
    warm = [summarize_sample(s, inventory) for s in raw["warmupSamples"]]
    rpc = [r for r in rows if r["kind"] == "rpc"]
    totals = {}
    for name in ("clientPool", "serverPool"):
        records = [r["pools"][name] for r in rpc]
        miss = [e for r in records for e in r["misses"]]
        total = {k: sum(r["delta"][k] for r in records) for k in POOL_KEYS}
        total.update({
            "positiveCountMisses": sum(e["observation"]["retained"] > 0 for e in miss),
            "zeroCountMisses": sum(e["observation"]["retained"] == 0 for e in miss),
            "initial": records[0]["before"], "final": records[-1]["after"],
            "newPerWindow": [r["delta"]["newWriters"] for r in records],
            "misses": miss,
            "settledAtAllBoundaries": all(r["pools"][name]["settled"] for r in rows + warm) if inventory else None,
            "lastSixMeasuredWindowsWithoutNew": all(r["delta"]["newWriters"] == 0 for r in records[-6:]),
        })
        if inventory:
            total["meanLeaseUs"] = total["leaseTicks"] * 1e6 / (rpc[0]["timestampFrequency"] *
                max(1, total["returned"] + total["directReleased"]))
            total["meanPublicationUs"] = total["publicationTicks"] * 1e6 / (
                rpc[0]["timestampFrequency"] * max(1, total["returned"]))
        totals[name] = total
    for name in ("clientRead", "serverRead"):
        events = [e for r in rpc for e in r["read"][name]["events"]]
        hist = collections.Counter((e["site"], e["bytes"], e["completedSynchronously"]) for e in events)
        totals[name] = {"innerType": rpc[0]["read"][name]["innerType"], "allocatingScopes": len(events),
                        "bytes": sum(e["bytes"] for e in events),
                        "histogram": [{"site": key[0], "bytesPerScope": key[1], "completedSynchronously": key[2],
                                       "count": n} for key, n in sorted(hist.items())]}
    totals["arrayRents"] = {k: sum(r["arrayRents"][k] for r in rpc) for k in rpc[0]["arrayRents"]}
    totals["outsideRpcNewWriters"] = {name: sum(r["pools"][name]["delta"]["newWriters"]
        for r in rows if r["kind"] != "rpc") for name in ("clientPool", "serverPool")}
    totals["warmupNewWriters"] = {name: [r["pools"][name]["delta"]["newWriters"]
        for r in warm] for name in ("clientPool", "serverPool")}
    settled = not inventory or all(totals[k]["settledAtAllBoundaries"] for k in ("clientPool", "serverPool"))
    return {"raw": common, "totals": totals, "windows": rows, "warmup": warm,
            "status": "DIAGNOSTIC_RECEIPT" if settled else "INCONCLUSIVE_OWNERSHIP_BOUNDARIES"}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--profile", required=True, choices=("pending-timed", "sync-timed"))
    p.add_argument("--mode", required=True, choices=MODES)
    p.add_argument("--output", required=True, type=Path)
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("expected clean evidence branch")
    for path in ("src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json"):
        if git(root, "rev-parse", f"{BASE}:{path}") != git(root, "rev-parse", f"{head}:{path}"):
            raise RuntimeError("shipping or benchmark drift: " + path)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    inventory = args.mode.startswith("inventory")
    warmup = WARMUP_EXTENDED if args.mode == "inventory-extended" else WARMUP_NORMAL
    stable.PENDING_REPEATS = stable.SYNC_REPEATS = REPEATS
    stable.WARMUP = warmup
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    for cpu in allowed:
        t = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        if (t / "physical_package_id").exists() and (t / "core_id").exists():
            cores.setdefault(((t / "physical_package_id").read_text().strip(),
                              (t / "core_id").read_text().strip()), cpu)
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    os.sched_setaffinity(0, chosen)
    report = {"baseline": BASE, "evidenceHead": head, "mode": args.mode, "profile": args.profile,
              "warmupPerWorker": warmup, "repeats": REPEATS, "perWorker": stable.PER_WORKER,
              "affinity": {"available": allowed, "used": chosen, "distinctPhysicalCores": len(cores) >= 4},
              "status": "INCOMPLETE", "driverSha256": digest(Path(__file__)),
              "helperSha256": digest(HERE / "C03ResidualProbe.cs")}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    stable.host_receipt(out, "before")
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    run(["lscpu"], root, out / "cpu.txt", env)
    with tempfile.TemporaryDirectory(prefix="c03-residual-ownership-") as tmp:
        source = Path(tmp) / "source"
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(source), BASE], cwd=root, check=True)
            stable.overlay(source)
            if warmup != WARMUP_NORMAL:
                edit(source, stable.RUNNER, [
                    ("private const int WarmupPerWorker = 32768;",
                     f"private const int WarmupPerWorker = {warmup};")])
            expected = {str(f) for f in stable.HARNESS_FILES}
            if args.mode != "raw":
                instrument(source, inventory)
                expected.update(str(f) for f in (POOL, WRITER, TRANSPORT, RUNTIME_PROJECT, PROBE))
            if set(git(source, "diff", "--name-only").splitlines()) != expected:
                raise RuntimeError("unexpected overlay paths")
            patch = out / "overlay.diff"
            patch.write_text(git(source, "diff") + "\n")
            report["overlaySha256"] = digest(patch)
            save()
            build = out / "build.log"
            try:
                run(["dotnet", "build", str(stable.PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"],
                    source, build, env)
            except subprocess.CalledProcessError:
                print(build.read_text(errors="replace")[-20000:], flush=True)
                raise
            report["binaries"] = {f.name: digest(f) for f in (source / stable.BIN).glob("SharpLink*.dll")}
            save()
            raw_path = out / "receipt.json"
            run(["dotnet", str(stable.DLL), "--rpc-allocation-baseline", "--profile", args.profile,
                 "--concurrency", "8", "--per-worker", str(stable.PER_WORKER), "--repeats", str(REPEATS),
                 "--meter", "off", "--output", str(raw_path)], source, out / "run.log", env)
            raw = json.loads(raw_path.read_text())
            data = summarize(raw, args.mode, args.profile == "pending-timed")
            report["receiptSha256"] = digest(raw_path)
            report["result"] = data
            report["status"] = data.get("status", "RAW_DIAGNOSTIC_RECEIPT")
            save()
            if args.mode == "raw":
                print("Raw", json.dumps(data), flush=True)
            else:
                print("Census", json.dumps(data["totals"]), flush=True)
                for row in data["windows"]:
                    if row["kind"] == "rpc":
                        print("Window", json.dumps({"ordinal": row["ordinal"], "requested": row["requested"],
                            "rawBytes": row["rawBytes"], "pools": {k: {"delta": v["delta"],
                            "retained": v["after"]["retained"], "peak": v["after"]["peakActive"],
                            "settled": v["settled"], "misses": v["misses"]} for k, v in row["pools"].items()},
                            "read": row["read"]}), flush=True)
            print("Decision", report["status"], flush=True)
            return 0 if report["status"] != "INCONCLUSIVE_OWNERSHIP_BOUNDARIES" else 2
        finally:
            stable.host_receipt(out, "after")
            if source.exists():
                subprocess.run(["git", "worktree", "remove", "--force", str(source)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
