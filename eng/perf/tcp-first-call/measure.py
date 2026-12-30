"""Drive both persistent LoadTest servers from inside one isolated network namespace."""

from contextlib import ExitStack, contextmanager
from itertools import permutations
import json
import math
import os
import socket
from statistics import median
import subprocess
import sys
import time


MODES = ("prepare", "declared", "undeclared")
ORDERS = tuple(permutations(MODES))
WARMUP_ROUNDS = 6


@contextmanager
def server(dotnet, dll):
    with subprocess.Popen([dotnet, dll], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          text=True, bufsize=1) as process:
        try:
            runtime = process.stdout.readline().strip()
            if not runtime.startswith("10."):
                raise RuntimeError(f"Expected .NET 10 worker, received {runtime!r}")
            yield process, runtime
            process.stdin.close()
            if process.wait(timeout=15):
                raise RuntimeError(f"Server exited with status {process.returncode}")
        finally:
            if process.poll() is None:
                process.kill()


def sample(process, mode):
    print(mode, file=process.stdin, flush=True)
    value = float(process.stdout.readline())
    if not math.isfinite(value) or value <= 0:
        raise RuntimeError(f"Invalid {mode} duration {value}")
    return value


def calibrate():
    # A TCP connect through lo delays both SYN and SYN-ACK.
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        for _ in range(5):
            with socket.socket() as dialer:
                dialer.settimeout(5)
                start = time.perf_counter_ns()
                dialer.connect(listener.getsockname())
                yield (time.perf_counter_ns() - start) / 1e6
                listener.accept()[0].close()


def measure(delay, rounds, dotnet, baseline, candidate):
    if os.geteuid() == 0:
        raise RuntimeError("Expected an unprivileged worker")
    calibration = list(calibrate())
    if median(calibration) < 1.9 * delay:
        raise RuntimeError(f"Insufficient loopback delay for {delay} ms each way: {calibration}")
    rows = []
    with ExitStack() as stack:
        old, runtime = stack.enter_context(server(dotnet, baseline))
        new, other_runtime = stack.enter_context(server(dotnet, candidate))
        if runtime != other_runtime:
            raise RuntimeError("Mismatched runtimes")
        for index in range(-WARMUP_ROUNDS, rounds):
            order = ORDERS[index % len(ORDERS)]
            times = {mode: sample(old if mode == "prepare" else new, mode) for mode in order}
            if index >= 0:
                rows.append({"order": order, "ms": times})
    differences = {}
    for left, right in (("prepare", "declared"), ("undeclared", "declared"), ("prepare", "undeclared")):
        values = [row["ms"][left] - row["ms"][right] for row in rows]
        differences[f"{left}_minus_{right}"] = median(values)
    return {
        "one_way_ms": delay, "tcp_connect_ms": calibration, "runtime": runtime,
        "warmup_rounds": WARMUP_ROUNDS, "rounds": rows,
        "median_ms": {mode: median(row["ms"][mode] for row in rows) for mode in MODES},
        "median_paired_difference_ms": differences,
    }


if __name__ == "__main__":
    print(json.dumps(measure(int(sys.argv[1]), int(sys.argv[2]), *sys.argv[3:]), allow_nan=False))
