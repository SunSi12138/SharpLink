"""Fixed-topology client batching crossed with veth segmentation and aggregation."""

from copy import copy
import json
import re


THRESHOLDS = {"balanced": 16 << 10, "throughput": 64 << 10}
ARMS = tuple(f"quic:{profile}:{mode}" for profile in THRESHOLDS for mode in ("off", "on"))
COMPARISONS = [(f"quic:throughput:{mode}", f"quic:balanced:{mode}") for mode in ("off", "on")] + [
    (f"quic:{profile}:on", f"quic:{profile}:off") for profile in THRESHOLDS]
WORKLOAD = dict(mode="p99", rounds=8, sessions=8, concurrency=64, count=3000, warmup=30,
                delay_ms=20, loss_pct=0, seed=None)


def arm_options(args, arm):
    if arm not in ARMS or any(getattr(args, k) != v for k, v in WORKLOAD.items()):
        raise RuntimeError("invalid batching workload or arm")
    result = copy(args)
    _, result.profile, result.offloads = arm.split(":")
    result.parents, result.initial = 8, 1
    return result


def check_arm(args, transport, window=None):
    if (window is not None or (args.sessions, args.concurrency, args.parents, args.initial) != (8, 64, 8, 1)
            or f"{transport}:{args.profile}:{args.offloads}" not in ARMS):
        raise RuntimeError("unexpected batching setup")


def check_delay(text):
    # tc prints the qdisc options before the first newline, followed by stats.
    line = text.splitlines()[0]
    if not re.search(r"\blimit 10000\s+delay\s+(?:20(?:\.0+)?ms|20000us)(?:\s+seed \d+)?\s*$", line):
        raise RuntimeError(f"expected only 20 ms fixed delay on netem: {line}")


def check_policy(policy, profile):
    if not isinstance(policy, dict) or profile not in THRESHOLDS or policy.get("profile") != profile.title():
        raise RuntimeError("wrong client batching profile")
    flush = policy.get("flush")
    if (flush != dict(generation=0, flushSizeThreshold=THRESHOLDS[profile], maxLatency="00:00:00")
            or type(flush["generation"]) is not int or type(flush["flushSizeThreshold"]) is not int):
        raise RuntimeError("wrong flush threshold, generation or latency")
    config = policy.get("configuration")
    limits = dict(maxSendQueueBytes=8 << 20, minConnectionsPerEndpoint=8, maxConnectionsPerEndpoint=8,
                  authenticationConfigured=True)
    if (not isinstance(config, dict) or not isinstance(config.get("requestTimeout"), dict)
            or any(type(config.get(k)) is not type(v) or config[k] != v for k, v in limits.items())
            or config["requestTimeout"].get("timeout") != "00:00:15"):
        raise RuntimeError("wrong client queue, pool, authentication or request timeout")
    return config


def cost_metrics(row):
    # MsQuic and process counters cover mixed RPCs. Namespace counters include
    # startup, warmup and drain, so keep their totals separate in each direction.
    metrics = {}
    for side, direction in (("client", "clientToServer"), ("server", "serverToClient")):
        cpu = row["cpu"][side]
        metrics[side + "CpuUsPerRpc"] = (cpu["userMs"] + cpu["systemMs"]) * 1000 / WORKLOAD["count"]
        for key in ("sendCalls", "sentDatagrams", "receivedDatagrams", "receiveEvents"):
            metrics[side + key[0].upper() + key[1:]] = cpu["quic"][key]
        network = row["network"][direction]
        metrics[side + "QdiscPackets"] = network["packets"]
        metrics[side + "LinkPackets"] = network["linkTx"]["packets"]
        metrics[side + "UdpOutDatagrams"] = network["protocol"]["UdpOutDatagrams"]
    return metrics


def check_results(rows):
    if len({(row["probeSha256"], row["runtime"], row["cipherSuite"]) for row in rows}) != 1:
        raise RuntimeError("probe, runtime or cipher changed during batching comparison")
    configs = set()
    for row in rows:
        arm = row["arm"]
        if (arm not in ARMS or row["transport"] != "quic" or row["concurrency"] != 64
                or row["pool"]["sessions"] != 8 or row["physicalConnections"] != 8
                or row["streamsOpened"] != 8 or row["dialAttempts"] != 8
                or row["maxConcurrentInitialConnections"] != 1 or row["peakInitialConnections"] != 1
                or row["offloads"] != arm.split(":")[2]):
            raise RuntimeError("batching result does not match its arm")
        overflow = 0
        for direction in ("serverToClient", "clientToServer"):
            net = row["network"][direction]
            udp = net["protocol"]
            if (net["dropped"] or net["linkTx"]["dropped"] or net["linkTx"]["errors"]
                    or udp["UdpSndbufErrors"] or udp["UdpRcvbufErrors"] < 0
                    or udp["UdpInErrors"] != udp["UdpRcvbufErrors"]):
                raise RuntimeError("unexpected packet loss in batching result")
            overflow += udp["UdpRcvbufErrors"]
        if row["receiveBufferOverflows"] != overflow:
            raise RuntimeError("UDP overflow counts disagree")
        config = check_policy(row["batching"], arm.split(":")[1])
        configs.add(json.dumps(config, allow_nan=False, sort_keys=True))
    if len(configs) != 1:
        raise RuntimeError("client configuration changed across batching arms")
