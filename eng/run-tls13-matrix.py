#!/usr/bin/env python3
"""Run prepared TLS 1.3 unary RPCs using an already-built SharpLink.Benchmarks.dll.

python3 eng/run-tls13-matrix.py --dll path/to/SharpLink.Benchmarks.dll --output results --smoke

For paired runs, build the pinned v3.3.0 baseline and 5.0 candidate in separate directories. Both must emit
schema 2. Supply each full lower-case git SHA from its build. The runner records DLL hashes
and passes the supplied labels to the benchmark. Verify the source of each build separately.

python3 eng/run-tls13-matrix.py --dll "$candidate_dll" --commit "$candidate_sha" \\
    --baseline-dll "$baseline_dll" --baseline-commit "$baseline_sha" --output results --repeat 4

Select one request size per output directory. Omit --payload-kib or use 0 for Add
(including older schema 2 DLLs). Use 4, 16 or 64 for a Memory<byte> request and
an Int32 reply. Both builds in a pair must support the selected request size.

Each pair runs baseline first on odd repetitions and candidate first on even repetitions.
Use at least two repetitions. Even counts give each version equal turns running first.
The baseline/ and candidate/ directories retain single-version evidence. Root summary.json
records each pair's raw files, measurements, delta (candidate minus baseline) and changePercent
(100 times delta divided by baseline, null for a zero baseline). Root summary.md reports
medians of paired differences. Inspect the spread and both orders before drawing conclusions.

Every timing or write observation starts a fresh process. Smoke retains all combinations.
A successful run establishes consistent workload evidence, without a performance threshold.
"""

import argparse
from datetime import datetime, timezone
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import re
from statistics import median
import subprocess
import sys
from uuid import UUID

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "eng/perf"))
from baseline import COMMIT as BASELINE

SCHEMA_VERSION = 2
ADD_SHAPE = "prepared-generated-unary-int32-int32-to-int32"
DEFAULT_CONCURRENCY = (1, 8, 32)
ALL_CONCURRENCY = (1, 8, 16, 32, 64)
PROFILES = {"balanced": "Balanced", "low-latency": "LowLatency"}
TLS13_CIPHERS = {
    "TLS_AES_128_GCM_SHA256", "TLS_AES_256_GCM_SHA384", "TLS_CHACHA20_POLY1305_SHA256",
    "TLS_AES_128_CCM_SHA256", "TLS_AES_128_CCM_8_SHA256",
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def write_json(path, value):
    with path.open("x", encoding="utf-8") as stream:
        json.dump(value, stream, indent=2, allow_nan=False)
        stream.write("\n")


def read_json(path):
    def unique(pairs):
        result = {}
        for key, value in pairs:
            require(key not in result, f"Duplicate JSON key {key}")
            result[key] = value
        return result

    def invalid(value):
        raise ValueError(f"Invalid JSON number {value}")

    return json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique, parse_constant=invalid)


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def integer(value, minimum=1):
    return type(value) is int and minimum <= value <= 2**63 - 1


def plan(repeat, concurrencies):
    for iteration in range(1, repeat + 1):
        # Reverse the two profile runs on even repetitions to vary ordering.
        profiles = list(PROFILES) if iteration % 2 else list(reversed(PROFILES))
        for mode in ("timing", "writes"):
            for auth in ("tls", "mtls"):
                for workers in concurrencies:
                    for profile in profiles:
                        name = f"r{iteration:02d}-{auth}-c{workers}-{profile}-{mode}"
                        yield dict(name=name, repetition=iteration, auth=auth, concurrency=workers,
                                   profile=profile, mode=mode)


