"""Exercise 5.0 transport mappings in separate processes inside an isolated Linux network namespace."""
import argparse
import asyncio
import itertools
import json
import math
from pathlib import Path
import re
import statistics
import subprocess
import sys

CASES = ("tls", "shared", "exclusive")
OPERATIONS = 512
SESSIONS = 4


def require(condition, message):
    if not condition:
        raise ValueError(message)


def link(condition):
    qdisc = subprocess.check_output(["tc", "-s", "qdisc", "show", "dev", "lo"], text=True)
    dropped = re.search(r"dropped (\d+)", qdisc)
    require(dropped, "missing kernel drop counters")
    if condition == "loopback":
        require(qdisc.startswith("qdisc noqueue ") and int(dropped[1]) == 0,
                f"loopback has an unexpected impairment: {qdisc}")
    else:
        require(qdisc.startswith("qdisc netem ") and re.search(r"delay 10(?:\.0+)?ms\b", qdisc)
                and re.search(r"loss (?:random )?0\.50*%", qdisc), f"unexpected link: {qdisc}")
    return dict(qdisc=qdisc, dropped=int(dropped[1]))


def finite(value):
    # JSON booleans also pass math.isfinite and compare equal to integer counts.
    return type(value) in (int, float) and math.isfinite(value)


def p99(samples):
    require(samples and all(finite(x) and x >= 0 for x in samples), "invalid timing samples")
    return sorted(samples)[math.ceil(len(samples) * .99) - 1]


def summarize(mapping, client, server):
    parents = 1 if mapping == "shared" else SESSIONS
    require(all(type(endpoint["parents"]) is int and endpoint["parents"] == parents
                and endpoint["sessions"] == SESSIONS for endpoint in (client, server)),
            "physical connection count changed")
    require(len(client["latencyUs"]) == OPERATIONS and client["bytes"] == 256 and client["workers"] == 8
            and server["executed"] == SESSIONS + 32 + OPERATIONS, "incomplete message validation")
    require(len(client["handshakeUs"]) == len(client["firstUs"]) == SESSIONS, "missing cold observations")
    duration = client["elapsedSeconds"]
    require(finite(duration) and duration > 0, "invalid duration")
    values = dict(operationsPerSecond=OPERATIONS / duration, steadyP99Us=p99(client["latencyUs"]),
                  handshakeP99Us=p99(client["handshakeUs"]), firstCallP99Us=p99(client["firstUs"]))
    for role, result in (("client", client), ("server", server)):
        m = result["metrics"]
        require(len(m["sendQueueUs"]) == OPERATIONS
                and len(m["admissionQueueUs"]) == (OPERATIONS if role == "server" else 0)
                and type(m["rss"]) is int and m["rss"] > 0 and finite(m["cpuMs"]) and m["cpuMs"] >= 0,
                f"incomplete {role} telemetry")
        values[role + "QueueP99Us"] = p99(m["sendQueueUs"])
        if role == "server":
            values["serverAdmissionQueueP99Us"] = p99(m["admissionQueueUs"])
        values[role + "RssBytes"] = m["rss"]
        values[role + "CpuMs"] = m["cpuMs"]
    # Every request and response was validated. A missing, duplicated or failed
    # call aborts the run and gets a failure receipt instead of a summary.
    require(type(client["failures"]) is int and client["failures"] == 0, "invalid or nonzero RPC failure count")
    values["errorRate"] = client["failures"] / OPERATIONS
    return values


def drop_counts(initial, steady_start, steady_end, final):
    a, b, c, d = (reading["dropped"] for reading in (initial, steady_start, steady_end, final))
    require(a <= b <= c <= d, "kernel drop counter regressed during the run")
    return d - a, c - b


