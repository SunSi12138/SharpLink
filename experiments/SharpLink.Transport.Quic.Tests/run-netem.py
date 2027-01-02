#!/usr/bin/env python3
"""Paired, closed-loop SharpLink RPC measurements on disposable Ubuntu runners."""

import argparse
from collections import Counter
from copy import copy
import contextlib
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import re
import secrets
import shutil
import signal
import statistics
import subprocess
import sys
import tempfile
import time

import quic_batching as batching
import quic_lanes as lanes


KINDS = ("unary", "named", "duplex")
POOL_TRANSPORTS = {"cohort": "quic", "dedicated": "quic-split"}
BUILD_SCENARIOS = ("builds", *POOL_TRANSPORTS, "openings")
DEDICATED_ROUNDS = (2, 4, 6, 8)
SHARD_PARENTS = {"quic:split": 3, "quic:shared": 1, "quic:three": 3, "quic:eight": 8}
DENSITY_SESSIONS = {16: (8, 12, 16), 64: (8, 16, 64)}
INITIAL_TOPOLOGIES = ("quic:64:8", "quic:64:1", "quic:8:8", "tcp:8:8")
OPENING_ARMS = ("quic:8:8:8", "quic:64:8:8")
SERVER = "192.0.2.1"
CLIENT = "192.0.2.2"
SYSTEM_PATH = "/usr/sbin:/usr/bin:/sbin:/bin"
interrupted = None


