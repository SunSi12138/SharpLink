"""Validate process receipts and recompute absolute RFC-506 measurements."""
import argparse
import hashlib
import json
from pathlib import Path
import re

MODES = ("outbound", "bidirectional")
TYPES = ("SharpLinkNodeBuilder", "SharpLinkNode", "SharpLinkRuntimeContextBuilder",
         "SharpLinkRuntimeContext", "SharpLinkServerBuilder", "SharpLinkClientBuilder",
         "ReversePeerTransport", "PeerSession", "InboundDirection")
RESOURCES = ("rss", "heap", "fragmented", "handles", "allocated")


def require(condition, where):
    if not condition:
        raise ValueError(where)


def decode(data):
    def unique(pairs):
        require(len(dict(pairs)) == len(pairs), "Duplicate JSON keys")
        return dict(pairs)
    return json.loads(data, object_pairs_hook=unique)


def dump(value):
    return json.dumps(value, sort_keys=True, ensure_ascii=False, allow_nan=False, indent=2) + "\n"


def positive(n):
    return type(n) is int and n > 0


def endpoint(row, mode, count, side):
    where = f"{mode}/{count}/{side}"
    dialer = side == "dialer"
    receive = count if not dialer or mode == "bidirectional" else 0
    invoke = count if dialer or mode == "bidirectional" else 0
    require(row["mode"] == mode and row["side"] == side and positive(row["count"]) and row["count"] == count
            and positive(row["pid"]) and positive(row["frequency"]) and positive(row["cores"])
            and type(row["serverGc"]) is bool and re.fullmatch(r"10\.0\.[0-9]+", row["runtime"]), f"{where}: process")
    initial = dict.fromkeys(TYPES, 0)
    before = dict(initial, SharpLinkNodeBuilder=1, SharpLinkRuntimeContextBuilder=1,
                  SharpLinkNode=1, SharpLinkRuntimeContext=1)
    live = dict(before, PeerSession=count, InboundDirection=receive)
    require(dump(row["initial"]) == dump(initial), f"{where}: initial constructors")
    r = row["report"]
    require(positive(r["port"]) and r["port"] < 65536, f"{where}: port")
    points = (r["before"], r["live"], row["after"])
    for stage, p, expected in zip(("before", "held", "after"), points, (before, live, live), strict=True):
        require(dump(p["constructors"]) == dump(expected), f"{where}: {stage} constructors")
        require(all(positive(p[k]) for k in ("rss", "handles", "heap", "allocated"))
                and type(p["fragmented"]) is int and 0 <= p["fragmented"] <= p["heap"],
                f"{where}: {stage} resources")
    ticks = [points[0]["ticks"], r["start"], r["finish"], points[1]["ticks"], points[2]["ticks"]]
    require(all(map(positive, ticks)) and ticks == sorted(set(ticks))
            and points[0]["allocated"] <= points[1]["allocated"] <= points[2]["allocated"], f"{where}: timing")
    identities = dict(sessions=count, ids=count, owners=1, contexts=1, attached=count, sockets=count,
                      transports=count, writers=count, inbound=receive, dialers=count if dialer else 0,
                      invoke=invoke, receive=receive, active=count)
    require(dump(r["identities"]) == dump(identities), f"{where}: live object identities")
    final = dict(requests=0 if dialer else count, replies=count if dialer else 0, closed=count, joined=count,
                 registered=0, stopped=True, active=0, queued=0)
    require(dump({k: r[k] for k in final}) == dump(final), f"{where}: workload or teardown")
    remaining = row["reachableSessions"]
    require(type(remaining) is int and 0 <= remaining <= count, f"{where}: weak references")

    def delta(point):
        return {key: point[key] - points[0][key] for key in RESOURCES}

    return dict(mode=mode, sessions=count, side=side, constructors=points[2]["constructors"],
                heldRss=points[1]["rss"], heldMinusBefore=delta(points[1]), afterMinusBefore=delta(points[2]),
                reachableSessions=remaining, intervalSeconds=(r["finish"] - r["start"]) / row["frequency"])


def replay(raw, sha):
    data = decode(raw)
    counts = data["sessions"]
    require(re.fullmatch("[0-9a-f]{40}", sha) and data["commit"] == sha, "Expected candidate commit")
    require(type(counts) is list and counts and all(map(positive, counts)) and sorted(set(counts)) == counts,
            "Expected increasing session counts")
    modules = data["modules"]
    require(all(f"SharpLink.{name}.dll" in modules for name in ("Client", "Server", "Runtime", "RoleProbe"))
            and all(re.fullmatch("[0-9a-f]{64}", v) for v in modules.values()), "Incomplete module hashes")
    rows = data["rows"]
    require(len(rows) == len(counts) * 4 and len({(r["runtime"], r["frequency"], r["cores"], r["serverGc"]) for r in rows}) == 1,
            "Incomplete matrix or mismatched runtimes")
    result = []
    for count in counts:
        for mode in MODES:
            listener, dialer = rows[len(result):len(result) + 2]
            require(listener["pid"] != dialer["pid"] and listener["report"]["port"] == dialer["report"]["port"],
                    "Expected two processes on the same port")
            result.append(endpoint(listener, mode, count, "listener"))
            result.append(endpoint(dialer, mode, count, "dialer"))
    return dict(commit=sha, rawSha256=hashlib.sha256(raw.encode()).hexdigest(), endpoints=result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("raw", type=Path)
    parser.add_argument("--sha", required=True)
    options = parser.parse_args()
    print(dump(replay(options.raw.read_bytes().decode(), options.sha)), end="")
