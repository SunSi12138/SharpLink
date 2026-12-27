#!/usr/bin/env python3
"""Run prepared TLS 1.3 unary RPCs using an already-built SharpLink.Benchmarks.dll.

python3 eng/run-tls13-matrix.py --dll path/to/SharpLink.Benchmarks.dll --output results --smoke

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
SCHEMA_VERSION = 2
DEFAULT_CONCURRENCY = (1, 8, 32)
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


def write_metrics(data, operations, workers, profile):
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
                    transport="tcp-loopback-same-process", shape="prepared-generated-unary-int32-int32-to-int32",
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
        metrics = write_metrics(report["writes"], operations, run["concurrency"], run["profile"])
    return environment, dict(**run, physicalSession=session, cipher=report["cipher"], metrics=metrics)


def summarize(rows, repeat, concurrencies):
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
                    group[mode] = {key: median(row["metrics"][key] for row in samples)
                                   for key in samples[0]["metrics"]}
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


def run_matrix(args, manifest):
    output = args.output
    sessions = set()
    summary = dict(schemaVersion=SCHEMA_VERSION, passed=False, commit=manifest["commit"], runs=[], medians=[])
    current = "setup"
    try:
        for run in manifest["plan"]:
            current = run["name"]
            print(f"[{len(summary['runs']) + 1}/{len(manifest['plan'])}] {current}", flush=True)
            raw = output / "raw" / f"{current}.json"
            command = ["dotnet", str(args.dll), "--tls13-rpc", run["auth"], str(run["concurrency"]),
                       str(args.operations), run["mode"], run["profile"], str(raw)]
            with (output / "logs" / f"{current}.log").open("xb") as log:
                subprocess.run(command, cwd=ROOT, check=True, timeout=450, stdout=log, stderr=subprocess.STDOUT,
                               env={**os.environ, "SHARPLINK_BENCHMARK_SHA": manifest["commit"]})
            environment, row = validate(read_json(raw), run, manifest, sessions)
            require(summary.setdefault("runtime", environment) == environment, "Runtime identity changed")
            row.update(raw=f"raw/{current}.json", sha256=sha256(raw))
            summary["runs"].append(row)

        current = "matrix"
        require(sha256(args.dll) == manifest["benchmarkDllSha256"], "Benchmark DLL changed during run")
        for name, expected in manifest["sharpLinkDlls"].items():
            require(sha256(args.dll.parent / name) == expected, f"{name} changed during run")
        require(len(sessions) == len(manifest["plan"]), "Incomplete matrix")
        require({p.name for p in (output / "raw").iterdir()} ==
                {run["name"] + ".json" for run in manifest["plan"]}, "Unexpected raw file set")
        for row in summary["runs"]:
            require(sha256(output / row["raw"]) == row["sha256"], f"{row['raw']} changed during run")
        summary["medians"] = summarize(summary["runs"], args.repeat, args.concurrency)
        summary["passed"] = True
    except (KeyError, TypeError, ValueError, OverflowError, OSError, subprocess.SubprocessError) as error:
        summary["error"] = f"{current} failed ({type(error).__name__}) {error}"
        print(summary["error"], file=sys.stderr)
        log = output / "logs" / f"{current}.log"
        if log.is_file():
            print(log.read_text(encoding="utf-8", errors="replace")[-4096:], file=sys.stderr)
    write_json(output / "summary.json", summary)
    with (output / "summary.md").open("x", encoding="utf-8") as stream:
        stream.write(markdown(summary, manifest))
    return 0 if summary["passed"] else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", required=True, type=Path, help="Built Release SharpLink.Benchmarks.dll")
    parser.add_argument("--output", required=True, type=Path, help="New or empty artifact directory")
    parser.add_argument("--repeat", type=int, help="Repetitions per combination (default 3, smoke 1)")
    parser.add_argument("--concurrency", nargs="+", type=int, choices=(1, 8, 16, 32, 64),
                        default=DEFAULT_CONCURRENCY, help="Unique worker counts (default 1 8 32)")
    parser.add_argument("--operations", type=int, help="RPCs per measurement (default 16384, smoke 512)")
    parser.add_argument("--smoke", action="store_true", help="Shorter defaults, same matrix and checks")
    parser.add_argument("--commit", help="Benchmark source revision, defaults to checkout HEAD")
    args = parser.parse_args()
    args.dll = args.dll.resolve()
    args.output = args.output.resolve()
    if args.repeat is None:
        args.repeat = 1 if args.smoke else 3
    if args.operations is None:
        args.operations = 512 if args.smoke else 16384
    if len(set(args.concurrency)) != len(args.concurrency):
        parser.error("Require unique --concurrency values")
    if (args.repeat < 1 or not 128 <= args.operations <= 1_000_000 or
            any(args.operations % workers for workers in args.concurrency)):
        parser.error("Require positive --repeat and --operations in [128, 1000000] divisible by every worker count")
    if not args.dll.is_file() or args.dll.name != "SharpLink.Benchmarks.dll":
        parser.error("--dll must point to an existing SharpLink.Benchmarks.dll")
    if args.output.exists() and (not args.output.is_dir() or any(args.output.iterdir())):
        parser.error("--output must be a new or empty directory")
    checkout = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    commit = args.commit if args.commit is not None else checkout
    if not re.fullmatch("[0-9a-f]{40}", commit):
        parser.error("--commit must be a full lower-case git SHA")
    # The caller's commit label and on-disk hashes describe the inputs. They cannot
    # independently prove that the DLL was compiled from this checkout.
    manifest = dict(schemaVersion=SCHEMA_VERSION, startedUtc=datetime.now(timezone.utc).isoformat(),
                    commit=commit, checkoutCommit=checkout, benchmarkDllSha256=sha256(args.dll),
                    benchmarkDll=str(args.dll), runnerSha256=sha256(Path(__file__)),
                    python=platform.python_version(), host=platform.platform(),
                    sharpLinkDlls={path.name: sha256(path) for path in sorted(args.dll.parent.glob("SharpLink.*.dll"))},
                    smoke=args.smoke, operations=args.operations, repeat=args.repeat,
                    concurrency=args.concurrency, plan=list(plan(args.repeat, args.concurrency)))
    (args.output / "raw").mkdir(parents=True)
    (args.output / "logs").mkdir()
    write_json(args.output / "manifest.json", manifest)
    return run_matrix(args, manifest)


if __name__ == "__main__":
    sys.exit(main())
