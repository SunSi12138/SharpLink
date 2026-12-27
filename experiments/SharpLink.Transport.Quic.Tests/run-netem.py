#!/usr/bin/env python3
"""Paired, closed-loop SharpLink RPC measurements on disposable Ubuntu runners."""

import argparse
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


KINDS = ("unary", "named", "duplex")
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
    parser.add_argument("--rounds", type=int)
    parser.add_argument("--count", type=int, help="Measured calls per transport and round (multiple of 3)")
    parser.add_argument("--warmup", type=int)
    parser.add_argument("--sessions", type=int, default=3)
    parser.add_argument("--concurrency", type=int)
    parser.add_argument("--delay-ms", type=int, default=20, help="Per direction")
    parser.add_argument("--loss-pct", type=float, default=0.1, help="Per direction, in percent")
    parser.add_argument("--seed", type=int, help="Optional netem seed, requires kernel and tc support")
    parser.add_argument("--timeout-seconds", type=int, default=180, help="Per client process")
    args = parser.parse_args()
    smoke = args.mode == "smoke"
    for key, value in dict(rounds=1 if smoke else 3, count=24 if smoke else 3000,
                           warmup=3 if smoke else 30, concurrency=6 if smoke else 16).items():
        if getattr(args, key) is None:
            setattr(args, key, value)
    if not (1 <= args.rounds <= 20 and 1 <= args.sessions <= args.concurrency <= 1024
            and args.sessions <= 64 and args.sessions <= args.count <= 1_000_000
            and args.count >= (3 if smoke else 300) and args.count % 3 == 0
            and 0 <= args.warmup <= 10_000 and 1 <= args.delay_ms <= 250
            and 0.01 <= args.loss_pct <= 1 and 10 <= args.timeout_seconds <= 1800
            and (args.seed is None or 1 <= args.seed <= 2**31 - 50)):
        parser.error("invalid bounds, see README.md")
    args.dll = args.dll.resolve(strict=True)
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
def network(folder):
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
            run(*ns_command(name, "ethtool", "-K", "rpc0", "tso", "off", "gso", "off", "gro", "off"))
            flags = run(*ns_command(name, "ethtool", "-k", "rpc0"))
            for feature in ("tcp-segmentation-offload", "generic-segmentation-offload", "generic-receive-offload"):
                require(f"{feature}: off" in flags, f"{feature} still enabled in {name}")
            details[name] = dict(address=address, offloads=flags,
                                 links=json.loads(ip("-n", name, "-j", "addr", "show")))
        save(folder / "network.json", details)
        yield created
    finally:
        errors = []
        for name in reversed(created):
            try:
                pids = ip("netns", "pids", name)
                if pids:
                    errors.append(f"{name} still has processes {pids}")
            except Exception as exc:
                errors.append(str(exc))
            try:
                ip("netns", "delete", name)
            except Exception as exc:
                errors.append(str(exc))
        save(folder / "cleanup.json", dict(created=created, errors=errors))
        require(not errors, f"namespace cleanup incomplete: {errors}")


def configure(names, args, number, folder):
    config = {}
    for index, name in enumerate(names):
        params = ["limit", "10000", "delay", f"{args.delay_ms}ms", "loss", "random", f"{args.loss_pct:g}%"]
        if args.seed is not None:
            params += ["seed", str(args.seed + 2 * (number - 1) + index)]
        run(*ns_command(name, "tc", "qdisc", "add", "dev", "rpc0", "root", "netem", *params))
        config[name] = params
    save(folder / "netem.json", config)


def counters(names, folder, phase):
    result = {}
    for name in names:
        text = run(*ns_command(name, "tc", "-s", "qdisc", "show", "dev", "rpc0"))
        match = re.search(r"Sent (\d+) bytes (\d+) pkt \(dropped (\d+),", text)
        require(text.startswith("qdisc netem ") and "delay " in text and "loss " in text and match,
                f"missing netem configuration or counters on {name}: {text}")
        size, packets, dropped = map(int, match.groups())
        result[name] = dict(bytes=size, packets=packets, dropped=dropped, raw=text)
    save(folder / f"qdisc-{phase}.json", result)
    return result


