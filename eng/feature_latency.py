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


def describe_feature_latency(raw):
    """Project already validated v1 raw data; no receipt mutation or cross-process clock arithmetic."""
    if (type(raw.get("schemaVersion")) is not int or raw["schemaVersion"] != 1 or
            raw.get("mode") != "performance"):
        raise ValueError("expected a v1 performance report")
    profile = raw.get("featureProfile")
    if profile == "tcp-oneway-plain":
        # Independent issue and handler completion rates are not per-call latencies.
        return {"featureProfile": profile, "latency": "not-measured"}
    if profile != "tcp-named-stream-credit512":
        raise ValueError("unsupported latency boundary")
    windows = raw.get("windows")
    if not isinstance(windows, list) or len(windows) != 1 or not isinstance(windows[0], dict):
        raise ValueError("expected exactly one named-credit window")
    row = windows[0]
    if row.get("kind") != "timed-stream" or row.get("sameSessionDrained") is not True:
        raise ValueError("expected a drained timed-stream window")
    frequency = raw.get("frequency")
    latency = describe_ticks(row.get("latencyTicks"), expected_count=row.get("flows"), frequency=frequency)
    elapsed = _positive(row.get("elapsedTicks"), "client window")
    # Serial SendAsync measurements are inside the client window, which also
    # includes other work. Subtracting the samples cannot yield drain duration.
    if sum(row["latencyTicks"]) > elapsed:
        raise ValueError("serial latency samples exceed their client window")
    return {
        "featureProfile": profile,
        "logical": {"boundary": "caller-send-async-return-per-flow", **latency},
        "clientThroughLocalDrain": {"windowTicks": elapsed, "frequencyHz": frequency},
        "physical": {"sameSessionDrained": True, "drainOnlyMicroseconds": None},
    }
