#!/usr/bin/env python3
"""Frozen paired generated TCP S03 study. --smoke never computes performance gates."""
import argparse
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

WARM, TIMED = 20, 30
SETTINGS = {"DOTNET_TieredCompilation": "0", "DOTNET_PROCESSOR_COUNT": "4", "DOTNET_gcServer": "0"}
TIMED_CELLS = [("pending-timed", c) for c in (1, 8)]
CHECK_CELLS = TIMED_CELLS + [(mode, c) for mode in ("sync-timed", "pending-untimed") for c in (1, 8)]
AA_ORDER = ("01", "10", "01", "10", "01")
# Two ABBA/BAAB blocks; eight *pairs*, not eight individual arm processes.
AB_ORDER = ("AB", "BA", "BA", "AB") * 2
AA = {"ops_s": (3, 7), "p99_us": (8, 18), "b_item": (4, 8), "cpu_ns_op": (3, 7)}
AB = {"ops_s": (">=", -3), "p99_us": ("<=", 5), "b_item": ("<=", -15), "cpu_ns_op": ("<=", 3)}


def write(path, data):
    path.write_text(json.dumps(data, indent=2, allow_nan=False) + "\n", encoding="utf-8")


def idle_windows():
    if os.name != "nt":
        raise RuntimeError("The formal protocol requires Windows guest idle qualification.")
    from ctypes import wintypes
    sample = ctypes.WinDLL("kernel32", use_last_error=True).GetSystemTimes
    sample.argtypes = [ctypes.POINTER(wintypes.FILETIME)] * 3
    sample.restype = wintypes.BOOL

    def read():
        values = [wintypes.FILETIME() for _ in range(3)]
        if not sample(*(ctypes.byref(v) for v in values)):
            raise ctypes.WinError(ctypes.get_last_error())
        return [(v.dwHighDateTime << 32) + v.dwLowDateTime for v in values]

    before = read()
    busy = []
    for _ in range(10):
        time.sleep(1)
        after = read()
        idle, kernel, user = (a-b for a,b in zip(after, before))
        total = kernel+user
        if not 0 <= idle <= total or total == 0:
            raise RuntimeError("Invalid Windows guest CPU occupancy sample.")
        busy.append(100*(total-idle)/total)
        before = after
    return busy


def perf_delta(before, after):
    return {k: after[k]-before[k] if k == "b_item" else 100*(after[k]/before[k]-1) for k in AA}


def evaluate_aa(deltas):
    return {k: {"pass": statistics.median(abs(x[k]) for x in deltas) <= med
                         and sum(abs(x[k]) <= each for x in deltas) >= 4,
                "median_abs": statistics.median(abs(x[k]) for x in deltas),
                "pairs_in_bound": sum(abs(x[k]) <= each for x in deltas)}
            for k, (med, each) in AA.items()}