def stop_group(name, process):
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
        try:
            process.wait(timeout=4)
            return
        except subprocess.TimeoutExpired:
            pass
    raise RuntimeError(f"could not stop probe in {name}")


@contextlib.contextmanager
def probe(name, dotnet, args, role, transport, folder, ca, port):
    # Only trusted system tools run elevated. Drop all groups and capabilities before
    # running dotnet, with no inherited runner environment or service credentials.
    command = ns_command(name, "setpriv", f"--reuid={os.getuid()}", f"--regid={os.getgid()}",
                         "--clear-groups", "--bounding-set=-all", "--no-new-privs", "--",
                         system("env"), "-i", f"HOME={Path.home()}", f"PATH={SYSTEM_PATH}",
                         "LANG=C.UTF-8", "DOTNET_NOLOGO=1", "DOTNET_CLI_TELEMETRY_OPTOUT=1",
                         f"DOTNET_ROOT={dotnet.parent}", system("timeout"), "--kill-after=5s",
                         f"{args.timeout_seconds + (60 if role == 'server' else 0)}s",
                         str(dotnet), str(args.dll), role, transport, SERVER, str(port), str(ca))
    if role == "client":
        command += (str(args.sessions), str(args.concurrency), str(args.count), "mixed", str(args.warmup))
    with (folder / f"{role}.stdout").open("wb") as out, (folder / f"{role}.stderr").open("wb") as err:
        proc = subprocess.Popen(command, stdin=subprocess.PIPE if role == "server" else subprocess.DEVNULL,
                                stdout=out, stderr=err, cwd=ca.parent, start_new_session=True)
        try:
            yield proc
        finally:
            if proc.stdin is not None:
                # EOF requests the ordinary server drain, even when the client failed.
                proc.stdin.close()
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


def run_pair(names, dotnet, args, transport, folder):
    with tempfile.TemporaryDirectory(prefix="sharplink-ca-", dir="/tmp") as temp:
        ca = Path(temp) / "ca.cer"
        with probe(names[0], dotnet, args, "server", transport, folder, ca, 0) as server:
            port = wait_ready(server, folder)
            require(ca.is_file(), "server did not write a public root certificate")
            with probe(names[1], dotnet, args, "client", transport, folder, ca, port) as client:
                deadline = time.monotonic() + args.timeout_seconds + 10
                while client.poll() is None:
                    check_signal()
                    require(server.poll() is None, f"server stopped early ({server.returncode})")
                    require(time.monotonic() < deadline, "client watchdog expired")
                    time.sleep(0.1)
                require(client.returncode == 0, f"client exited {client.returncode}, see client.stderr")
        require(server.returncode == 0, f"server exited {server.returncode}, see server.stderr")
    data = json.loads((folder / "client.stdout").read_text().splitlines()[-1])
    save(folder / "raw.json", data)
    return data


def quantiles(samples, include_tail):
    ordered = sorted(samples)
    result = {"count": len(ordered)}
    for p in ((50, 95, 99) if include_tail else (50,)):
        result[f"p{p}Us"] = ordered[math.ceil(p * len(ordered) / 100) - 1]
    return result