async def run_pair(dotnet, dll, mapping, condition):
    active = []

    async def launch(role):
        child = await asyncio.create_subprocess_exec(dotnet, dll, "--measure", role, mapping,
                                                     stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)
        active.append(child)
        return child

    async def read(child):
        line = await asyncio.wait_for(child.stdout.readline(), 90)
        require(line, f"{mapping} endpoint {child.pid} exited without a receipt")
        return json.loads(line)

    async def send(child, message):
        child.stdin.write((message + "\n").encode())
        await child.stdin.drain()

    try:
        server = await launch("listen")
        hello = await read(server)
        client = await launch("dial")
        await send(client, json.dumps(hello))
        ready = await read(client)
        require(ready == {"ready": SESSIONS, "parents": 1 if mapping == "shared" else SESSIONS},
                f"unexpected client topology {ready}")
        # Keep tc out of both CPU windows and exclude handshakes, warmup and teardown.
        steady_start = link(condition)
        await send(server, "start")
        require(await read(server) == ready, "server and client topologies differ")
        await send(client, "start")
        measured = await read(client)
        require(measured["failures"] == 0,
                f'{measured["failures"]}/{OPERATIONS} RPCs failed (rate={measured["failures"] / OPERATIONS})')
        await send(server, "finish")
        executed = await read(server)
        steady_end = link(condition)
        await asyncio.gather(*(send(child, "quit") for child in active))
        codes = await asyncio.wait_for(asyncio.gather(*(child.wait() for child in active)), 30)
        require(codes == [0, 0], f"endpoint exit codes {codes}")
        return {"client": measured, "server": executed, "values": summarize(mapping, measured, executed),
                "steadyLinkBefore": steady_start, "steadyLinkAfter": steady_end}
    finally:
        for child in active:
            if child.returncode is None:
                try:
                    child.kill()
                except ProcessLookupError:
                    pass
                await child.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dotnet")
    parser.add_argument("dll", type=Path)
    parser.add_argument("condition", choices=("loopback", "netem"))
    parser.add_argument("output", type=Path)
    parser.add_argument("--commit", required=True)
    args = parser.parse_args()
    require(re.fullmatch("[a-f0-9]{40}", args.commit), "expected a commit SHA")
    args.output.mkdir(parents=True, exist_ok=False)

    def save(name, data):
        with (args.output / f"{name}.json").open("x") as out:
            json.dump(data, out, indent=2, allow_nan=False)

    before = link(args.condition)
    save("link-before", before)
    groups = {mapping: [] for mapping in CASES}
    drops = dict.fromkeys(CASES, 0)
    steady_drops = dict.fromkeys(CASES, 0)
    for index, order in enumerate(itertools.islice(itertools.permutations(CASES), 5)):
        for position, mapping in enumerate(order):
            name = f"round-{index}-{position}-{mapping}"
            print(name, flush=True)
            try:
                initial = link(args.condition)
                pair = asyncio.run(run_pair(args.dotnet, args.dll, mapping, args.condition))
                final = link(args.condition)
                pair.update(linkBefore=initial, linkAfter=final)
                total, steady = drop_counts(initial, pair["steadyLinkBefore"], pair["steadyLinkAfter"], final)
                drops[mapping] += total
                steady_drops[mapping] += steady
            except Exception as error:
                save(name, dict(status="Failed", reason=str(error), commit=args.commit))
                raise
            save(name, dict(**pair, commit=args.commit, mapping=mapping, condition=args.condition))
            groups[mapping].append(pair["values"])
    after = link(args.condition)
    save("link-after", after)
    if args.condition == "netem":
        require(min(drops.values()) > 0 and sum(drops.values()) <= after["dropped"] - before["dropped"],
                f"each mapping needs observed kernel drops: {drops}")
    summary = {}
    for mapping, rows in groups.items():
        summary[mapping] = {}
        for key in rows[0]:
            values = [row[key] for row in rows]
            summary[mapping][key] = dict(median=statistics.median(values), min=min(values), max=max(values))
    report = dict(commit=args.commit, condition=args.condition, command=sys.argv, measurements=summary,
                  kernelDrops=drops, steadyKernelDrops=steady_drops)
    save("summary", report)
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