def require(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def save(path, value):
    path.write_text(json.dumps(value, indent=2, allow_nan=False) + "\n", encoding="utf-8")


def options():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--mode", choices=("smoke", "p99"), required=True)
    parser.add_argument("--scenario", choices=("paired", "connections", "offloads", "windows", "builds", "mapping",
                                              "fanout", "workers", *POOL_TRANSPORTS, "shards", "density", "initial",
                                              "openings", "batching", "lanes"),
                        default="paired",
                        help="Compare transports, topology, virtual offloads, receive windows, QUIC builds, session "
                             "mapping, pool size, worker assignment, prepared pools across builds, QUIC parent counts, "
                             "session density, initial connections, batching, offloads or QUIC priority lanes")
    parser.add_argument("--baseline-dll", type=Path, help="Reference probe from a compatible build")
    parser.add_argument("--clean-link", action="store_true", help="Compare builds without netem delay or loss")
    parser.add_argument("--measure-pressure", action="store_true",
                        help="Record receive buffer overflows separately during offload saturation tests")
    parser.add_argument("--rounds", type=int)
    parser.add_argument("--count", type=int, help="Measured calls per transport and round (multiple of 3)")
    parser.add_argument("--warmup", type=int)
    parser.add_argument("--sessions", type=int)
    parser.add_argument("--concurrency", type=int)
    parser.add_argument("--delay-ms", type=int, default=20, help="Per direction")
    parser.add_argument("--loss-pct", type=float, help="Per direction, in percent")
    parser.add_argument("--seed", type=int, help="Paired netem seed, requires kernel and tc support")
    parser.add_argument("--timeout-seconds", type=int, default=180, help="Per client process")
    args = parser.parse_args()
    smoke = args.mode == "smoke"
    defaults = dict(rounds=1 if smoke else 3, count=24 if smoke else 3000,
                    warmup=3 if smoke else 30, concurrency=6 if smoke else 16, sessions=3, loss_pct=0.1, seed=7331)
    if args.scenario == "lanes" and not smoke:
        defaults.update(rounds=4)
    if args.scenario == "dedicated":
        defaults.update(rounds=4, sessions=8)
    if args.scenario == "shards":
        defaults.update(rounds=4, warmup=0)
    if args.scenario in ("density", "initial", "openings"):
        defaults.update(rounds=8, warmup=0, sessions=8)
    if args.scenario in ("initial", "openings"):
        defaults.update(concurrency=64)
    if args.scenario == "batching":
        defaults.update(batching.WORKLOAD)
    for key, value in defaults.items():
        if getattr(args, key) is None:
            setattr(args, key, value)
    if args.scenario == "batching":
        if any(getattr(args, k) != v for k, v in batching.WORKLOAD.items()):
            parser.error("batching requires p99, 8 rounds, 8 sessions, concurrency 64, 3000 calls, 30 warmups "
                         "and 20 ms per direction with no injected loss or seed")
    elif not (0.01 <= args.loss_pct <= 1 and 1 <= args.seed <= 2**31 - 50):
        parser.error("invalid netem loss or seed")
    if not (1 <= args.rounds <= 20 and 1 <= args.sessions <= args.concurrency <= 1024
            and args.sessions <= 64 and args.sessions <= args.count <= 1_000_000
            and args.count >= (3 if smoke else 300) and args.count % 3 == 0
            and 0 <= args.warmup <= 10_000 and 1 <= args.delay_ms <= 250
            and 10 <= args.timeout_seconds <= 1800):
        parser.error("invalid bounds, see README.md")
    if args.scenario == "workers" and not 2 <= args.sessions == args.concurrency <= 64:
        parser.error("workers requires 2-64 sessions and as many concurrent callers")
    if args.scenario == "fanout" and not 2 <= args.sessions < args.concurrency <= min(64, args.count):
        parser.error("fanout needs 2-16 intermediate sessions, fewer than concurrency (at most 64 and count)")
    if args.scenario == "lanes" and not smoke and args.rounds % 2:
        parser.error("lanes needs an even number of p99 rounds")
    if args.scenario == "mapping" and args.sessions != 3:
        parser.error("session mapping requires exactly three sessions")
    if args.scenario == "cohort" and not (2 <= args.sessions <= 64 and args.rounds % 2 == 0):
        parser.error("cohort needs 2-64 sessions and an even number of rounds")
    if args.scenario == "dedicated" and not (args.mode == "p99" and args.rounds in DEDICATED_ROUNDS
                                             and args.sessions == 8 and args.concurrency in (16, 64)
                                             and args.count == 3000 and args.warmup == 30
                                             and (args.delay_ms, args.loss_pct) == (20, 0.1)):
        parser.error("dedicated requires p99, 2/4/6/8 rounds, 8 sessions, concurrency 16 or 64, 3000 calls, "
                     "30 warmups and 20 ms / 0.1% per direction")
    if args.scenario == "shards" and not (args.mode == "p99" and args.rounds in (4, 8) and args.sessions == 3
                                          and args.concurrency in (16, 64) and args.count == 3000 and args.warmup == 0):
        parser.error("shards requires p99, 4 or 8 rounds, 3 sessions, concurrency 16 or 64, 3000 calls and no warmup")
    if args.scenario == "density" and not (args.mode == "p99" and args.rounds == 8 and args.sessions == 8
                                           and args.concurrency in DENSITY_SESSIONS and args.count == 3000
                                           and args.warmup == 0):
        parser.error("density requires p99, 8 rounds, 8 base sessions, concurrency 16 or 64, 3000 calls and no warmup")
    if args.scenario in ("initial", "openings") and not (
            args.mode == "p99" and args.rounds == 8 and args.sessions == 8 and args.concurrency == 64
            and args.count == 3000 and args.warmup == 0 and (args.delay_ms, args.loss_pct) == (20, 0.1)):
        parser.error(f"{args.scenario} requires p99, 8 rounds, 8 base sessions, concurrency 64, 3000 calls, no warmup "
                     "and 20 ms / 0.1% per direction")
    builds = args.scenario in BUILD_SCENARIOS
    if builds != (args.baseline_dll is not None) or (args.clean_link and args.scenario != "builds"):
        parser.error("builds, cohort, dedicated and openings require --baseline-dll. Only builds accepts --clean-link")
    if args.measure_pressure and not (args.scenario == "offloads" or args.clean_link):
        parser.error("--measure-pressure requires an unshaped link")
    if args.scenario not in ("paired", "workers", "cohort") and not 2 <= args.sessions <= 16:
        parser.error("connection controls require 2-16 sessions")
    if args.scenario == "offloads" or args.clean_link:
        if (args.delay_ms, args.loss_pct, args.seed) != (20, 0.1, 7331):
            parser.error("clean-link controls do not accept netem parameters")
        args.delay_ms = args.loss_pct = 0
        args.seed = None
    args.dll = args.dll.resolve(strict=True)
    if builds:
        args.baseline_dll = args.baseline_dll.resolve(strict=True)
        if not args.baseline_dll.is_file() or args.baseline_dll.name != args.dll.name or args.baseline_dll.samefile(args.dll):
            parser.error("--baseline-dll must be an independent copy of the probe")
    args.output = args.output.resolve()
    return args


def system(tool):
    result = shutil.which(tool, path=SYSTEM_PATH)
    require(result, f"missing system tool {tool}")
    return result


def run(*command):
    result = subprocess.run(command, stdin=subprocess.DEVNULL, capture_output=True, text=True,
                            timeout=15, start_new_session=True, env={**os.environ, "LC_ALL": "C"})
    require(result.returncode == 0, f"{command} failed ({result.returncode}): {result.stderr.strip()}")
    return result.stdout.strip()


def ip(*args):
    return run(system("sudo"), "-n", "--", system("ip"), *args)


def ns_command(namespace, tool, *args):
    return (system("sudo"), "-n", "--", system("ip"), "netns", "exec", namespace, system(tool), *args)


def check_signal():
    if interrupted is not None:
        raise InterruptedError(f"caught signal {interrupted}")


def on_signal(number, _frame):
    # Do not interrupt the small gap between namespace creation and cleanup registration.
    global interrupted
    interrupted = number


@contextlib.contextmanager
def network(folder, enabled):
    suffix = secrets.token_hex(8)
    peers = [(f"sl-s-{suffix}", SERVER), (f"sl-c-{suffix}", CLIENT)]
    created = []
    try:
        for name, _ in peers:
            check_signal()
            ip("netns", "add", name)
            created.append(name)
        server, client = created
        # Create the pair *inside* the server netns and put the peer directly in the client.
        ip("-n", server, "link", "add", "rpc0", "type", "veth", "peer", "name", "rpc1", "netns", client)
        ip("-n", client, "link", "set", "rpc1", "name", "rpc0")
        details = {}
        for name, address in peers:
            ip("-n", name, "link", "set", "lo", "up")
            ip("-n", name, "addr", "add", f"{address}/30", "dev", "rpc0")
            ip("-n", name, "link", "set", "rpc0", "mtu", "1500", "up")
            mode = "on" if enabled else "off"
            run(*ns_command(name, "ethtool", "-K", "rpc0", "tso", mode, "gso", mode, "gro", mode,
                            "tx-udp-segmentation", mode))
            flags = run(*ns_command(name, "ethtool", "-k", "rpc0"))
            verify_offloads(flags, name, enabled)
            details[name] = dict(address=address, offloads=flags,
                                 links=json.loads(ip("-n", name, "-j", "addr", "show")))
        save(folder / "network.json", details)
        yield created
    finally:
        errors = []
        for name in reversed(created):
            try:
                if ip("netns", "pids", name):
                    stop_group(name)
                    errors.append(f"{name} needed forced cleanup after its launcher exited")
            except Exception as exc:
                errors.append(str(exc))
            try:
                ip("netns", "delete", name)
            except Exception as exc:
                errors.append(str(exc))
        save(folder / "cleanup.json", dict(created=created, errors=errors))
        require(not errors, f"namespace cleanup incomplete: {errors}")


def verify_offloads(flags, name, enabled=False):
    state = "on" if enabled else "off"
    for feature in ("tcp-segmentation-offload", "generic-segmentation-offload", "generic-receive-offload",
                    "tx-udp-segmentation"):
        readings = re.findall(rf"^[ \t]*{feature}: (on|off)(?: \[fixed\])?$", flags, re.MULTILINE)
        require(readings == [state], f"{feature} not verified {state} in {name}")


def configure(names, args, number, folder):
    config = {}
    for index, name in enumerate(names):
        params = ["limit", "10000"]
        if args.seed is not None:
            params += ["delay", f"{args.delay_ms}ms", "loss", "random", f"{args.loss_pct:g}%"]
            params += ["seed", str(args.seed + 2 * (number - 1) + index)]
        elif args.scenario == "batching":
            params += ["delay", "20ms"]
        run(*ns_command(name, "tc", "qdisc", "add", "dev", "rpc0", "root", "netem", *params))
        config[name] = params
    save(folder / "netem.json", config)
    return config


def protocol_counters(text):
    # These are per-namespace Linux counters. UDP has no retransmission
    # accounting. A netem drop or a UDP datagram is not a QUIC loss event.
    result = {}
    for protocol, keys in (("Tcp", ("OutSegs", "RetransSegs")),
                           ("Udp", ("OutDatagrams", "InErrors", "RcvbufErrors", "SndbufErrors"))):
        header, values = [row.split()[1:] for row in text.splitlines() if row.startswith(protocol + ":")]
        fields = dict(zip(header, values, strict=True))
        for k in keys:
            result[protocol + k] = int(fields[k])
    return result


def counters(config, folder, phase):
    result = {}
    for name, params in config.items():
        text = run(*ns_command(name, "tc", "-s", "qdisc", "show", "dev", "rpc0"))
        match = re.search(r"Sent (\d+) bytes (\d+) pkt \(dropped (\d+),", text)
        require(text.startswith("qdisc netem ") and match, f"missing netem counters on {name}: {text}")
        shaped = "seed" in params
        require(("delay " in text) == ("delay" in params) and ("loss " in text) == shaped,
                f"wrong network profile on {name}: {text}")
        if shaped:
            require(re.search(r"\bseed " + params[-1] + r"\b", text), f"unexpected netem seed on {name}: {text}")
        elif "delay" in params:
            batching.check_delay(text)
        size, packets, dropped = map(int, match.groups())
        link, = json.loads(ip("-n", name, "-j", "-s", "link", "show", "dev", "rpc0"))
        require(link["ifname"] == "rpc0", f"unexpected link in {name}")
        tx = link["stats64"]["tx"]
        protocol = protocol_counters(run(*ns_command(name, "cat", "/proc/net/snmp")))
        result[name] = dict(bytes=size, packets=packets, dropped=dropped, raw=text, linkTx=tx, protocol=protocol)
    save(folder / f"qdisc-{phase}.json", result)
    return result


def stop_group(name, process=None):
    # Bind signals to live processes in *this* temporary namespace. Never signal a host PID
    # by number alone. The probes run under our own UID and do not need sudo to stop.
    for sig in (signal.SIGTERM, signal.SIGKILL):
        for pid in ip("netns", "pids", name).split():
            try:
                fd = os.pidfd_open(int(pid))
                try:
                    if pid in ip("netns", "pids", name).split():
                        signal.pidfd_send_signal(fd, sig)
                finally:
                    os.close(fd)
            except ProcessLookupError:
                pass
        deadline = time.monotonic() + 4
        while time.monotonic() < deadline:
            if (process is None or process.poll() is not None) and not ip("netns", "pids", name):
                return
            time.sleep(0.1)
    raise RuntimeError(f"could not stop probe in {name}")


def wipe(credential):
    credential[:] = bytes(len(credential))


def density_arms(concurrency):
    require(concurrency in DENSITY_SESSIONS, "invalid density concurrency")
    return {"tcp:8": 8, **{f"quic:{n}": n for n in DENSITY_SESSIONS[concurrency]}}


def check_density_arm(args, transport):
    require(args.parents == 8 and f"{transport}:{args.sessions}" in density_arms(args.concurrency),
            "wrong density arm")


def initial_arm(transport, sessions, parents, limit):
    topology = f"{transport}:{sessions}:{parents}"
    require(topology in INITIAL_TOPOLOGIES and type(limit) is int and limit in (1, 8), "invalid initial arm")
    return f"{topology}:{limit}"


def initial_options(args, arm):
    result = copy(args)
    if args.scenario == "openings":
        arm, _, build = arm.rpartition(":")
        require(arm in OPENING_ARMS and build in ("base", "head"), "wrong opening comparison arm")
        # Both builds run the exact same initial probe and receipt checks.
        result.scenario = "initial"
        result.dll = args.baseline_dll if build == "base" else args.dll
    transport, sessions, parents, limit = arm.split(":")
    result.sessions, result.parents, result.initial = map(int, (sessions, parents, limit))
    require(args.concurrency == 64 and arm == initial_arm(transport, result.sessions, result.parents, result.initial),
            "wrong initial arm")
    return result


def probe_settings(args, role, transport, window):
    settings = () if transport == "tcp" else ("SHARPLINK_QUIC_COUNTERS=1",)
    if window:
        require(transport == "quic" and window in WINDOWS, "invalid receive window arm")
        settings += (f"SHARPLINK_QUIC_WINDOW={window}",)
    if args.scenario == "workers" and role == "client" and args.policy != "balanced":
        settings += (f"SHARPLINK_QUIC_MAPPING={args.policy}/0",)
    if args.scenario in ("shards", "density", "initial", "batching"):
        if args.scenario in ("initial", "batching"):
            if args.scenario == "batching":
                batching.check_arm(args, transport, window)
            initial_arm(transport, args.sessions, args.parents, args.initial)
            require(not window and args.concurrency == 64, "wrong initial control")
            if role == "client":
                settings += (f"SHARPLINK_QUIC_INITIAL={args.initial}",)
        elif args.scenario == "density":
            check_density_arm(args, transport)
            require(not window, "unexpected window in density control")
        else:
            require(transport == "quic" and not window and args.parents in SHARD_PARENTS.values(),
                    "invalid shard configuration")
        if role == "client" and transport == "quic":
            settings += (f"SHARPLINK_QUIC_PARENTS={args.parents}",)
    if args.scenario == "mapping":
        settings += ("SHARPLINK_QUIC_IO=1",)
        if role == "client" and args.policy != "balanced":
            settings += (f"SHARPLINK_QUIC_MAPPING={args.policy}/{args.rotation}",)
    return settings


def probe_arguments(args, role, transport, port, ca):
    batch_client = role == "client" and args.scenario == "batching"
    command = ("client-batching" if batch_client else role, transport, SERVER, str(port), str(ca))
    if role == "server":
        return command + (str(args.count),)
    command += (str(args.sessions), str(args.concurrency), str(args.count), "mixed", str(args.warmup))
    return command + (args.profile,) if batch_client else command


@contextlib.contextmanager
def probe(name, dotnet, args, role, transport, folder, ca, port, credential, window):
    # Only trusted system tools run elevated. Drop all groups and capabilities before
    # running dotnet, with no inherited runner environment or service credentials.
    settings = probe_settings(args, role, transport, window)
    command = ns_command(name, "setpriv", f"--reuid={os.getuid()}", f"--regid={os.getgid()}",
                         "--clear-groups", "--bounding-set=-all", "--no-new-privs", "--",
                         system("env"), "-i", f"HOME={Path.home()}", f"PATH={SYSTEM_PATH}",
                         "LANG=C.UTF-8", "DOTNET_NOLOGO=1", "DOTNET_CLI_TELEMETRY_OPTOUT=1",
                         f"DOTNET_ROOT={dotnet.parent}", *settings, system("timeout"), "--kill-after=5s",
                         f"{args.timeout_seconds + (60 if role == 'server' else 0)}s",
                         str(dotnet), str(args.dll), *probe_arguments(args, role, transport, port, ca))
    with (folder / f"{role}.stdout").open("wb") as out, (folder / f"{role}.stderr").open("wb") as err:
        proc = subprocess.Popen(command, stdin=subprocess.PIPE, bufsize=0, stdout=out, stderr=err,
                                cwd=ca.parent, start_new_session=True)
        try:
            # One binary write well below PIPE_BUF. Nothing sensitive in argv, env or artifacts.
            require(proc.stdin.write(credential) == len(credential), "incomplete credential pipe write")
            if role == "client":
                proc.stdin.close()
                wipe(credential)
            yield proc
        finally:
            proc.stdin.close()
            if role == "server":
                # EOF requests the ordinary server drain, even when the client failed.
                try:
                    proc.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    stop_group(name, proc)
                    raise RuntimeError("server drain timed out")
            if proc.poll() is None:
                stop_group(name, proc)


def wait_ready(proc, folder):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        check_signal()
        require(proc.poll() is None, f"server exited before READY ({proc.returncode})")
        match = re.search(r"^READY (\d+)\n", (folder / "server.stdout").read_text(), re.MULTILINE)
        if match:
            return int(match[1])
        time.sleep(0.05)
    raise TimeoutError("no READY from server in 30 seconds")


class FailedCalls(RuntimeError):
    """The client reported RPC failures. No subset of the arm can be scored."""


def validate_timeline(data, server, count):
    require(type(data["clockHz"]) is int and data["clockHz"] == server["clockHz"] > 0, "clock mismatch")
    for key in ("started", "finished", "failures", "latencyUs"):
        require(len(data[key]) == count, "incomplete call timeline")
    failed = 0
    for i, (start, end, reason, latency) in enumerate(zip(
            data["started"], data["finished"], data["failures"], data["latencyUs"], strict=True)):
        require(type(start) is type(end) is int and 0 < start <= end, f"invalid client clock at {i}")
        if reason is None:
            require(latency is not None and math.isclose(
                (end - start) * 1e6 / data["clockHz"], latency, abs_tol=0.11), f"invalid elapsed time at {i}")
        else:
            require(isinstance(reason, str) and reason and latency is None, f"invalid failure at {i}")
            failed += 1
    require(failed == data["errors"], "call failures disagree with timeline")
    for call in server["calls"]:
        require(type(call["started"]) is type(call["finished"]) is int and
                0 < call["started"] <= call["finished"], "invalid server clock")
        i = call["id"]
        require(type(i) is int and i < count, "invalid timeline operation ID")
        if i >= 0 and data["failures"][i] is None:
            # Both peers use the same host clock. The reply can race handler cleanup.
            require(data["started"][i] <= call["started"] <= data["finished"][i],
                    f"server dispatch outside client interval at {i}")


def run_pair(names, dotnet, args, transport, folder, window):
    with contextlib.ExitStack() as cleanup:
        temp = cleanup.enter_context(tempfile.TemporaryDirectory(prefix="sharplink-ca-", dir="/tmp"))
        credential = bytearray(secrets.token_bytes(32))
        cleanup.callback(wipe, credential)
        ca = Path(temp) / "ca.cer"
        with probe(names[0], dotnet, args, "server", transport, folder, ca, 0, credential, window) as server:
            port = wait_ready(server, folder)
            require(ca.is_file(), "server did not write a public root certificate")
            with probe(names[1], dotnet, args, "client", transport, folder, ca, port, credential, window) as client:
                deadline = time.monotonic() + args.timeout_seconds + 10
                while client.poll() is None:
                    check_signal()
                    require(server.poll() is None, f"server stopped early ({server.returncode})")
                    require(time.monotonic() < deadline, "client watchdog expired")
                    time.sleep(0.1)
                require(client.returncode in (0, 1), f"client exited {client.returncode}, see client.stderr")
        require(server.returncode in (0, 1), f"server exited {server.returncode}, see server.stderr")
    data = json.loads((folder / "client.stdout").read_text().splitlines()[-1])
    save(folder / "raw.json", data)
    report = json.loads((folder / "server.stdout").read_text().splitlines()[-1])
    validate_timeline(data, report, args.count)
    if client.returncode == 1 and data["errors"] > 0:
        raise FailedCalls(f'{folder.name}: {data["errors"]} failed calls, see client.stderr')
    require(client.returncode == server.returncode == 0, "client or server rejected the run")
    return data


def quantiles(samples, include_tail):
    ordered = sorted(samples)
    result = {"count": len(ordered)}
    for p in ((50, 95, 99) if include_tail else (50,)):
        result[f"p{p}Us"] = ordered[math.ceil(p * len(ordered) / 100) - 1]
    return result


def validate_server(report, data, args):
    total = 1 + args.warmup + args.count
    expected = dict(started=total, duplicates=0, late=0, activeAtStop=0, active=0, incomplete=0, forced=0)
    for field, value in expected.items():
        require(type(report[field]) is int and report[field] == value, f"unexpected server {field}")
    require(report["drained"] is True and len(report["calls"]) == total, "server drain or call count mismatch")
    sessions = data["serverSessionIds"]
    require(len(sessions) == args.count, "missing per-call session IDs")
    counts = {"unary": (0, 0, 0), "named": (8, 8, 0), "duplex": (8, 0, 8)}
    hits = Counter()
    warm = Counter()
    seen = set()
    for call in report["calls"]:
        index = call["id"]
        require(type(index) is int and -1 - args.warmup <= index < args.count and index not in seen,
                "invalid or duplicate server operation ID")
        seen.add(index)
        kind = "unary" if index == -1 else KINDS[(index if index >= 0 else -2 - index) % 3]
        items = (call["leftItems"], call["rightItems"], call["outputItems"])
        require(call["method"] == kind and all(type(x) is int for x in items) and items == counts[kind],
                f"wrong server method or stream length for operation {index}")
        session = call["sessionId"]
        require(session in data["callsPerServerSession"], f"unexpected server session for operation {index}")
        if index >= 0:
            require(session == sessions[index], f"session mismatch for operation {index}")
            hits[session] += 1
        elif index < -1:
            warm[session] += 1
    require(dict(hits) == data["callsPerServerSession"], "server and client session totals disagree")
    return {k: v for k, v in report.items() if k not in ("calls", "io")} | {
        "measuredPerSession": dict(hits), "warmupPerSession": dict(warm)}


def validate_streams(client, server, transport, count, parents=None):
    if parents is None:
        parents = 1 if transport == "quic" else count
    require(1 <= parents <= count and (transport == "quic" or (transport in lanes.ARMS and parents == count)),
            "invalid QUIC topology")
    size, extra = divmod(count, parents)
    expected = [size] * (parents - extra) + [size + 1] * extra
    # Parent GUIDs cannot be joined across processes. Each side must independently
    # contain exactly the same balanced distribution of complete stream sequences.
    for side, ids in (("client", client), ("server", server)):
        groups = {}
        for item in ids:
            match = re.fullmatch(r"([0-9a-f]{32})/(0|[1-9][0-9]*)", item)
            require(match, f"invalid {side} QUIC session ID")
            groups.setdefault(match[1], []).append(int(match[2]))
        require(sorted(map(len, groups.values())) == expected, f"wrong {side} QUIC parent distribution")
        for streams in groups.values():
            require(sorted(streams) == list(range(0, 4 * len(streams), 4)), f"incomplete {side} QUIC streams")


def cpu_cost(client, server, count):
    for row in (client, server):
        for field in ("elapsedMs", "userMs", "systemMs"):
            value = row[field]
            require(type(value) in (int, float) and math.isfinite(value) and value >= 0,
                    f"invalid CPU measurement {field}")
        require(row["elapsedMs"] > 0, "empty measurement window")
    user, system = (1000 * (client[k] + server[k]) / count for k in ("userMs", "systemMs"))
    return dict(client=client, server=server, userUsPerRpc=user,
                systemUsPerRpc=system, totalUsPerRpc=user + system)


WINDOWS = {"baseline": (16 << 20, 64 << 10), "stream": (16 << 20, 1 << 20),
           "connection": (64 << 20, 64 << 10)}


def validate_counters(cpu, transport, count):
    for key in ("client", "server"):
        side = cpu[key]
        allocated = side["allocatedBytes"]
        require(type(allocated) is int and allocated > 0, "invalid allocation sample")
        counters = side["quic"]
        if transport == "tcp":
            require(counters is None, "unexpected QUIC counters on TCP")
            continue
        require(isinstance(counters, dict) and all(type(n) is int and n >= 0 for n in counters.values()),
                "missing or non-monotonic MsQuic counters")
        for k in ("sentDatagrams", "receivedDatagrams", "sendCalls", "receiveEvents",
                  "applicationSentBytes", "applicationReceivedBytes"):
            require(counters[k] > 0, f"no observed QUIC traffic for {key} {k}")
    cpu["allocatedBytesPerRpc"] = (cpu["client"]["allocatedBytes"] + cpu["server"]["allocatedBytes"]) / count


def validate_io(records, sessions):
    require(len(records) == len(sessions) and {x["sessionId"] for x in records} == set(sessions),
            "I/O sessions differ from delivered sessions")
    for stream in records:
        require(stream["consumedBytes"] > 0 and stream["flushedBytes"] > 0, "missing I/O")
        require(0 < stream["opened"] <= min(stream["lastAdvance"], stream["lastFlush"]),
                "invalid stream clock")
        require(stream["readGap"]["count"] == stream["readWait"]["count"] >= stream["readHeld"]["count"]
                and stream["flushGap"]["count"] == stream["flushWait"]["count"], "inconsistent I/O counts")
        for key in ("readWait", "readHeld", "readGap", "flushWait", "flushGap"):
            bucket = stream[key]
            intervals = bucket["longest"]
            require(0 < len(intervals) == min(8, bucket["count"]), "missing I/O intervals")
            times = [x["finished"] - x["started"] for x in intervals]
            require(min(times) >= 0 and times == sorted(times, reverse=True) and sum(times) <= bucket["ticks"],
                    f"invalid {key} intervals")
            for sample in intervals:
                total = stream["consumedBytes" if key.startswith("read") else "flushedBytes"]
                require(stream["opened"] <= sample["started"] and 0 <= sample["beforeBytes"] <= total
                        and sample["bytes"] >= 0, "invalid I/O progress")


def validate_mapping(data, args, accepted=None):
    mapping = data["mapping"]
    if args.scenario == "workers" and args.policy != "balanced":
        require(mapping == dict(policy=args.policy, rotation=0), "unexpected worker policy")
        workers = data["workers"]
        require(len(workers) == args.count and all(type(w) is int for w in workers)
                and set(workers) == set(range(args.sessions)), "incomplete worker assignments")
        last = [0] * args.sessions
        for i, w in enumerate(workers):
            lane = w if args.policy == "owned" else i % args.sessions
            require(data["serverSessionIds"][i].endswith(f"/{4 * lane}"), f"wrong worker route at {i}")
            require(last[w] <= data["started"][i] < data["finished"][i], "overlapping calls from one worker")
            last[w] = data["finished"][i]
        return
    if args.scenario != "mapping" or args.policy == "balanced":
        require(mapping is None, "unexpected session assignment")
        return
    require(mapping == dict(policy=args.policy, rotation=args.rotation), "wrong session assignment")
    routes = {}
    for i, session in enumerate(data["serverSessionIds"]):
        slot = (i + args.rotation + (i // 3 if args.policy == "striped" else 0)) % 3
        require(routes.setdefault(slot, session) == session, f"session changed at call {i}")
        if data["transport"] == "quic":
            require(session.endswith(f"/{4 * slot}"), f"wrong shared stream at call {i}")
        else:
            # Each fixed client completes its handshake before the next dial.
            require(accepted is not None and len(accepted) == 3 and session == accepted[slot],
                    f"wrong split connection at call {i}")
    require(len(set(routes.values())) == 3, "incomplete dedicated session coverage")


def validate_topology(data, args, transport):
    parents = (args.parents if args.scenario in ("shards", "density", "initial", "batching")
               else (1 if transport == "quic" else args.sessions))
    expected = dict(transport=transport, count=args.count, sessions=args.sessions, concurrency=args.concurrency,
                    warmup=args.warmup, workload="mixed", errors=0, topologyValid=True, authenticated=True,
                    physicalConnections=parents)
    if args.scenario == "lanes":
        expected.update(lanes.topology(data, transport, args.sessions))
    if args.scenario == "dedicated":
        require(transport == "quic-split" and args.sessions == 8, "wrong dedicated topology")
        expected.update(dialAttempts=8, streamsOpened=8, mapping=None, workers=None, initial=None)
    if args.scenario == "shards":
        require(transport == "quic", "shards requires QUIC")
        expected.update(dialAttempts=args.sessions, streamsOpened=args.sessions, workers=None)
    if args.scenario in ("density", "initial", "batching"):
        if args.scenario == "batching":
            batching.check_arm(args, transport)
        elif args.scenario == "initial":
            initial_arm(transport, args.sessions, args.parents, args.initial)
        else:
            check_density_arm(args, transport)
        expected.update(dialAttempts=args.sessions, streamsOpened=None if transport == "tcp" else args.sessions,
                        mapping=None, workers=None)
    for name, value in expected.items():
        require(type(data[name]) is type(value) and data[name] == value,
                f"unexpected {name}={data[name]!r}, expected {value!r}")
    ids = data["sessionIds"]
    hits = data["callsPerServerSession"]
    require(isinstance(ids, list) and isinstance(hits, dict) and
            len(ids) == len(set(ids)) == len(hits) == args.sessions and
            all(type(n) is int and n > 0 for n in hits.values()) and sum(hits.values()) == args.count,
            "incomplete measured session coverage")
    if transport != "tcp":
        validate_streams(ids, hits, transport, args.sessions, parents)
    elif args.scenario in ("density", "initial"):
        require(all(isinstance(item, str) and re.fullmatch(r"[0-9a-f]{32}", item) for item in (*ids, *hits)),
                "invalid TCP session ID")


def opening_overlap(openings, parents, ticks, limit):
    require(isinstance(openings, list) and len(openings) == parents, "wrong physical opening count")
    for entry in openings:
        require(isinstance(entry, dict) and
                all(type(entry.get(k)) is int and entry[k] >= 0
                    for k in ("processor", "started", "finished")) and
                ticks[0] <= entry["started"] < entry["finished"] <= ticks[1], "invalid physical opening")
    # Half-open intervals around ConnectAsync. A queued dial or a processor change is not an open.
    peak = max(sum(other["started"] <= entry["started"] < other["finished"] for other in openings)
               for entry in openings)
    require(peak <= limit, "more simultaneous physical opens than in-flight dials")
    return peak


def validate_initial(data, report, args):
    startup = data.get("initial")
    require(isinstance(startup, dict) and type(startup["maxConcurrentInitialConnections"]) is int
            and startup["maxConcurrentInitialConnections"] == args.initial, "wrong initial concurrency")
    ready = startup["readyBeforeDial"]
    # Before a new batch starts all preceding batches must already be ready.
    # Within the batch a fast handshake can finish before the next dial starts.
    require(isinstance(ready, list) and len(ready) == args.sessions and
            all(type(r) is int and i // args.initial * args.initial <= r <= i for i, r in enumerate(ready))
            and sorted(ready) == ready, "invalid initial batch readiness")
    peak = max(i + 1 - r for i, r in enumerate(ready))
    require(args.initial == 1 or peak > 1, "no overlapping initial handshakes")
    ticks = [startup[k] for k in ("connectStarted", "connectedAt", "preparedAt", "firstCallFinished",
                                  "measuredStarted", "measuredFinished")]
    require(all(type(t) is int and t > 0 for t in ticks) and all(a < b for a, b in zip(ticks, ticks[1:])),
            "overlapping or empty startup intervals")
    hz = data["clockHz"]
    require(type(hz) is int and hz == report["clockHz"] > 0, "wrong initial clock")
    for i, key in enumerate(("connectUs", "prepareUs", "firstCallUs")):
        value = data[key]
        require(type(value) in (float, int) and value > 0 and math.isclose(
            value, (ticks[i + 1] - ticks[i]) * 1e6 / hz, rel_tol=0, abs_tol=0.11), f"wrong {key} interval")
    first = [call["started"] for call in report["calls"] if call["id"] == -1]
    require(len(first) == 1 and ticks[2] <= first[0] <= ticks[3], "first call outside startup interval")
    require(ticks[4] <= min(data["started"]) and max(data["finished"]) <= ticks[5] and
            math.isclose(data["elapsedSeconds"], (ticks[5] - ticks[4]) / hz, rel_tol=0, abs_tol=1.1e-7),
            "wrong mixed measurement interval")
    if getattr(args, "scenario", None) == "batching":
        warmups = [c["started"] for c in report["calls"] if c["id"] < -1]
        require(len(warmups) == args.warmup and all(ticks[3] <= t < ticks[4] for t in warmups),
                "warmup dispatch outside setup interval")
    result = dict(maxConcurrentInitialConnections=args.initial, peakInitialConnections=peak)
    openings = startup.get("openings")
    if data.get("transport") == "quic" and args.scenario == "initial":
        # Only the baseline may predate the optional physical opening diagnostic.
        if openings is not None or args.dll != args.baseline_dll:
            # The first dial for each empty slot opens its connection. Later
            # batches only add streams and cannot justify a larger overlap.
            first_peak = max(i + 1 - r for i, r in enumerate(ready[:args.parents]))
            result["peakPhysicalOpens"] = opening_overlap(openings, args.parents, ticks, first_peak)
    else:
        require(openings is None, "unexpected physical openings")
    return result


def validate(data, args, transport, folder, window):
    validate_topology(data, args, transport)
    ids = data["sessionIds"]
    hits = data["callsPerServerSession"]
    suites = data["cipherSuites"]
    require(isinstance(suites, list) and len(suites) == args.sessions and len(set(suites)) == 1 and
            suites[0] in ("TLS_AES_128_GCM_SHA256", "TLS_AES_256_GCM_SHA384", "TLS_CHACHA20_POLY1305_SHA256"),
            "incomplete or inconsistent TLS 1.3 cipher negotiation")

    values = data["latencyUs"]
    require(len(values) == args.count and data["operations"] == list(KINDS) * (args.count // 3),
            "incomplete or reordered operation data")
    require(all(isinstance(x, (int, float)) and x > 0 and math.isfinite(x) for x in values),
            "failed, missing or nonfinite RPC sample")
    require(data["authenticated"] is True and data["topologyValid"] is True, "missing authentication or coverage")
    for key, value in quantiles(values, True).items():
        require(data[key] == value, f"mixed nearest-rank {key} mismatch")
    require(0 < data["elapsedSeconds"] < math.inf and
            math.isclose(data["throughput"], args.count / data["elapsedSeconds"]), "invalid measured throughput")
    report = json.loads((folder / "server.stdout").read_text().splitlines()[-1])
    server = validate_server(report, data, args)
    if args.scenario == "mapping":
        validate_io(data["io"], ids)
        validate_io(report["io"], hits)
        validate_mapping(data, args, [record["sessionId"] for record in report["io"]])
    else:
        require(data.get("io") is None and report.get("io") is None, "unexpected I/O observer")
        if args.scenario in BUILD_SCENARIOS:
            require(data.get("mapping") is None, "mixed routing in build comparison")
        else:
            validate_mapping(data, args)
    cpu = cpu_cost(data["cpu"], server["cpu"], args.count)
    if args.scenario in ("density", "initial", "batching"):
        require(math.isclose(data["elapsedSeconds"], cpu["client"]["elapsedMs"] / 1000),
                "throughput interval differs from client measurement window")
    initial = validate_initial(data, report, args) if args.scenario in ("initial", "batching") else {}
    policy = (data.get("initial") or {}).get("batching")
    if args.scenario == "batching":
        batching.check_policy(policy, args.profile)
        initial.update(batching=policy, offloads=args.offloads)
    else:
        require(policy is None, "unexpected batching control")
    validate_counters(cpu, transport, args.count)
    expected = None
    if window:
        connection, stream = WINDOWS[window]
        expected = dict(connectionBytes=connection, streamBytes=stream)
    require(data["window"] == server["window"] == expected, "wrong QUIC receive window selection")
    if args.mode == "p99":
        require(cpu["totalUsPerRpc"] > 0, "CPU timer did not advance")
    metrics = {}
    for offset, kind in enumerate(KINDS):
        subset = values[offset::3]
        save(folder / f"{kind}.json", {"operationIds": list(range(offset, args.count, 3)), "latencyUs": subset})
        metrics[kind] = quantiles(subset, args.mode == "p99")
    return {key: data[key] for key in ("runtime", "transport", "physicalConnections", "callsPerServerSession",
                                      "elapsedSeconds", "throughput", "connectUs", "prepareUs", "firstCallUs",
                                      "errors", "authenticated", "topologyValid")} | {
        "metrics": metrics, "server": server, "cpu": cpu, "cipherSuite": suites[0], **initial}


def check_udp_errors(protocol):
    overflow = protocol["UdpRcvbufErrors"]
    require(protocol["UdpSndbufErrors"] == 0 and protocol["UdpInErrors"] == overflow,
            "UDP send failure or unexplained receive loss")
    return overflow


def check_offload_link(dropped, protocol, measure_pressure):
    require(dropped == 0, "unexpected packet loss on virtual link")
    overflow = check_udp_errors(protocol)
    require(measure_pressure or overflow == 0, "UDP receive queue overflow in clean-link comparison")
    return overflow


def pool_load(data):
    # Time between client invocation and completion, labeled with the session
    # observed at the server. These intervals include local RPC work and queues.
    events = []
    for session, a, b in zip(data["serverSessionIds"], data["started"], data["finished"], strict=True):
        require(session and 0 < a < b, "invalid client interval")
        events.extend(((a, 1, session), (b, -1, session)))
    busy = Counter()
    peak = overlaps = total = 0
    for _, delta, session in sorted(events):  # End an old call before a start at the same tick.
        if delta == 1 and busy[session]:
            overlaps += 1
        busy[session] += delta
        total += delta
        peak = max(peak, busy[session])
        require(0 <= total <= data["concurrency"], "inconsistent measured concurrency")
    require(total == 0 and not any(busy.values()) and len(busy) == data["sessions"], "incomplete pool coverage")
    return dict(sessions=data["sessions"], peakCallsPerSession=peak, overlappingStarts=overlaps)


def shard_options(args, arm):
    result = copy(args)
    result.parents = SHARD_PARENTS[arm]
    result.sessions = args.sessions if arm == "quic:split" else args.concurrency
    return result


def binary_hashes(dll):
    hashes = {p.name: digest(p) for p in sorted(dll.parent.glob("SharpLink*.dll"))}
    require(dll.name in hashes and "SharpLink.Transport.Quic.dll" in hashes, "missing probe or QUIC transport")
    return hashes


def check_build(builds, arm, dll):
    build = arm.rsplit(":", 1)[-1]
    require(build in builds and dll == builds[build][0] and binary_hashes(dll) == builds[build][1],
            f"wrong build or binary changed for {arm}")


def measure(dotnet, args, number, arm, builds):
    transport, _, mode = arm.partition(":")
    window = mode if args.scenario == "windows" else None
    if args.scenario in ("mapping", "workers"):
        args = copy(args)
        args.policy = mode
        args.rotation = (number - 1) % 3
    if args.scenario == "fanout":
        args = copy(args)
        args.sessions = {"single": 1, "pool": args.sessions, "wide": args.concurrency}[mode]
    if args.scenario == "shards":
        args = shard_options(args, arm)
    if args.scenario in ("initial", "openings"):
        args = initial_options(args, arm)
    if args.scenario == "batching":
        args = batching.arm_options(args, arm)
        mode = args.offloads
    if args.scenario == "density":
        args = copy(args)
        args.parents = 8
        args.sessions = density_arms(args.concurrency)[arm]
    if args.scenario in BUILD_SCENARIOS and mode == "base":
        args = copy(args)
        args.dll = args.baseline_dll
    if builds:
        check_build(builds, arm, args.dll)
    folder = args.output / f"round-{number:02d}-{arm.replace(':', '-')}"
    folder.mkdir()
    print(f"Starting {folder.name}", flush=True)
    with network(folder, mode == "on") as names:
        config = configure(names, args, number, folder)
        before = counters(config, folder, "before")
        try:
            data = run_pair(names, dotnet, args, transport, folder, window)
        finally:
            after = counters(config, folder, "after")
            if args.scenario == "batching":
                observed = {name: run(*ns_command(name, "ethtool", "-k", "rpc0")) for name in names}
                save(folder / "offloads-after.json", observed)
                for name, flags in observed.items():
                    verify_offloads(flags, name, args.offloads == "on")
        delta = {}
        for name, direction in zip(names, ("serverToClient", "clientToServer")):
            stats = {k: after[name][k] - before[name][k] for k in ("bytes", "packets", "dropped")}
            require(stats["packets"] > 0 and stats["bytes"] > 0 and stats["dropped"] >= 0,
                    f"no traffic or inconsistent counters on {name}")
            protocol = {k: value - before[name]["protocol"][k] for k, value in after[name]["protocol"].items()}
            require(min(protocol.values()) >= 0, f"inconsistent protocol counters on {name}")
            stats["protocol"] = protocol
            if args.seed is None:
                check_offload_link(stats["dropped"], protocol, args.measure_pressure or args.scenario == "batching")
                if args.scenario == "batching":
                    require(protocol["UdpOutDatagrams"] > 0, f"missing UDP traffic on {name}")
            else:
                check_udp_errors(protocol)
                require(args.mode == "smoke" or stats["dropped"] > 0, f"no observed drops on {name}")
            tx = {k: after[name]["linkTx"][k] - before[name]["linkTx"][k]
                  for k in ("bytes", "packets", "dropped", "errors")}
            require(tx["bytes"] > 0 and tx["packets"] > 0 and tx["dropped"] == tx["errors"] == 0,
                    f"no egress traffic or unexpected link loss on {name}: {tx}")
            stats["linkTx"] = tx
            delta[direction] = stats
    if builds:
        check_build(builds, arm, args.dll)
    result = validate(data, args, transport, folder, window) | dict(round=number, arm=arm, network=delta)
    if builds:
        result["transportSha256"] = builds[arm.rsplit(":", 1)[-1]][1]["SharpLink.Transport.Quic.dll"]
    if args.scenario == "lanes":
        result.update(laneBatches=data.get("laneBatches"),
                      transportSha256=digest(args.dll.with_name("SharpLink.Transport.Quic.dll")))
    if args.scenario in ("fanout", "workers", "lanes", *POOL_TRANSPORTS, "shards", "density", "initial", "batching"):
        result["pool"] = pool_load(data)
        if mode == "owned":
            require(result["pool"]["peakCallsPerSession"] == 1, "worker failed to isolate concurrent calls")
    result["receiveBufferOverflows"] = sum(v["protocol"]["UdpRcvbufErrors"] for v in delta.values())
    if args.scenario in (*BUILD_SCENARIOS, "shards", "density", "initial", "batching", "lanes"):
        result["probeSha256"] = digest(args.dll)
    if args.scenario in ("density", "initial", "batching", "lanes"):
        result.update(concurrency=data["concurrency"], dialAttempts=data["dialAttempts"],
                      streamsOpened=data["streamsOpened"])
    save(folder / "result.json", result)
    print(json.dumps(result), flush=True)
    return result


def run_order(scenario, rounds, concurrency=None):
    if scenario == "lanes":
        return lanes.order(rounds)
    if scenario == "paired":
        return [["tcp", "quic"] if i % 2 == 0 else ["quic", "tcp"] for i in range(rounds)]

    if scenario == "openings":
        require(rounds == 8 and concurrency == 64, "wrong opening comparison workload")
        # Reverse each build pair every round and the topology order every two rounds.
        return [[f"{arm}:{build}" for arm in (OPENING_ARMS[::-1] if i // 2 % 2 else OPENING_ARMS)
                 for build in (("head", "base") if i % 2 else ("base", "head"))] for i in range(rounds)]

    if scenario in ("shards", "density", "initial", "batching"):
        # A balanced Latin square. Each arm occupies every position and
        # immediately precedes every other arm once per four-round block.
        require(rounds == 8 or (scenario == "shards" and rounds == 4), "incomplete topology control")
        if scenario == "batching":
            require(concurrency == 64, "wrong batching concurrency")
            arms = batching.ARMS
        elif scenario == "initial":
            require(concurrency == 64, "wrong initial concurrency")
            arms = INITIAL_TOPOLOGIES
        else:
            arms = list(SHARD_PARENTS if scenario == "shards" else density_arms(concurrency))
        plan = [[arms[(start + step) % 4] for step in (0, 1, 3, 2)]
                for start in (0, 2, 1, 3) * (rounds // 4)]
        if scenario == "initial":
            # Keep each topology's pair adjacent. Invert every pair in the
            # second block so each of the eight arms occupies every slot once.
            return [[f"{arm}:{limit}" for arm in order
                     for limit in ((8, 1) if (i + i // 4) % 2 else (1, 8))]
                    for i, order in enumerate(plan)]
        return plan
    if scenario == "mapping":
        # Alternate which physical topology is first. Exercise all six policy orders.
        policies = ["balanced", "striped", "isolated"]
        plan = []
        for i in range(rounds):
            start = (i // 2) % 3
            order = policies[start:] + policies[:start]
            arms = [f"{kind}:{policy}" for kind in ("quic", "quic-split") for policy in order]
            plan.append(arms[::-1] if i % 2 else arms)
        return plan
    if scenario in POOL_TRANSPORTS:
        pair = [f"{POOL_TRANSPORTS[scenario]}:{build}" for build in ("base", "head")]
        return [pair[::-1] if i % 2 else pair[:] for i in range(rounds)]
    if scenario == "builds":
        # Balance order within each adjacent pair and which topology goes first.
        policies = ("base", "head")
        arms = [f"{t}:{b}" for t in ("quic", "quic-split") for b in policies]
        return [arms[::-1] if i % 2 else arms[:] for i in range(rounds)]

    # Reverse each triplet in the following round. Six rounds exercise
    # every order and put each transport in each position twice.
    plan = []
    for i in range(rounds):
        choices = [f"quic:{k}" for k in WINDOWS] if scenario == "windows" else ["tcp", "quic", "quic-split"]
        if scenario == "fanout":
            choices = ["quic:single", "quic:pool", "quic:wide"]
        if scenario == "workers":
            choices = ["quic:balanced", "quic:cyclic", "quic:owned"]
        start = (i // 2) % 3
        order = choices[start:] + choices[:start]
        if i % 2:
            order.reverse()
        if scenario == "offloads":
            modes = ("on", "off") if i % 2 else ("off", "on")
            order = [f"{kind}:{mode}" for kind in order for mode in modes]
        plan.append(order)
    return plan


def ratio(top, bottom):
    require(all(type(v) in (int, float) and math.isfinite(v) and v > 0 for v in (top, bottom)),
            "invalid control measurement")
    value = top / bottom
    require(0 < value < math.inf, "invalid control ratio")
    return value


def controls(rows, plan, scenario):
    require(len(rows) == sum(map(len, plan)), "missing observations")
    if scenario == "lanes":
        lanes.check_results(rows, plan)
        comparisons = [("quic-lanes", "quic-split")]
    elif scenario == "connections":
        comparisons = [("quic", "tcp"), ("quic-split", "tcp"), ("quic-split", "quic")]
    elif scenario == "mapping":
        comparisons = [(f"{arm}:{top}", f"{arm}:{bottom}") for arm in ("quic", "quic-split")
                       for top, bottom in (("isolated", "striped"), ("striped", "balanced"))]
    elif scenario in POOL_TRANSPORTS:
        transport = POOL_TRANSPORTS[scenario]
        comparisons = [(f"{transport}:head", f"{transport}:base")]
        if scenario == "dedicated":
            require(len(plan) in DEDICATED_ROUNDS and plan == run_order(scenario, len(plan)),
                    "unbalanced dedicated order")
            for arm in plan[0]:
                require(len({r["probeSha256"] for r in rows if r["arm"] == arm}) == 1, "probe changed across rounds")
    elif scenario == "shards":
        require(plan == run_order("shards", len(plan)), "unbalanced shard order")
        require(len({row["probeSha256"] for row in rows}) == 1, "probe changed during shard comparison")
        comparisons = [("quic:three", "quic:split"), ("quic:three", "quic:shared"),
                       ("quic:eight", "quic:three"), ("quic:eight", "quic:split")]
    elif scenario == "batching":
        require(plan == run_order("batching", len(plan), 64), "unbalanced batching order")
        batching.check_results(rows)
        comparisons = batching.COMPARISONS
    elif scenario in ("initial", "openings"):
        require(plan == run_order(scenario, len(plan), 64), "unbalanced initial order")
        if scenario == "openings":
            for build in ("head", "base"):
                hashes = {row["probeSha256"] for row in rows if row["arm"].endswith(":" + build)}
                require(len(hashes) == 1, f"{build} probe changed during opening comparison")
            comparisons = [(f"{arm}:head", f"{arm}:base") for arm in OPENING_ARMS]
        else:
            require(len({row["probeSha256"] for row in rows}) == 1, "probe changed during initial comparison")
            comparisons = [(f"{arm}:8", f"{arm}:1") for arm in INITIAL_TOPOLOGIES]
        require(len({row["cipherSuite"] for row in rows}) == 1, "cipher changed during initial comparison")
        for row in rows:
            limit = row["maxConcurrentInitialConnections"]
            peak = row["peakInitialConnections"]
            arm = row["arm"].rpartition(":")[0] if scenario == "openings" else row["arm"]
            require(row["concurrency"] == 64 and arm == initial_arm(
                row["transport"], row["pool"]["sessions"], row["physicalConnections"], limit)
                and type(peak) is int and min(2, limit) <= peak <= limit, "initial result does not match its arm")
    elif scenario == "density":
        require(rows, "missing density observations")
        concurrency = rows[0]["concurrency"]
        require(plan == run_order("density", len(plan), concurrency), "unbalanced density order")
        arms = density_arms(concurrency)
        require(len({row["probeSha256"] for row in rows}) == 1, "probe changed during density comparison")
        require(len({row["cipherSuite"] for row in rows}) == 1, "cipher changed during density comparison")
        for row in rows:
            require(row["concurrency"] == concurrency and row["physicalConnections"] == 8
                    and row["arm"] == f'{row["transport"]}:{row["pool"]["sessions"]}' and row["arm"] in arms,
                    "density result does not match its arm")
        tcp, single, middle, wide = arms
        comparisons = [(single, tcp), (middle, single), (wide, single), (wide, middle)]
    elif scenario == "builds":
        comparisons = [(arm + ":head", arm + ":base") for arm in ("quic", "quic-split")]
    elif scenario == "workers":
        comparisons = [("quic:owned", "quic:cyclic"), ("quic:owned", "quic:balanced"), ("quic:cyclic", "quic:balanced")]
    elif scenario == "fanout":
        comparisons = [("quic:wide", "quic:pool"), ("quic:pool", "quic:single"), ("quic:wide", "quic:single")]
    elif scenario == "windows":
        comparisons = [("quic:stream", "quic:baseline"), ("quic:connection", "quic:baseline")]
    else:
        comparisons = [(arm + ":on", arm + ":off") for arm in ("tcp", "quic", "quic-split")]
    offset = 0
    results = {f"{a}/{b}": [] for a, b in comparisons}
    clean_rounds = {name: [] for name in results}
    for n, order in enumerate(plan, 1):
        group = rows[offset:offset + len(order)]
        offset += len(order)
        require([r["arm"] for r in group] == order and all(r["round"] == n for r in group),
                "order changed within control run")
        by_arm = {r["arm"]: r for r in group}
        for top, bottom in comparisons:
            a, b = by_arm[top], by_arm[bottom]
            if scenario != "connections" or bottom == "quic":
                require(a["cipherSuite"] == b["cipherSuite"], "cipher changed within controlled comparison")
            ratios = dict(throughput=ratio(a["throughput"], b["throughput"]),
                          cpu=ratio(a["cpu"]["totalUsPerRpc"], b["cpu"]["totalUsPerRpc"]))
            if scenario in ("density", "initial", "openings", "batching", "lanes"):
                ratios["connect"] = ratio(a["connectUs"], b["connectUs"])
                ratios["firstCall"] = ratio(a["firstCallUs"], b["firstCallUs"])
            if scenario in (*POOL_TRANSPORTS, "shards", "density", "initial", "openings", "batching", "lanes"):
                ratios["preparation"] = ratio(a["prepareUs"], b["prepareUs"])
            if scenario in (*BUILD_SCENARIOS, "shards", "density", "initial", "batching", "lanes"):
                ratios["allocated"] = ratio(a["cpu"]["allocatedBytesPerRpc"], b["cpu"]["allocatedBytesPerRpc"])
            if scenario == "batching":
                denominator = batching.cost_metrics(b)
                ratios.update({k: ratio(v, denominator[k]) for k, v in batching.cost_metrics(a).items()})
                if a["receiveBufferOverflows"] == b["receiveBufferOverflows"] == 0:
                    clean_rounds[f"{top}/{bottom}"].append(n)
            for kind in KINDS:
                ratios[kind + "P99"] = ratio(a["metrics"][kind]["p99Us"], b["metrics"][kind]["p99Us"])
            results[f"{top}/{bottom}"].append(ratios)

    def summarize(group):
        median = {k: statistics.median(r[k] for r in group) for k in group[0]} if group else None
        return dict(ratios=group, median=median)

    summaries = {name: summarize(group) for name, group in results.items()}
    if scenario == "batching":
        for name, rounds in clean_rounds.items():
            clean = summarize([results[name][n - 1] for n in rounds])
            summaries[name]["zeroOverflowPairs"] = dict(rounds=rounds, **clean)
    return summaries


def compare(rows):
    pairs = []
    for i in range(0, len(rows), 2):
        group = {row["transport"]: row for row in rows[i:i + 2]}
        ratios = {}
        for kind in KINDS:
            tcp = group["tcp"]["metrics"][kind]["p99Us"]
            quic = group["quic"]["metrics"][kind]["p99Us"]
            ratios[kind] = dict(tcpUs=tcp, quicUs=quic, quicOverTcp=quic / tcp)
        pairs.append(ratios)
    return dict(perRoundP99=pairs, medianPairedP99Ratio={
        kind: statistics.median(pair[kind]["quicOverTcp"] for pair in pairs) for kind in KINDS
    })


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    args = options()
    comparison = None
    if args.baseline_dll:
        import sys
        sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng/perf"))
        from baseline import resolve
        comparison = {"baseline": resolve("HEAD", True, args.baseline_dll.parent),
                      "candidate": resolve("HEAD", False, args.dll.parent)}
    require(platform.system() == "Linux" and os.getuid() != 0 and os.geteuid() == os.getuid(),
            "run as the non-root Ubuntu runner user")
    require(args.dll.is_file() and args.dll.name == "SharpLink.Transport.Quic.Tests.dll", "invalid probe DLL")
    dotnet = Path(shutil.which("dotnet") or "").resolve()
    require(dotnet.is_file(), "missing dotnet host")
    for tool in ("sudo", "ip", "tc", "ethtool", "setpriv", "env", "timeout"):
        system(tool)
    for sig in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
        signal.signal(sig, on_signal)
    args.output.mkdir(mode=0o700, parents=True, exist_ok=False)
    plan = run_order(args.scenario, args.rounds, args.concurrency)
    params = {key: value for key, value in vars(args).items() if key not in ("output", "dll", "baseline_dll")}
    binaries = binary_hashes(args.dll)
    baseline = binary_hashes(args.baseline_dll) if args.baseline_dll else None
    builds = {"head": (args.dll, binaries), "base": (args.baseline_dll, baseline)} if baseline else {}
    save(args.output / "manifest.json", dict(
        schema={"batching": 13, "lanes": 14}.get(args.scenario, 12), parameters=params, order=plan,
        load="closed-loop-mixed", latencyUnit="us",
        utcStart=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), runnerUid=os.getuid(),
        kernel=platform.release(), architecture=platform.machine(), python=platform.python_version(),
        workflowSha=os.environ.get("GITHUB_SHA"), scriptSha256=digest(Path(__file__)),
        **({"batchingSha256": digest(Path(batching.__file__))} if args.scenario == "batching" else {}),
        **({"lanesSha256": digest(Path(lanes.__file__))} if args.scenario == "lanes" else {}),
        binaries=binaries, baselineBinaries=baseline, comparison=comparison,
        **({"identicalBinaries": binaries == baseline} if builds else {}),
        dotnet=str(dotnet), runtimes=run(str(dotnet), "--list-runtimes"), cpuCount=os.cpu_count(),
        msquic=(run(system("dpkg-query"), "-W", "-f=${Version}", "libmsquic")
                if Path("/var/lib/dpkg/info/libmsquic.list").exists() else None),
        ip=run(system("ip"), "-V"), tc=run(system("tc"), "-V"), ethtool=run(system("ethtool"), "--version"),
    ))
    report = dict(status="running", mode=args.mode, rounds=[], failedArms=[])
    summary = args.output / "summary.json"
    save(summary, report)
    try:
        for number, order in enumerate(plan, 1):
            for arm in order:
                check_signal()
                try:
                    row = measure(dotnet, args, number, arm, builds)
                    if args.scenario == "lanes":
                        require(binary_hashes(args.dll) == binaries, "lane comparison binaries changed")
                except FailedCalls as exc:
                    # Complete the other independent controls, but never score a partial set.
                    print(str(exc), file=sys.stderr, flush=True)
                    report["failedArms"].append(dict(round=number, arm=arm, reason=str(exc)))
                else:
                    report["rounds"].append(row)
                save(summary, report)
        check_signal()
        if report["failedArms"]:
            raise FailedCalls("RPC failures in one or more arms, comparisons withheld")
        require(len({row["runtime"] for row in report["rounds"]}) == 1, "runtime changed during experiment")
        if args.mode == "p99":
            if args.scenario == "paired":
                report.update(compare(report["rounds"]))
            else:
                report["comparisons"] = controls(report["rounds"], plan, args.scenario)
                if args.scenario in ("density", "initial", "openings", "batching"):
                    report["cipherSuite"] = report["rounds"][0]["cipherSuite"]
        report["receiveBufferOverflows"] = {r["arm"] + "/" + str(r["round"]): r["receiveBufferOverflows"]
                                            for r in report["rounds"] if r["receiveBufferOverflows"]}
        report["status"] = "passed"
    except Exception as exc:
        report.update(status="failed", failure=str(exc))
        raise
    finally:
        save(summary, report)
    print(f"PASS: {summary}", flush=True)


if __name__ == "__main__":
    try:
        main()
    except FailedCalls as error:
        print(error, file=sys.stderr)
        sys.exit(85)
