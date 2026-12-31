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
    if condition == "loopback":
        require("netem" not in qdisc, "loopback has an unexpected impairment")
        return dict(qdisc=qdisc, dropped=0)
    require(qdisc.startswith("qdisc netem ") and re.search(r"delay 10(?:\.0+)?ms\b", qdisc)
            and re.search(r"loss (?:random )?0\.50*%", qdisc), f"unexpected link: {qdisc}")
    dropped = re.search(r"dropped (\d+)", qdisc)
    require(dropped, "missing netem drop counters")
    return dict(qdisc=qdisc, dropped=int(dropped[1]))


def p99(samples):
    require(samples and all(math.isfinite(x) and x >= 0 for x in samples), "invalid timing samples")
    return sorted(samples)[math.ceil(len(samples) * .99) - 1]


def summarize(mapping, client, server):
    require(client["sessions"] == SESSIONS and client["parents"] == (1 if mapping == "shared" else SESSIONS),
            "physical connection count changed")
    require(len(client["latencyUs"]) == OPERATIONS and client["bytes"] == 256 and client["workers"] == 8
            and server["executed"] == SESSIONS + 32 + OPERATIONS, "incomplete message validation")
    require(len(client["handshakeUs"]) == len(client["firstUs"]) == SESSIONS, "missing cold observations")
    duration = client["elapsedSeconds"]
    require(math.isfinite(duration) and duration > 0, "invalid duration")
    values = dict(operationsPerSecond=OPERATIONS / duration, steadyP99Us=p99(client["latencyUs"]),
                  handshakeP99Us=p99(client["handshakeUs"]), firstCallP99Us=p99(client["firstUs"]))
    for role, result in (("client", client), ("server", server)):
        m = result["metrics"]
        require(len(m["sendQueueUs"]) == OPERATIONS and m["rss"] > 0 and m["cpuMs"] >= 0,
                f"incomplete {role} telemetry")
        values[role + "QueueP99Us"] = p99(m["sendQueueUs"])
        values[role + "RssBytes"] = m["rss"]
        values[role + "CpuMs"] = m["cpuMs"]
    # Every request and response was validated. A missing, duplicated or failed
    # call aborts the run and gets a failure receipt instead of a summary.
    values["errorRate"] = client["failures"] / OPERATIONS
    require(values["errorRate"] == 0, "at least one RPC failed")
    return values


async def run_pair(dotnet, dll, mapping):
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
        await send(server, "start")
        require(await read(server) == {"ready": SESSIONS}, "missing server sessions")
        await send(client, "start")
        measured = await read(client)
        require(measured["failures"] == 0,
                f'{measured["failures"]}/{OPERATIONS} RPCs failed (rate={measured["failures"] / OPERATIONS})')
        await send(server, "finish")
        executed = await read(server)
        await asyncio.gather(*(send(child, "quit") for child in active))
        codes = await asyncio.wait_for(asyncio.gather(*(child.wait() for child in active)), 30)
        require(codes == [0, 0], f"endpoint exit codes {codes}")
        return {"client": measured, "server": executed, "values": summarize(mapping, measured, executed)}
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
    for index, order in enumerate(itertools.islice(itertools.permutations(CASES), 5)):
        for position, mapping in enumerate(order):
            name = f"round-{index}-{position}-{mapping}"
            print(name, flush=True)
            try:
                initial = link(args.condition)
                pair = asyncio.run(run_pair(args.dotnet, args.dll, mapping))
                final = link(args.condition)
                pair.update(linkBefore=initial, linkAfter=final)
                drops[mapping] += final["dropped"] - initial["dropped"]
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
    report = dict(commit=args.commit, condition=args.condition, command=sys.argv, measurements=summary, kernelDrops=drops)
    save("summary", report)
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