def timing_metrics(data, operations, workers):
    frequency, elapsed = data["frequency"], data["elapsedTicks"]
    cpu, latency = data["processCpuTimeSpanTicks"], data["latencyTicks"]
    require(integer(frequency) and integer(elapsed) and integer(cpu, 0), "Invalid tick counters")
    require(isinstance(latency, list) and len(latency) == operations and
            all(integer(t, 0) and t <= elapsed for t in latency), "Invalid RPC latency samples")
    require(0 < sum(latency) <= elapsed * workers, "Invalid sum of worker latencies")
    qps = operations * frequency / elapsed
    reported = data["operationsPerSecond"]
    require(type(reported) in (int, float) and math.isclose(qps, reported, rel_tol=1e-12),
            "Throughput disagrees with elapsed ticks")
    require(data["allocationCounter"] == "GC.GetTotalAllocatedBytes(precise: true)" and
            data["allocationWindow"] == "worker-launch-through-logical-completion",
            "Unexpected allocation counter or window")
    start, end = data["processAllocatedBytesStart"], data["processAllocatedBytesEnd"]
    total, per_rpc = data["processAllocatedBytes"], data["processAllocatedBytesPerRpc"]
    require(integer(start, 0) and integer(end) and integer(total) and end - start == total,
            "Invalid process allocation counters")
    require(type(per_rpc) in (int, float) and math.isclose(total / operations, per_rpc, rel_tol=1e-12),
            "Process B/RPC disagrees with allocation counters")
    metrics = {"rpcPerSecond": qps, "cpuUsPerRpc": cpu / (10 * operations),
               "processAllocatedBytes": total, "processAllocatedBytesPerRpc": total / operations}
    ordered = sorted(latency)
    for percentile in (50, 95, 99):
        ticks = data[f"p{percentile}Ticks"]
        require(integer(ticks, 0) and ticks == ordered[(operations * percentile - 1) // 100],
                f"Incorrect p{percentile}")
        metrics[f"p{percentile}Us"] = ticks * 1_000_000 / frequency
    return metrics


def write_metrics(data, operations, workers, profile, payload_kib=0):
    def sample(key):
        entry = data[key]
        count, size, small = entry["calls"], entry["bytes"], entry["atMost256Bytes"]
        require(integer(count) and integer(size) and integer(small, 0) and small <= count,
                f"Invalid {key} counters")
        require(size >= small + 257 * (count - small) and (small != count or size <= 256 * count),
                f"Inconsistent {key} size distribution")
        return count, size, small

    batches, batch_bytes, _ = sample("pumpBatches")
    client, sent, small_client = sample("clientSslStreamWriteAsync")
    server, received, small_server = sample("serverSslStreamWriteAsync")
    require(sent + received == batch_bytes, "Pump bytes disagree with SslStream plaintext bytes")
    # Bound the average framing and small arguments/reply without assuming a codec header size.
    # Each request must carry the full payload plus framing, even when writes are batched or split.
    minimum = 16 * operations  # ProtocolV3Constants.HeaderBytes, one frame per direction per RPC.
    overhead = sent - payload_kib * 1024 * operations
    require(minimum + 8 * operations <= overhead <= 256 * operations, "Unexpected client plaintext bytes for request size")
    require(minimum <= received <= 256 * operations, "Unexpected server plaintext bytes for Int32 reply")
    # This generated unary has one request and one response and each worker awaits its reply.
    # A nonempty pump batch can carry at most one frame per worker in the same direction.
    max_frames = 1 if profile == "low-latency" else workers
    require(2 * operations // max_frames <= batches <= 2 * operations, "Invalid unary send batch count")
    require(client >= operations // max_frames and server >= operations // max_frames,
            "Insufficient writes for the completed unary calls")
    require(client + server >= batches, "A nonempty pump flush has no observed SslStream write")
    return {
        "pumpBatchesPerRpc": batches / operations,
        "clientWritesPerRpc": client / operations,
        "serverWritesPerRpc": server / operations,
        "sslWritesPerRpc": (client + server) / operations,
        "smallSslWritesPerRpc": (small_client + small_server) / operations,
        "plaintextBytesPerRpc": batch_bytes / operations,
    }


def validate(report, run, manifest, sessions):
    operations = manifest["operations"]
    expected = dict(schemaVersion=SCHEMA_VERSION, commit=manifest["commit"], configuration="Release",
                    transport="tcp-loopback-same-process", shape=manifest.get("shape", ADD_SHAPE),
                    tlsProtocol="Tls13", mutualAuthentication=run["auth"] == "mtls", sameSessionDrained=True,
                    mode=run["mode"], runtimeProfile=PROFILES[run["profile"]], concurrency=run["concurrency"],
                    warmupOperations=4096, operations=operations)
    for key, value in expected.items():
        require(type(report[key]) is type(value) and report[key] == value, f"Expected {key}={value!r}")
    # Tls13RpcRunner.CheckSecurity validates both actual streams and compares the peer DER
    # to this process's issued leaf. No private keys or certificates are persisted here.
    require(report["cipher"] in TLS13_CIPHERS, "Unexpected TLS 1.3 cipher suite")
    session = report["physicalSession"]
    require(isinstance(session, str) and str(UUID(session)) == session and UUID(session).int != 0 and
            session not in sessions, "Missing, invalid or repeated physical session")
    sessions.add(session)
    environment = {key: report[key] for key in ("framework", "operatingSystem", "architecture", "processors")}
    require(all(isinstance(environment[k], str) and environment[k].strip()
                for k in ("framework", "operatingSystem", "architecture")) and
            environment["framework"].startswith(".NET ") and integer(environment["processors"]),
            "Missing runtime identity")
    if run["mode"] == "timing":
        require(report["writes"] is None, "Write probe present during timing")
        metrics = timing_metrics(report["timing"], operations, run["concurrency"])
    else:
        require(report["timing"] is None, "Write diagnostics must not emit timings")
        metrics = write_metrics(report["writes"], operations, run["concurrency"], run["profile"],
                                manifest.get("payloadKiB", 0))
    return environment, dict(**run, physicalSession=session, cipher=report["cipher"], metrics=metrics)


def summarize(rows, repeat, concurrencies, field="metrics"):
    groups = []
    for auth in ("tls", "mtls"):
        for concurrency in concurrencies:
            for profile in PROFILES:
                group = dict(auth=auth, concurrency=concurrency, profile=profile)
                matching = [row for row in rows if all(row[key] == value for key, value in group.items())]
                for mode in ("timing", "writes"):
                    samples = [row for row in matching if row["mode"] == mode]
                    require(sorted(row["repetition"] for row in samples) == list(range(1, repeat + 1)),
                            f"Missing or duplicate {mode} results for {group}")
                    group[mode] = {key: median(row[field][key] for row in samples)
                                   for key in samples[0][field]}
                groups.append(group)
    return groups


def markdown(summary, manifest):
    lines = [
        "# TLS 1.3 loopback RPC",
        "",
        f"Commit `{manifest['commit']}`",
        "",
        f"{len(summary['runs'])} of {len(manifest['plan'])} processes validated. "
        f"Each process warms up with 4,096 RPCs and measures {manifest['operations']:,} more.",
        "",
    ]
    if "payloadKiB" in manifest:
        lines.extend([f"Request `Memory<byte>` ({manifest['payloadKiB']} KiB), reply `Int32`.", ""])
    if not summary["passed"]:
        lines.extend(["**Incomplete matrix.**", "", summary["error"]])
    else:
        lines.extend([
            f"Medians across {manifest['repeat']} repetition(s) per configuration. "
            "Timing uses the built-in TCP transport on one prepared connection. "
            "CPU covers both endpoints and includes two allocation counter reads outside the wall-clock interval.",
            "",
            "Process B measures managed allocations between worker launch and logical completion using "
            "`GC.GetTotalAllocatedBytes(precise: true)`. B/RPC divides this total by completed RPCs. "
            "The total includes both endpoints, runtime activity and benchmark tasks, timers and continuations. "
            "It excludes native memory, handshake, warmup, sample array creation, post-run drain checks "
            "and reporting. These totals cannot isolate SharpLink allocations.",
            "",
            "The independent write runs count nonempty pump batches and calls to "
            "`SslStream.WriteAsync` on each side. These measurements cannot identify "
            "system calls, TLS record boundaries or TCP packet counts.",
            "",
            "| Auth | Workers | Profile | RPC/s | CPU µs/RPC | Process B | Process B/RPC | p50 µs | p95 µs | p99 µs | "
            "Batches/RPC | Client writes/RPC | Server writes/RPC | Writes ≤256 B/RPC |",
            "|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|",
        ])
        for group in summary["medians"]:
            t, w = group["timing"], group["writes"]
            lines.append(
                f"| {group['auth']} | {group['concurrency']} | {group['profile']} | "
                f"{t['rpcPerSecond']:.0f} | {t['cpuUsPerRpc']:.2f} | "
                f"{t['processAllocatedBytes']:,} | {t['processAllocatedBytesPerRpc']:.2f} | {t['p50Us']:.2f} | "
                f"{t['p95Us']:.2f} | {t['p99Us']:.2f} | {w['pumpBatchesPerRpc']:.3f} | "
                f"{w['clientWritesPerRpc']:.3f} | {w['serverWritesPerRpc']:.3f} | {w['smallSslWritesPerRpc']:.3f} |")
    return "\n".join(lines) + "\n"


def observe(output, log, run, manifest, sessions):
    name = run["name"]
    raw = output / "raw" / f"{name}.json"
    command = ["dotnet", manifest["benchmarkDll"], "--tls13-rpc", run["auth"], str(run["concurrency"]),
               str(manifest["operations"]), run["mode"], run["profile"], str(raw)]
    if "payloadKiB" in manifest:
        command.append(str(manifest["payloadKiB"]))
    with log.open("xb") as stream:
        subprocess.run(command, cwd=ROOT, check=True, timeout=450, stdout=stream, stderr=subprocess.STDOUT,
                       env={**os.environ, "SHARPLINK_BENCHMARK_SHA": manifest["commit"]})
    report = read_json(raw)
    environment, row = validate(report, run, manifest, sessions)
    row.update(raw=f"raw/{name}.json", sha256=sha256(raw))
    writes = report["writes"]
    # Keep the integer totals for exact comparisons without changing the schema 2 Add metrics.
    plaintext = None if writes is None else (writes["clientSslStreamWriteAsync"]["bytes"],
                                              writes["serverSslStreamWriteAsync"]["bytes"])
    return environment, row, plaintext


def check_matrix(output, manifest, rows):
    dll = Path(manifest["benchmarkDll"])
    require(sha256(dll) == manifest["benchmarkDllSha256"], "Benchmark DLL changed during run")
    for name, expected in manifest["sharpLinkDlls"].items():
        require(sha256(dll.parent / name) == expected, f"{name} changed during run")
    require({p.name for p in (output / "raw").iterdir()} ==
            {run["name"] + ".json" for run in manifest["plan"]}, "Unexpected raw file set")
    for row in rows:
        require(sha256(output / row["raw"]) == row["sha256"], f"{row['raw']} changed during run")
    return summarize(rows, manifest["repeat"], manifest["concurrency"])


def compare(run, observations):
    a, b = observations["baseline"], observations["candidate"]
    require(a["cipher"] == b["cipher"], "Different TLS ciphers in pair")
    pair = dict(**run, order=list(observations), cipher=a["cipher"])
    for version, row in observations.items():
        pair[version] = dict(raw=f"{version}/{row['raw']}", sha256=row["sha256"],
                             physicalSession=row["physicalSession"], metrics=row["metrics"])
    pair["delta"] = {k: b["metrics"][k] - value for k, value in a["metrics"].items()}
    pair["changePercent"] = {k: 100 * delta / a["metrics"][k] if a["metrics"][k] else None
                             for k, delta in pair["delta"].items()}
    return pair


def paired_markdown(summary):
    lines = ["# Paired TLS 1.3 loopback RPC", ""]
    if "payloadKiB" in summary:
        lines.extend([f"Request `Memory<byte>` ({summary['payloadKiB']} KiB), reply `Int32`.", ""])
    for version, commit in summary["commits"].items():
        lines.append(f"- [{version}]({version}/summary.md) `{commit}`")
    if not summary["passed"]:
        lines.extend(["", "**Incomplete matrix.**", "", summary["error"]])
    else:
        lines.extend([
            "", f"Median candidate minus baseline difference across {summary['repeat']} adjacent pairs "
            f"per configuration, with {summary['operations']:,} measured RPCs per process. "
            "Timing and write probes use separate processes. See [individual pairs](summary.json) "
            "for both measurements, order and raw evidence. No performance threshold is applied.", "",
            "| Auth | Workers | Profile | Δ RPC/s | Δ CPU µs/RPC | Δ p99 µs | Δ Process B/RPC | Δ Writes/RPC |",
            "|---|---:|---|---:|---:|---:|---:|---:|",
        ])
        for group in summary["medianDeltas"]:
            t, w = group["timing"], group["writes"]
            lines.append(
                f"| {group['auth']} | {group['concurrency']} | {group['profile']} | "
                f"{t['rpcPerSecond']:+.0f} | {t['cpuUsPerRpc']:+.2f} | {t['p99Us']:+.2f} | "
                f"{t['processAllocatedBytesPerRpc']:+.2f} | {w['sslWritesPerRpc']:+.3f} |")
    return "\n".join(lines) + "\n"


def write_summary(output, summary, report):
    write_json(output / "summary.json", summary)
    with (output / "summary.md").open("x", encoding="utf-8") as stream:
        stream.write(report)


def run_matrix(args, manifests):
    paired = len(manifests) == 2
    outputs = {v: args.output / v if paired else args.output for v in manifests}
    runs = manifests["candidate"]["plan"]
    workload = {}
    if args.payload_kib:
        workload = dict(payloadKiB=args.payload_kib,
                        shape=f"prepared-generated-unary-memory-byte-{args.payload_kib}kib-to-int32")
    summaries = {}
    hashes = {}
    for version, manifest in manifests.items():
        manifest.update(workload)
        output = outputs[version]
        (output / "raw").mkdir(parents=True)
        (output / "logs").mkdir()
        write_json(output / "manifest.json", manifest)
        hashes[output] = sha256(output / "manifest.json")
        summaries[version] = dict(schemaVersion=SCHEMA_VERSION, passed=False, commit=manifest["commit"],
                                  runs=[], medians=[], **workload)

    # Keep each mode and workload adjacent across versions. Reverse order on even repetitions.
    versions = tuple(manifests)
    schedule = [(run, versions if run["repetition"] % 2 else versions[::-1]) for run in runs]
    if paired:
        commits = {v: m["commit"] for v, m in manifests.items()}
        write_json(args.output / "manifest.json", dict(
            schemaVersion=1, commits=commits, **workload, manifestSha256={v: hashes[outputs[v]] for v in manifests},
            plan=[dict(name=run["name"], order=order) for run, order in schedule]))
        hashes[args.output] = sha256(args.output / "manifest.json")
        comparison = dict(schemaVersion=1, passed=False, performanceDecision="not-assessed", commits=commits,
                          repeat=args.repeat, operations=args.operations, pairs=[], medianDeltas=[], **workload)

    sessions = set()
    current = "setup"
    log = None
    total = len(runs) * len(manifests)
    try:
        for run, order in schedule:
            observations = {}
            pair_bytes = {}
            for version in order:
                current = f"{version}/{run['name']}" if paired else run["name"]
                log = outputs[version] / "logs" / f"{run['name']}.log"
                print(f"[{len(sessions) + 1}/{total}] {current}", flush=True)
                environment, row, pair_bytes[version] = observe(
                    outputs[version], log, run, manifests[version], sessions)
                summary = summaries[version]
                require(summary.setdefault("runtime", environment) == environment, "Runtime identity changed")
                summary["runs"].append(row)
                observations[version] = row
            if paired:
                require(summaries["baseline"]["runtime"] == summaries["candidate"]["runtime"],
                        "Different runtime identities in pair")
                require(pair_bytes["baseline"] == pair_bytes["candidate"],
                        "Different client or server plaintext byte totals in pair")
                comparison["pairs"].append(compare(run, observations))

        current = "matrix"
        log = None
        require(len(sessions) == total, "Incomplete matrix")
        for output, digest in hashes.items():
            require(sha256(output / "manifest.json") == digest, f"Manifest changed in {output}")
        for version, summary in summaries.items():
            summary["medians"] = check_matrix(outputs[version], manifests[version], summary["runs"])
        if paired:
            comparison["medianDeltas"] = summarize(comparison["pairs"], args.repeat, args.concurrency, "delta")
            comparison["passed"] = True
        for summary in summaries.values():
            summary["passed"] = True
    except (KeyError, TypeError, ValueError, OverflowError, OSError, subprocess.SubprocessError) as error:
        message = f"{current} failed ({type(error).__name__}) {error}"
        print(message, file=sys.stderr)
        for summary in summaries.values():
            summary["error"] = message
        if paired:
            comparison["error"] = message
        if log and log.is_file():
            print(log.read_text(encoding="utf-8", errors="replace")[-4096:], file=sys.stderr)
    for version, summary in summaries.items():
        write_summary(outputs[version], summary, markdown(summary, manifests[version]))
    if paired:
        write_summary(args.output, comparison, paired_markdown(comparison))
    return 0 if summaries["candidate"]["passed"] else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", required=True, type=Path, help="Built Release SharpLink.Benchmarks.dll")
    parser.add_argument("--output", required=True, type=Path, help="New or empty artifact directory")
    parser.add_argument("--repeat", type=int, help="Repetitions per combination (single 3, paired 4, smoke 1 or 2)")
    parser.add_argument("--concurrency", nargs="+", type=int, choices=ALL_CONCURRENCY,
                        help="Unique worker counts (single 1 8 32, paired 1 8 16 32 64)")
    parser.add_argument("--operations", type=int, help="RPCs per measurement (default 16384, smoke 512)")
    parser.add_argument("--payload-kib", choices=("0", "4", "16", "64"), action="append",
                        help="One request size per output directory (default 0 for Add)")
    parser.add_argument("--smoke", action="store_true", help="Shorter defaults, same matrix and checks")
    parser.add_argument("--commit", help="Benchmark source revision (single run defaults to checkout HEAD)")
    parser.add_argument("--baseline-dll", type=Path, help="Built Release baseline for paired runs")
    parser.add_argument("--baseline-commit", help="Full git SHA for --baseline-dll")
    args = parser.parse_args()
    if args.payload_kib and len(args.payload_kib) > 1:
        parser.error("Use --payload-kib once per output directory")
    args.payload_kib = int(args.payload_kib[0]) if args.payload_kib else 0
    paired = args.baseline_dll is not None
    if paired != (args.baseline_commit is not None) or (paired and args.commit is None):
        parser.error("Paired runs require --baseline-dll, --baseline-commit and --commit")
    if args.concurrency is None:
        args.concurrency = ALL_CONCURRENCY if paired else DEFAULT_CONCURRENCY
    args.dll = args.dll.resolve()
    args.output = args.output.resolve()
    if args.repeat is None:
        if args.smoke:
            args.repeat = 2 if paired else 1
        else:
            args.repeat = 4 if paired else 3
    if paired and args.repeat < 2:
        parser.error("Paired runs require --repeat >= 2 for both execution orders")
    if args.operations is None:
        args.operations = 512 if args.smoke else 16384
    if len(set(args.concurrency)) != len(args.concurrency):
        parser.error("Require unique --concurrency values")
    if (args.repeat < 1 or not 128 <= args.operations <= 1_000_000 or
            any(args.operations % workers for workers in args.concurrency)):
        parser.error("Require positive --repeat and --operations in [128, 1000000] divisible by every worker count")
    if not args.dll.is_file() or args.dll.name != "SharpLink.Benchmarks.dll":
        parser.error("--dll must point to an existing SharpLink.Benchmarks.dll")
    if paired:
        args.baseline_dll = args.baseline_dll.resolve()
        if not args.baseline_dll.is_file() or args.baseline_dll.name != args.dll.name:
            parser.error("--baseline-dll must point to an existing SharpLink.Benchmarks.dll")
        if args.baseline_commit != BASELINE:
            parser.error("--baseline-commit must match the pinned v3.3.0 release")
        if args.baseline_dll.samefile(args.dll) or args.baseline_commit == args.commit:
            parser.error("Paired runs require distinct DLL paths and commits")
    if args.output.exists() and (not args.output.is_dir() or any(args.output.iterdir())):
        parser.error("--output must be a new or empty directory")
    checkout = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    commit = args.commit if args.commit is not None else checkout
    if not re.fullmatch("[0-9a-f]{40}", commit):
        parser.error("--commit must be a full lower-case git SHA")
    # The caller's commit label and on-disk hashes describe the inputs. They cannot
    # independently prove that the DLL was compiled from this checkout.
    common = dict(schemaVersion=SCHEMA_VERSION, startedUtc=datetime.now(timezone.utc).isoformat(),
                  checkoutCommit=checkout, runnerSha256=sha256(Path(__file__)),
                  python=platform.python_version(), host=platform.platform(),
                  smoke=args.smoke, operations=args.operations, repeat=args.repeat,
                  concurrency=args.concurrency, plan=list(plan(args.repeat, args.concurrency)))

    def manifest(dll, revision):
        return dict(**common, commit=revision, benchmarkDllSha256=sha256(dll), benchmarkDll=str(dll),
                    sharpLinkDlls={p.name: sha256(p) for p in sorted(dll.parent.glob("SharpLink.*.dll"))})

    manifests = {}
    if paired:
        manifests["baseline"] = manifest(args.baseline_dll, args.baseline_commit)
    manifests["candidate"] = manifest(args.dll, commit)
    return run_matrix(args, manifests)


if __name__ == "__main__":
    sys.exit(main())