def validate(data, args, transport, folder):
    expected = dict(transport=transport, count=args.count, sessions=args.sessions, concurrency=args.concurrency,
                    warmup=args.warmup, workload="mixed", errors=0, topologyValid=True,
                    physicalConnections=1 if transport == "quic" else args.sessions)
    for name, value in expected.items():
        require(data[name] == value, f"unexpected {name}={data[name]!r}, expected {value!r}")
    ids = data["sessionIds"]
    hits = data["callsPerServerSession"]
    require(len(ids) == len(set(ids)) == len(hits) == args.sessions and
            all(isinstance(n, int) and n > 0 for n in hits.values()) and sum(hits.values()) == args.count,
            "incomplete measured session coverage")
    if transport == "quic":
        def streams(sessions):
            parents, numbers = zip(*(item.split("/") for item in sessions))
            require(len(set(parents)) == 1 and len(set(numbers)) == args.sessions,
                    "unexpected QUIC stream topology")
            return set(numbers)
        require(streams(ids) == streams(hits), "mismatched QUIC stream IDs")

    values = data["latencyUs"]
    require(len(values) == args.count and data["operations"] == list(KINDS) * (args.count // 3),
            "incomplete or reordered operation data")
    require(all(isinstance(x, (int, float)) and x > 0 and math.isfinite(x) for x in values),
            "failed, missing or nonfinite RPC sample")
    require(data["p99Us"] == quantiles(values, True)["p99Us"], "mixed nearest-rank P99 mismatch")
    metrics = {}
    for offset, kind in enumerate(KINDS):
        subset = values[offset::3]
        save(folder / f"{kind}.json", {"operationIds": list(range(offset, args.count, 3)), "latencyUs": subset})
        metrics[kind] = quantiles(subset, args.mode == "p99")
    return {key: data[key] for key in ("runtime", "transport", "physicalConnections", "callsPerServerSession",
                                      "elapsedSeconds", "throughput", "connectUs", "prepareUs", "firstCallUs",
                                      "errors", "topologyValid")} | {"metrics": metrics}


def measure(dotnet, args, number, transport):
    folder = args.output / f"round-{number:02d}-{transport}"
    folder.mkdir()
    print(f"Starting {folder.name}", flush=True)
    with network(folder) as names:
        configure(names, args, number, folder)
        before = counters(names, folder, "before")
        try:
            data = run_pair(names, dotnet, args, transport, folder)
        finally:
            after = counters(names, folder, "after")
        delta = {}
        for name, direction in zip(names, ("serverToClient", "clientToServer")):
            stats = {k: after[name][k] - before[name][k] for k in ("bytes", "packets", "dropped")}
            require(stats["packets"] > 0 and stats["bytes"] > 0, f"no traffic on {name}")
            require(args.mode == "smoke" or stats["dropped"] > 0, f"no observed drops on {name}")
            delta[direction] = stats
    result = validate(data, args, transport, folder) | dict(round=number, network=delta)
    save(folder / "result.json", result)
    print(json.dumps(result), flush=True)
    return result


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
    plan = [["tcp", "quic"] if i % 2 == 0 else ["quic", "tcp"] for i in range(args.rounds)]
    params = {key: value for key, value in vars(args).items() if key not in ("output", "dll")}
    save(args.output / "manifest.json", dict(
        schema=1, parameters=params, order=plan, load="closed-loop-mixed", latencyUnit="us",
        utcStart=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), runnerUid=os.getuid(),
        kernel=platform.release(), architecture=platform.machine(), python=platform.python_version(),
        workflowSha=os.environ.get("GITHUB_SHA"), scriptSha256=digest(Path(__file__)),
        binaries={p.name: digest(p) for p in sorted(args.dll.parent.glob("SharpLink*.dll"))},
        dotnet=str(dotnet), runtimes=run(str(dotnet), "--list-runtimes"), cpuCount=os.cpu_count(),
        msquic=(run(system("dpkg-query"), "-W", "-f=${Version}", "libmsquic")
                if Path("/var/lib/dpkg/info/libmsquic.list").exists() else None),
        ip=run(system("ip"), "-V"), tc=run(system("tc"), "-V"), ethtool=run(system("ethtool"), "--version"),
    ))
    report = dict(status="running", mode=args.mode, rounds=[])
    summary = args.output / "summary.json"
    save(summary, report)
    try:
        for number, order in enumerate(plan, 1):
            for transport in order:
                check_signal()
                row = measure(dotnet, args, number, transport)
                report["rounds"].append(row)
                save(summary, report)
        check_signal()
        require(len({row["runtime"] for row in report["rounds"]}) == 1, "runtime changed during experiment")
        if args.mode == "p99":
            report.update(compare(report["rounds"]))
        report["status"] = "passed"
    except Exception as exc:
        report.update(status="failed", failure=str(exc))
        raise
    finally:
        save(summary, report)
    print(f"PASS: {summary}", flush=True)


if __name__ == "__main__":
    main()
