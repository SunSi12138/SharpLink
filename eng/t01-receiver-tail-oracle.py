"""Independent T01 per-offer receiver-tail receipt decoder (no timing or transport)."""
import argparse
import gzip
import io
import json
import struct
from pathlib import Path

HEADER = struct.Struct("<iiqi")
ROW = struct.Struct("<qqqqqq")
MAGIC = 0x54303152
PHASES = ("receiver-tail-trial", "receiver-delay-positive")


def p99(values):
    return sorted(values)[(99 * len(values) + 99) // 100 - 1] if values else None


def score(stream, *, first, start, offers_per_tick, positive):
    def read_exact(n):
        data = stream.read(n)
        if len(data) != n:
            raise ValueError("truncated ledger")
        return data
    magic, schema, frequency, planned = HEADER.unpack(read_exact(HEADER.size))
    if magic != MAGIC or schema != 1 or frequency <= 0 or planned < 1 or planned > 240_000:
        raise ValueError("bad ledger header")
    caller, ingress, receiver, intended_receiver, slip, holds = [], [], [], [], [], []
    missed = bad = 0
    for slot in range(planned):
        offer, intended, actual, local, entry, delivered = ROW.unpack(read_exact(ROW.size))
        if offer != first + slot or intended != start + (slot // offers_per_tick) * frequency // 50:
            raise ValueError(f"slot mapping mismatch at row {slot}")
        if not any((actual, local, entry, delivered)):
            missed += 1
            continue
        if min(actual, local, entry, delivered) <= 0 or not (intended <= actual <= entry <= delivered) or local < actual:
            bad += 1
            continue
        caller.append(local - actual)
        ingress.append(entry - actual)
        receiver.append(delivered - actual)
        intended_receiver.append(delivered - intended)
        slip.append(actual - intended)
        if positive and offer % 25 == 0:
            holds.append(delivered - entry)
    if stream.read(1):
        raise ValueError("trailing ledger bytes")
    intended_p99 = p99(intended_receiver)
    return frequency, dict(Planned=planned, Matched=len(receiver), MissedSlots=missed, BadRecords=bad,
        CallerCompletionP99Ticks=p99(caller), SubmitToEntryP99Ticks=p99(ingress),
        SubmitToDeliveryP99Ticks=p99(receiver), IntendedToDeliveryP99ForMatchedTicks=intended_p99,
        FullOfferedPopulationP99Ticks=intended_p99 if len(receiver)==planned else None,
        SubmitSlipP99Ticks=p99(slip), HeldOffers=len(holds), MinimumSelectedHoldTicks=min(holds) if holds else None)


def verify(raw, receipt, sha):
    w = receipt["measured"]
    if (receipt["phase"] not in PHASES or not receipt["runtimeAssembly"].endswith("+"+sha)
            or receipt["runtime"] != ".NET 10.0.15" or receipt["architecture"] != "X64"
            or receipt["availableProcessors"] != 2 or receipt["serverGc"] is not False
            or not receipt["valid"] or not receipt["cadenceQualified"]):
        raise ValueError("wrong revision/profile or ineligible run")
    for phase in ("initial", "warmDrain", "final"):
        d = receipt[phase]
        if not d["IsDrained"] or not d["SameConnection"] or d["InvalidDeliveries"]:
            raise ValueError("invalid physical drain: " + phase)
    frequency, verified = score(raw, first=120_000, start=w["Start"], offers_per_tick=160,
                                positive=receipt["phase"] == "receiver-delay-positive")
    if frequency != receipt["stopwatchFrequency"] or any(receipt["receiver"][key] != value for key, value in verified.items()):
        raise ValueError("raw receiver quantiles disagree with receipt")
    if (w["Planned"] != verified["Planned"] or w["Planned"] != 240_000 or
            w["CallerP99StopwatchTicks"] != verified["CallerCompletionP99Ticks"] or
            verified["Matched"] != w["Succeeded"] or w["Succeeded"] != receipt["delivered"] or
            verified["MissedSlots"] != w["MissedCadenceOffers"] or verified["BadRecords"] or w["Errors"]):
        raise ValueError("offer accounting disagrees with receiver joins or caller p99")
    for label, seconds in (("warm", 15), ("measured", 30)):
        row = receipt[label]
        elapsed = (row["Stop"] - row["Start"]) / frequency
        if (row["OfferedRate"] != 8000 or row["Seconds"] != seconds or row["Planned"] != 8000*seconds
                or elapsed <= 0 or row["Planned"] != row["Attempted"] + row["MissedCadenceOffers"]
                or row["Attempted"] != row["Succeeded"] or row["Errors"] or row["MaxDeliveryBacklog"] > 320):
            raise ValueError("cadence/accounting disagree: " + label)
        for k in ("Planned", "Succeeded", "DeliveredAtStop"):
            if not 7760 <= row[k]/elapsed <= 8080:
                raise ValueError(f"{label} {k} throughput outside 97–101% band")
    return verified


def self_test():
    n, base, f = 100, 20_000, 1_000_000
    def file(positive, miss=False, wrong_id=False):
        values = [HEADER.pack(MAGIC, 1, f, n)]
        for i in range(n):
            v = ((0, 0, 0, 0) if miss and i == 99 else
                 (base+1000, base+2000, base+3000, base+3000+(2000 if positive and i%25==0 else 0)))
            values.append(ROW.pack(i+(1 if wrong_id and i==99 else 0), base, *v))
        return io.BytesIO(b"".join(values))
    _, a = score(file(False), first=0, start=base, offers_per_tick=n, positive=False)
    _, b = score(file(True), first=0, start=base, offers_per_tick=n, positive=True)
    _, c = score(file(False, True), first=0, start=base, offers_per_tick=n, positive=False)
    if b["SubmitToDeliveryP99Ticks"] - a["SubmitToDeliveryP99Ticks"] != 2000:
        raise AssertionError("receiver tail control")
    assert b["CallerCompletionP99Ticks"] == a["CallerCompletionP99Ticks"]
    assert c["MissedSlots"] == 1 and c["FullOfferedPopulationP99Ticks"] is None
    try:
        score(file(False, wrong_id=True), first=0, start=base, offers_per_tick=n, positive=False)
    except ValueError:
        print("PASS: independent synthetic +2 ms receiver P99, distinct caller P99, censoring and bad-ID rejection.")
        return
    raise AssertionError("wrong stable ID escaped")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--self-test", action="store_true")
    p.add_argument("--raw", type=Path)
    p.add_argument("--receipt", type=Path)
    p.add_argument("--sha")
    a = p.parse_args()
    if a.self_test:
        self_test()
        return
    if not all((a.raw, a.receipt, a.sha)):
        p.error("require raw pack, receipt and exact product SHA")
    with gzip.open(a.raw, "rb") as raw:
        print(json.dumps(verify(raw, json.loads(a.receipt.read_text()), a.sha)))


if __name__ == "__main__":
    main()