def evaluate_ab(deltas, limits):
    out = {}
    for k, (op, limit) in limits.items():
        count = sum(x[k] >= limit if op == ">=" else x[k] <= limit for x in deltas)
        out[k] = {"pass": count >= 7, "pairs_in_bound": count, "paired_median": statistics.median(x[k] for x in deltas)}
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("dotnet", type=pathlib.Path)
    ap.add_argument("baseline", type=pathlib.Path)
    ap.add_argument("candidate", type=pathlib.Path)
    ap.add_argument("out", type=pathlib.Path)
    ap.add_argument("--smoke", action="store_true")
    p = ap.parse_args()
    p.out.mkdir(parents=True, exist_ok=False)
    binary = {"A": p.baseline.resolve(), "B": p.candidate.resolve(),
              "0": p.baseline.resolve(), "1": p.baseline.resolve()}
    env = {**os.environ, **SETTINGS}
    dotnet = str(p.dotnet.resolve())
    write(p.out/"metadata.json", dict(smoke=p.smoke, warm=20, timed=30, timed_cells=TIMED_CELLS, functional_check_cells=CHECK_CELLS,
          aa_order=AA_ORDER, ab_order=AB_ORDER, aa_limits=AA, ab_target_limits=AB,
          aa_min_pairs=4, ab_min_pairs=7, env=SETTINGS, os=platform.platform(), logical_cpus=os.cpu_count(),
          entry_sha256={k: hashlib.sha256(binary[k].read_bytes()).hexdigest() for k in "AB"},
          dotnet=subprocess.check_output([dotnet, "--info"], env=env, text=True)))
    status = {"aa": {}, "ab": {}}

    def run(stage, cell, pair_no, order, arm):
        mode, c = cell
        short = stage == "check"
        stem = f"{stage}-{mode}-c{c}-{pair_no}-{order}-{arm}"
        latency = p.out/(stem+".latency.gz")
        command = [dotnet, str(binary[arm]), mode, str(c),
                   "1" if short else str(WARM), "1" if short else str(TIMED), "count" if short else "plain", str(latency.resolve())]
        row = dict(stage=stage, cell=cell, pair=pair_no, order=order, arm=arm, command=command)
        stdout, stderr = p.out/(stem+".out.log"), p.out/(stem+".err.log")
        with stdout.open("wb") as so, stderr.open("wb") as se:
            try:
                row["exit"] = subprocess.run(command, env=env, stdout=so, stderr=se, timeout=120).returncode
            except subprocess.TimeoutExpired:
                row["exit"] = "timeout"
        try:
            assert row["exit"] == 0, f"process failed: {stem}"
            result = json.loads(stdout.read_text(encoding="utf-8"))
            assert result["mode"] == mode and result["workers"] == c and result["items"] == 32
            assert result["countTimers"] is short
            assert all(math.isfinite(result[k]) and result[k] > 0 for k in AA)
            for k, seconds in (("warm", 1 if short else WARM), ("run", 1 if short else TIMED)):
                w = result[k]
                assert w["ElapsedSeconds"] >= seconds and 0 <= w["DrainUs"] < 2_000_000
                assert w["Streams"] >= (1 if short else (64 if k == "warm" else 128))
                assert w["Streams"] == w["Calls"] == w["Disposed"] == sum(w["PerWorker"])
                assert w["Pending"] == (0 if mode == "sync-timed" else w["Streams"] * result["items"])
                if short and mode == "pending-timed":
                    assert .99*w["Pending"] <= w["Timers"] <= w["Pending"]
                else:
                    assert w["Timers"] == 0
            assert latency.is_file() and latency.stat().st_size > 22, "missing raw latency samples"
            row["raw"] = result
            return result
        except (AssertionError, KeyError, ValueError) as e:
            row["validation_error"] = str(e) or f"invalid raw metrics: {stem}"
            raise RuntimeError(row["validation_error"]) from e
        finally:
            with (p.out/"rows.jsonl").open("a", encoding="utf-8") as f:
                f.write(json.dumps(row, allow_nan=False) + "\n")
            print(stem, row["exit"], flush=True)

    def pairs(stage, cell, orders, labels):
        deltas = []
        for i, order in enumerate(orders, start=1):
            results = {arm: run(stage, cell, i, j, arm) for j,arm in enumerate(order, start=1)}
            deltas.append(perf_delta(results[labels[0]], results[labels[1]]))
        return deltas

    try:
        for cell in CHECK_CELLS:
            for j, arm in enumerate("AB", start=1):
                run("check", cell, 0, j, arm)
        if p.smoke:
            status["result"] = "functional-smoke-only"
            return 0
        busy = idle_windows()
        status["guest_idle"] = dict(raw_busy_pct=busy, mean_pct=statistics.mean(busy))
        if statistics.mean(busy) > 10 or max(busy) > 25:
            status["result"] = "inconclusive-entry-idle"
            return 2
        ready = []
        for cell in TIMED_CELLS:
            d = pairs("AA", cell, AA_ORDER, "01")
            gates = evaluate_aa(d)
            status["aa"][str(cell)] = dict(deltas=d, gates=gates)
            if all(g["pass"] for g in gates.values()):
                ready.append(cell)
            write(p.out/"decision.json", status)
        for cell in ready:
            d = pairs("AB", cell, AB_ORDER, "AB")
            gates = evaluate_ab(d, AB)
            status["ab"][str(cell)] = dict(deltas=d, gates=gates)
            write(p.out/"decision.json", status)
        failed_ab = any(not g["pass"] for c in status["ab"].values() for g in c["gates"].values())
        if len(ready) != len(TIMED_CELLS):
            status["result"] = "inconclusive-aa" if not failed_ab else "inconclusive-aa-and-ab-outside-gate"
        else:
            status["result"] = "ab-outside-gate-diagnose" if failed_ab else "passed-frozen-local-scope"
        return 0 if status["result"].startswith("passed") else 2
    except BaseException as e:
        status["result"] = "error-incomplete"
        status["diagnostic"] = repr(e)
        raise
    finally:
        write(p.out/"decision.json", status)
        print(status["result"], flush=True)


if __name__ == "__main__":
    raise SystemExit(main())
