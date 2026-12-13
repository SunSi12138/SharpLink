"""Descriptive latency only, after feature-matrix.validate_raw. Never grants qualification."""

_MAX_TICKS = (1 << 63) - 1
# Same nearest ranks as StageLatencyRecorder.Percentile. Integer permille avoids
# rounding a boundary upward and avoids turning 99.9 into the key for 99.
_RANKS = (("p50", 500), ("p95", 950), ("p99", 990), ("p999", 999))


def _positive(value, label):
    if type(value) is not int or not 0 < value <= _MAX_TICKS:
        raise ValueError(f"expected positive Int64 {label}")
    return value


def describe_ticks(ticks, *, expected_count, frequency):
    """One latency population, never elapsed averages or TimeSpan CPU ticks."""
    count = _positive(expected_count, "sample count")
    _positive(frequency, "Stopwatch frequency")
    if not isinstance(ticks, list) or len(ticks) != count:
        raise ValueError("missing or mismatched latency samples")
    if any(type(tick) is not int or not 0 <= tick <= _MAX_TICKS for tick in ticks):
        raise ValueError("invalid latency tick")
    ordered = sorted(ticks)
    ranks = {name: (count * permille + 999) // 1000 for name, permille in _RANKS}
    return {
        "sampleCount": count,
        "frequencyHz": frequency,
        "nearestRanks": ranks,
        "latencyMicroseconds": {
            name: ordered[rank - 1] * 1_000_000 / frequency for name, rank in ranks.items()
        },
        "p999UsesMaximumRank": ranks["p999"] == count,
    }


def _single(rows, kind):
    if (not isinstance(rows, list) or len(rows) != 1 or not isinstance(rows[0], dict) or
            rows[0].get("kind") != kind):
        raise ValueError(f"expected exactly one {kind} window")
    return rows[0]


def describe_feature_latency(entry, raw):
    """Project the same raw object and regenerated plan entry used in receipt replay."""
    profile, adapter = entry["featureProfile"], entry["adapter"]
    if (entry["mode"] != "performance" or type(raw.get("schemaVersion")) is not int or
            raw["schemaVersion"] != 1):
        raise ValueError("expected a v1 performance report")
    # Prepared Add predates the feature runner. Its report omits mode and
    # featureProfile; validate_raw already binds its transport, shape and Meter.
    prepared = adapter == "prepared-unary"
    if (raw.get("mode", "performance" if prepared else None) != "performance" or
            raw.get("featureProfile", profile if prepared else None) != profile):
        raise ValueError("latency report does not match the verified entry")
    if profile == "tcp-oneway-plain":
        # Independent issue and handler completion rates are not per-call latencies.
        return {"featureProfile": profile, "latency": "not-measured"}

    row = raw
    boundary = "rpc-caller"
    window = "throughLogicalCompletion"
    if adapter == "named-credit512":
        row = _single(raw.get("windows"), "timed-stream")
        count = row.get("flows")
        boundary = ("caller-send-controlled-async-return-per-successful-flow" if "controlWitness" in entry
                    else "caller-send-async-return-per-flow")
        window = "clientThroughLocalDrain"
    elif adapter in ("unary-controls", "admission-compression", "admission-retry"):
        row = _single(raw.get("samples"), "rpc")
        boundary = entry.get("latencyKind", boundary)
        # A held request and its follower are two logical calls but only one
        # timed follower. The window also includes holder setup and completion.
        count = row.get("logicalCompleted" if adapter == "unary-controls" else "completedIterations")
    elif prepared or adapter == "call-lifetime":
        count = raw.get("operations")
    elif adapter == "unary-split":
        count = raw.get("logicalCompleted")
    else:
        return {"featureProfile": profile, "latency": "unsupported"}

    if adapter == "unary-split":
        clock = raw["client"]
        elapsed = _positive(clock.get("elapsedTicks"), "client window")
        drained = raw.get("clientDrained") is True and raw.get("serverDrained") is True
    else:
        clock = raw
        elapsed = _positive(row.get("elapsedTicks"), "caller window")
        drained = row.get("sameSessionDrained") is True
    if not drained:
        raise ValueError("missing drain witness")
    frequency = clock.get("frequency")
    latency = describe_ticks(row.get("latencyTicks"), expected_count=count, frequency=frequency)
    # These caller samples are serial even when their holders overlap. The
    # remaining window time is not a measurement of drain duration.
    if sum(row["latencyTicks"]) > elapsed:
        raise ValueError("serial latency samples exceed their caller window")
    return {
        "featureProfile": profile,
        "logical": {"boundary": boundary, **latency},
        window: {"windowTicks": elapsed, "frequencyHz": frequency},
        "physical": {"sameSessionDrained": True, "drainOnlyMicroseconds": None},
    }
