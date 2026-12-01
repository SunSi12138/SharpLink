#!/usr/bin/env python3
"""Exactly one c1 long-window study. A/A must qualify before any A/B."""
import argparse
import csv
import ctypes
import hashlib
import json
import math
import os
import pathlib
import platform
import statistics
import subprocess
import time

WARM_SECONDS = 20
TIMED_SECONDS = 30
AA_PAIRS = 5
AB_PAIRS = 7
MIN_IDLE_SAMPLES = 10
IDLE_MEAN_MAX_PCT = 10
IDLE_INTERVAL_MAX_PCT = 25
AA_LIMITS = {"ops_s": (3, 7), "p99_us": (8, 18), "b_op": (4, 8), "cpu_ns_op": (3, 7)}
AB_LIMITS = {"ops_s": (">=", -3), "p99_us": ("<=", 5), "b_op": ("<=", -15), "cpu_ns_op": ("<=", 3)}


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2, allow_nan=False) + "\n", encoding="utf-8")


def idle_windows_guest():
    """Observe entire guest before A/A without a recurring monitor during timed arms."""
    if os.name != "nt":
        raise RuntimeError("The Windows guest entry control must be available.")
    from ctypes import wintypes

    get_times = ctypes.WinDLL("kernel32", use_last_error=True).GetSystemTimes
    filetime_ptr = ctypes.POINTER(wintypes.FILETIME)
    get_times.argtypes = [filetime_ptr, filetime_ptr, filetime_ptr]
    get_times.restype = wintypes.BOOL

    def sample():
        clocks = [wintypes.FILETIME() for _ in range(3)]
        if not get_times(*(ctypes.byref(clock) for clock in clocks)):
            raise ctypes.WinError(ctypes.get_last_error())
        return [(clock.dwHighDateTime << 32) + clock.dwLowDateTime for clock in clocks]

    windows = []
    before = sample()
    for _ in range(MIN_IDLE_SAMPLES):
        time.sleep(1)
        after = sample()
        idle, kernel, user = (a - b for a, b in zip(after, before))
        total = kernel + user  # GetSystemTimes includes idle in kernel time.
        if not 0 <= idle <= total or total == 0:
            raise RuntimeError("Invalid Windows guest CPU occupancy sample.")
        windows.append(100 * (total-idle) / total)
        before = after
    return windows


def ordered_arms(stage, pair):
    arms = ("A0", "A1") if stage == "AA" else ("A", "B")
    return arms if (pair+1) % 2 else arms[::-1]  # Match the original c1 ordering.


def deltas(pairs, stage):
    first, second = ("A0", "A1") if stage == "AA" else ("A", "B")
    return {k: [p[second][k] - p[first][k] if k == "b_op" else
                100*(p[second][k]/p[first][k]-1) for p in pairs] for k in AA_LIMITS}


def gate_aa(changes):
    return {k: {"absolute_median": statistics.median(map(abs, changes[k])),
                "in_bound": sum(abs(x) <= individual for x in changes[k]),
                "pass": statistics.median(map(abs, changes[k])) <= median and
                        sum(abs(x) <= individual for x in changes[k]) >= 4}
            for k, (median, individual) in AA_LIMITS.items()}


