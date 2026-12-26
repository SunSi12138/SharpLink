#!/usr/bin/env python3
"""Probe TCP Unary pending-table sites in disposable Git snapshots."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import tempfile
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
BENCH = "test/SharpLink.Benchmarks"
CLIENT = "src/SharpLink.Client"
TABLE = f"{CLIENT}/PendingRequestTable.cs"
STORAGE = f"{CLIENT}/PendingRequestTable.Storage.cs"
PUBLICATION = f"{CLIENT}/PendingRequestTable.Publication.cs"
FIXTURE = f"{BENCH}/RpcAllocationBaselineFixture.cs"
LEVELS = (1, 8, 16, 32, 64)
ENV = {**os.environ, "DOTNET_TieredCompilation": "0", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"}


def require(ok, message):
    if not ok:
        raise ValueError(message)


def once(source, anchor, replacement):
    require(source.count(anchor) == 1, f"Expected a unique anchor {anchor!r}")
    return source.replace(anchor, replacement)


def timed(source, site, statement, indent=8, lost=None):
    space = "\n" + " " * indent
    timer = f"start{site}"
    end = f"PendingTrace.End(PendingSite.{site}, {timer}" + (f", {lost}" if lost else "") + ");"
    return once(source, statement, space.join((f"var {timer} = Stopwatch.GetTimestamp();", statement, end)))


def observe(source, site, indent):
    gap = "\n" + " " * indent
    # Keep the compiler's actual lock lowering (object or System.Threading.Lock).
    lock = "lock (current.CompletionGate)" + gap + "{"
    source = once(source, lock, "var gateStart = Stopwatch.GetTimestamp();" + gap + lock +
                  gap + f"    PendingTrace.End(PendingSite.{site}Gate, gateStart);")
    source = once(source, "ref var slot = ref ReadSlot(id);",
                  "var readStart = Stopwatch.GetTimestamp();\n        ref var slot = ref ReadSlot(id);")
    read = "var current = Volatile.Read(ref slot);"
    return once(source, read, read + gap + f"PendingTrace.End(PendingSite.{site}Read, readStart);")


def patches(commit):
    def read(path):
        return subprocess.check_output(["git", "show", f"{commit}:{path}"], cwd=ROOT, text=True, encoding="utf-8")

    table = read(TABLE)
    dispatch = table[table.index("    public bool Dispatch("):table.index("    public bool DispatchError(")]
    modified = observe(dispatch, "Response", 12)
    modified = timed(modified, "RemoveCas", "var exchanged = Interlocked.CompareExchange(ref slot, null, current);",
                     16, "!ReferenceEquals(exchanged, current)")
    table = once(table, dispatch, modified)

    # Only the typed registration path serves Add. Leave stream registration and terminal races untouched.
    register = table[table.index("    private bool TryRegister<T>("):table.index("    private bool TryRegister(")]
    modified = once(register, "if (TryInstallInline(call, id))",
                    "var installed = TryInstallInline(call, id);\n                    if (installed)")
    modified = timed(modified, "InlineAttempt", "var installed = TryInstallInline(call, id);", 20, "!installed")
    modified = timed(modified, "PrepareFlat", "slots = PrepareFlatSlots(out reservedIndex);", 16)
    check = ("Volatile.Read(ref slots[index]) is not null ||\n"
             "                        index == reservedIndex && Volatile.Read(ref _inlineSlot) is not null")
    modified = once(modified, f"if ({check})", f"var occupied = {check};\n                    if (occupied)")
    modified = timed(modified, "ProbeSlot", f"var occupied = {check};", 20, "occupied")
    modified = once(modified, "Interlocked.CompareExchange(ref slots[index], call, null)",
                    "PendingTrace.Insert(ref slots[index], call, PendingSite.InsertCas)")
    modified = timed(modified, "FullRoundYield", "Thread.Yield();", 16)
    table = once(table, register, modified)
    table = timed(table, "Reserve", "var active = Interlocked.Increment(ref _activeSlots);")
    table = once(table, "var startReserve = Stopwatch.GetTimestamp();",
                 "var clockStart = Stopwatch.GetTimestamp();\n        PendingTrace.End(PendingSite.ClockPair, clockStart);\n"
                 "        var startReserve = Stopwatch.GetTimestamp();")
    table = timed(table, "NextId", "var id = Interlocked.Increment(ref _nextId);")
    release = table[table.index("    private void ReleaseCapacity()"):table.index("    private void SignalSlotAvailable()")]
    table = once(table, release, timed(release, "Release", "var remaining = Interlocked.Decrement(ref _activeSlots);"))
    storage = once(read(STORAGE), "Interlocked.CompareExchange(ref _inlineSlot, call, null)",
                   "PendingTrace.Insert(ref _inlineSlot, call, PendingSite.InlineCas)")
    storage = timed(storage, "AllocateArray", "slots = new PendingCall?[_capacity];", 16)
    fixture = once(read(FIXTURE), "    internal Guid PhysicalSession =>",
                   "    internal PendingRequestTable PendingTable => _clientConnection.PendingCalls;\n"
                   "    internal Guid PhysicalSession =>")
    return fixture, {TABLE: table, STORAGE: storage, PUBLICATION: observe(read(PUBLICATION), "Publish", 8)}


def validate(row, n, trace, was_flat):
    require(row["calls"] == n and row["elapsedTicks"] > 0 and type(row["flat"]) is bool, "bad window")
    sites = row["sites"]
    if not trace:
        require(sites is None, "plain build contains tracing")
        return

    def count(site):
        return sites[site]["count"]

    def wins(site):
        return count(site) - sites[site]["lost"]

    for site, values in sites.items():
        require(all(type(v) is int and v >= 0 for v in values.values()) and
                values["maxTicks"] <= values["totalTicks"] and wins(site) >= 0 and
                values["atLeast10Us"] <= values["atLeast1Us"] <= count(site) - values["zeroTicks"] and
                values["threads"] <= count(site) and values["busiestThreadSamples"] <= count(site), site)
    for site in ("ClockPair", "Reserve", "Release", "PublishRead", "PublishGate", "ResponseRead", "ResponseGate"):
        require(count(site) == n, f"missing or duplicate samples at {site}")
    require(wins("RemoveCas") == n, "removal count")
    require(wins("InlineAttempt") == wins("InlineCas") and count("InlineCas") <= count("InlineAttempt"),
            "inline handoff")
    require(wins("InsertCas") + wins("InlineCas") == n, "registration count")
    require(wins("ProbeSlot") == count("InsertCas"), "probe count")
    require(count("NextId") == count("InlineAttempt") + count("ProbeSlot"), "ID count")
    require(count("AllocateArray") == int(row["flat"]) - int(was_flat) and
            count("AllocateArray") <= count("PrepareFlat"), "storage transition")


def build(root, log, fixture, changes, trace):
    (root / FIXTURE).write_text(fixture, encoding="utf-8")
    program = (HERE / "Program.cs.txt").read_text(encoding="utf-8")
    if trace:
        for name, source in changes.items():
            (root / name).write_text(source, encoding="utf-8")
        (root / CLIENT / "PendingTrace.cs").write_bytes((HERE / "Trace.cs.txt").read_bytes())
        program = "#define TRACE_PENDING\n" + program
    (root / BENCH / "Program.cs").write_text(program, encoding="utf-8")
    with log.open("wb") as stream:
        subprocess.run(["dotnet", "build", f"{BENCH}/SharpLink.Benchmarks.csproj", "-c", "Release", "-f", "net10.0",
                        "--disable-build-servers", "-p:SharpLinkBuildRoot=", "-p:EnableSourceLink=false",
                        "-p:EnableSourceControlManagerQueries=false", "-p:ContinuousIntegrationBuild=false"],
                       cwd=root, env=ENV, stdout=stream, stderr=subprocess.STDOUT, check=True, timeout=600)


def summarize(out):
    with (out / "sites.csv").open("w", newline="", encoding="utf-8") as stream:
        writer = csv.writer(stream)
        writer.writerow(("concurrency", "phase", "site", "count", "lost", "threads", "busiestThreadSamples",
                         "zeroTicks", "meanNs", "maxNs", "atLeast1Us", "atLeast10Us"))
        for line in (out / "raw.jsonl").read_text(encoding="utf-8").splitlines():
            row = json.loads(line)
            if row["mode"] != "trace":
                continue
            ns = 1e9 / row["tickHz"]
            for phase in ("warmup", "steady"):
                for site, data in row[phase]["sites"].items():
                    n = data["count"]
                    writer.writerow((row["concurrency"], phase, site, n, data["lost"], data["threads"],
                                     data["busiestThreadSamples"], data["zeroTicks"],
                                     data["totalTicks"] * ns / n if n else None, data["maxTicks"] * ns if n else None,
                                     data["atLeast1Us"], data["atLeast10Us"]))


def snapshot_sdk(roots):
    versions = {subprocess.check_output(["dotnet", "--version"], cwd=root, env=ENV, text=True).strip()
                for root in roots}
    require(len(versions) == 1 and all(versions), "missing or inconsistent snapshot SDKs")
    return versions.pop()


def run():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, nargs="?")
    parser.add_argument("--revision", default="HEAD")
    parser.add_argument("--concurrency", type=int, choices=LEVELS, nargs="+", default=LEVELS)
    parser.add_argument("--warmup", type=int, default=16384)
    parser.add_argument("--samples", type=int, default=65536)
    parser.add_argument("--check", action="store_true", help="check git source anchors only, without dotnet")
    args = parser.parse_args()
    if len(set(args.concurrency)) != len(args.concurrency) or any(
            n <= 0 or n % c for c in args.concurrency for n in (args.warmup, args.samples)):
        parser.error("Use distinct concurrency levels and positive divisible window sizes.")
    commit = subprocess.check_output(["git", "rev-parse", "--verify", "--end-of-options",
                                      args.revision + "^{commit}"], cwd=ROOT, text=True).strip()
    fixture, changes = patches(commit)
    if args.check:
        print(f"Validated pending probe source anchors for {commit}")
        return
    if not args.output:
        parser.error("output directory required")
    out = args.output.resolve()
    out.mkdir(parents=True)
    quota = Path("/sys/fs/cgroup/cpu.max")
    machine = dict(revision=commit, platform=platform.platform(), cpu=platform.processor(),
                   affinity=sorted(os.sched_getaffinity(0)) if hasattr(os, "sched_getaffinity") else None,
                   rootCpuMax=quota.read_text().strip() if quota.exists() else None,
                   run=os.getenv("GITHUB_RUN_ID"), tiered=ENV["DOTNET_TieredCompilation"],
                   processorOverride=ENV.get("DOTNET_PROCESSOR_COUNT"),
                   probe={p: hashlib.sha256((HERE / p).read_bytes()).hexdigest()
                          for p in ("run.py", "Trace.cs.txt", "Program.cs.txt")})
    with tempfile.TemporaryDirectory(prefix="sl-pending-") as tmp:
        archive = Path(tmp) / "source.zip"
        subprocess.run(["git", "archive", "--format=zip", "-o", archive, commit, "src", "test", "assets",
                        "global.json", "Directory.Build.props", "Directory.Packages.props", ".editorconfig", "README.md"],
                       cwd=ROOT, check=True)
        roots = {mode: Path(tmp) / mode for mode in ("plain", "trace")}
        with zipfile.ZipFile(archive) as package:
            for root in roots.values():
                package.extractall(root)
        machine["sdk"] = snapshot_sdk(roots.values())
        (out / "machine.json").write_text(json.dumps(machine, indent=2) + "\n", encoding="utf-8")
        for mode, root in roots.items():
            build(root, out / f"build-{mode}.log", fixture, changes, mode == "trace")
        platform_key = None
        with (out / "raw.jsonl").open("w", encoding="utf-8") as raw:
            for index, c in enumerate(args.concurrency):
                for mode in (("trace", "plain") if index % 2 else ("plain", "trace")):
                    log = out / f"{mode}-c{c}.log"
                    with log.open("wb") as stream:
                        subprocess.run(["dotnet", f"{BENCH}/bin/Release/net10.0/SharpLink.Benchmarks.dll",
                                        str(c), str(args.warmup), str(args.samples)],
                                       cwd=Path(tmp) / mode, env=ENV, stdout=stream, stderr=subprocess.STDOUT,
                                       check=True, timeout=180)
                    row, = [json.loads(line) for line in log.read_bytes().splitlines() if line.startswith(b"{")]
                    require(row["concurrency"] == c and row["tickHz"] > 0 and row["runtime"].startswith("10."),
                            "unexpected run")
                    key = tuple(row[k] for k in ("runtime", "tickHz", "serverGc", "processors", "capacity"))
                    require(platform_key in (None, key), "runtime settings changed")
                    platform_key = key
                    validate(row["warmup"], args.warmup, mode == "trace", False)
                    validate(row["steady"], args.samples, mode == "trace", row["warmup"]["flat"])
                    print(json.dumps(dict(mode=mode, **row)), file=raw, flush=True)
                    print(f"{mode} c{c} validated", flush=True)
    summarize(out)


if __name__ == "__main__":
    run()