def gate_ab(changes):
    def compare(metric, comparison, threshold):
        windows = changes[metric]
        wins = sum(x >= threshold if comparison == ">=" else x <= threshold for x in windows)
        return {"pass": wins >= 6, "in_bound": wins, "paired_median": statistics.median(windows)}

    return {k: compare(k, comparison, threshold)
            for k, (comparison, threshold) in AB_LIMITS.items()}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("dotnet", type=pathlib.Path)
    parser.add_argument("baseline", type=pathlib.Path)
    parser.add_argument("candidate", type=pathlib.Path)
    parser.add_argument("out", type=pathlib.Path)
    args = parser.parse_args()
    out = args.out
    out.mkdir(exist_ok=False, parents=True)
    logs = out/"window-logs"
    logs.mkdir()
    heads = {"A": args.baseline, "B": args.candidate}
    resolve = {**heads, "A0": heads["A"], "A1": heads["A"]}
    env = dict(os.environ)
    settings = dict(DOTNET_TieredCompilation="0", DOTNET_PROCESSOR_COUNT="4", DOTNET_gcServer="0")
    env.update(settings)
    write_json(out/"metadata.json", dict(
        related_prior_run="46471955839",
        scope="hosted windows guest, loopback TCP, one worker per prepared connection",
        runner=platform.platform(), logical_guest_cpus=os.cpu_count(),
        warm_seconds=WARM_SECONDS, measured_seconds=TIMED_SECONDS, env=settings,
        aa_pairs=AA_PAIRS, ab_pairs=AB_PAIRS, aa_limits=AA_LIMITS, ab_limits=AB_LIMITS,
        aa_min_passes=4, ab_min_passes=6,
        min_pending_ratio=.99, scheduled_arm_orders={stage: [ordered_arms(stage, i) for i in range(1, count+1)]
                                                   for stage,count in (("AA", AA_PAIRS), ("AB", AB_PAIRS))},
        cpu_definition="process total CPU (user + kernel) per completed RPC, same process client and server",
        binary_sha256={k: hashlib.sha256(v.read_bytes()).hexdigest() for k,v in heads.items()},
        dotnet=subprocess.check_output([str(args.dotnet), "--info"], env=env, text=True)))
    status = {}

    def finish(result, code):
        status["result"] = result
        write_json(out/"decision.json", status)
        print(result, flush=True)
        return code

    def run(assembly, flag, logfile):
        try:
            completed = subprocess.run([str(args.dotnet), str(assembly), flag], env=env, timeout=110, check=False,
                                       encoding="utf-8", errors="replace", stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        except subprocess.TimeoutExpired as error:
            logfile.write_bytes(error.stdout or b"")
            raise RuntimeError(f"{logfile.name} reached the 110-second timeout; no replacements allowed.") from error
        logfile.write_text(completed.stdout, encoding="utf-8")
        if completed.returncode:
            raise RuntimeError(f"{logfile.name} exited {completed.returncode}; see full log.")
        return completed.stdout.strip().splitlines()

    for arm, dll in heads.items():
        run(dll, "--check", out/f"{arm}-check.log")

    # One fixed, predeclared cooldown. Do not poll, retry, or select on idle samples.
    print("Waiting a fixed 90 seconds after builds and functional preflight.", flush=True)
    time.sleep(90)
    write_json(out/"fixed-settle.json", dict(seconds=90, strategy="single settle before frozen entry gate"))

    # Qualify the guest only once after build and functional preflight. No selective retries.
    busy = idle_windows_guest()
    write_json(out/"guest-entry-idle.json", dict(samples_pct=busy, mean=statistics.mean(busy), max=max(busy),
               samples_needed=MIN_IDLE_SAMPLES, mean_limit=IDLE_MEAN_MAX_PCT, max_limit=IDLE_INTERVAL_MAX_PCT))
    if statistics.mean(busy) > IDLE_MEAN_MAX_PCT or max(busy) > IDLE_INTERVAL_MAX_PCT:
        return finish("ENTRY_INCONCLUSIVE: Windows guest was not idle enough; no timed run", 2)

    def stage(file, name, count):
        pairs = []
        writer = None
        for pair in range(1, count+1):
            results = {}
            for pos, arm in enumerate(ordered_arms(name, pair), 1):
                log = logs/f"{name}-{pair:02d}-{pos}-{arm}.txt"
                stdout = run(resolve[arm], "--long-c1", log)
                payload = [line for line in stdout if line.startswith("workers=1 ")]
                if len(payload) != 1:
                    raise RuntimeError(f"Expected exactly one result row from {log.name}.")
                fields = {k: float(v) for k,v in (part.split("=", 1) for part in payload[0].split())}
                row = dict(stage=name, pair=pair, order=pos, arm=arm, **fields)
                if writer is None:
                    writer = csv.DictWriter(file, fieldnames=list(row))
                    if file.tell() == 0:
                        writer.writeheader()
                writer.writerow(row)
                file.flush()
                if not (all(map(math.isfinite, fields.values()))
                        and fields["workers"] == 1 and fields["n"] >= 1000 and fields["warm_n"] >= 1000
                        and WARM_SECONDS <= fields["warm_s"] and TIMED_SECONDS <= fields["seconds"]
                        and .99 <= fields["pending"] / fields["n"] <= 1
                        and min(fields["ops_s"], fields["p99_us"], fields["cpu_ms"], fields["cpu_ns_op"]) > 0
                        and fields["b_op"] >= 0):
                    raise RuntimeError(f"Invalid timed observation, no replacements allowed: {row}.")
                results[arm] = fields
                print(f"{name} pair={pair} order={pos} {arm}: n={int(fields['n'])} "
                      f"{fields['ops_s']:.0f} RPC/s, p99={fields['p99_us']:.3f}us, "
                      f"{fields['b_op']:.4f} B/op, CPU={fields['cpu_ns_op']:.3f}ns/op", flush=True)
            pairs.append(results)
        return pairs

    with (out/"raw.csv").open("x", newline="", encoding="utf-8") as file:
        aa = deltas(stage(file, "AA", AA_PAIRS), "AA")
        status["AA"] = {"paired_deltas": aa, "gates": gate_aa(aa)}
        if not all(metric["pass"] for metric in status["AA"]["gates"].values()):
            return finish("AA_INCONCLUSIVE: one or more control gates failed; no A/B claim", 2)
        # Checkpoint so a mid-AB failure doesn't lose the completed A/A decision.
        write_json(out/"aa-qualified.json", status["AA"])
        ab = deltas(stage(file, "AB", AB_PAIRS), "AB")
        status["AB"] = {"paired_deltas": ab, "gates": gate_ab(ab)}
        ready = all(metric["pass"] for metric in status["AB"]["gates"].values())
        return finish("PASS: c1 long-window gates" if ready else "AB_NOT_QUALIFIED: c1 long-window gates", 0 if ready else 3)


if __name__ == "__main__":
    raise SystemExit(main())
