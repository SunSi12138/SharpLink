"""Same-runner, same-job #1001 T01 timing diagnostic; never merge authority."""
import argparse
from datetime import datetime, timezone
import json
import math
from pathlib import Path
import statistics
import subprocess

RATE = 8_000
AA_PAIRS = 4
AB_ORDERS = ("ab", "ba") * 4
CPU_AA_LIMIT = 0.03
P99_AA_LIMIT = 0.05
DEV = "2bc6e9f76e4990b7bafbee9196f69deb79bfe409"
CANDIDATE = "9c16ea7c302850538fef93d963b81c0c5f274b9b"
KEYS = ("cpuTicksPerDelivered", "callerP99Microseconds", "offeredPerSecond", "attemptedPerSecond",
        "deliveredPerSecond", "deliveredIncludingDrainPerSecond", "maxDeliveryBacklog", "maxClientBytes",
        "maxServerBytes")


class HardIneligible(Exception):
    pass


def must(condition, reason):
    if not condition:
        raise HardIneligible(reason)


def verified_metrics(raw, sha):
    must(raw["phase"] == "comparison-trial" and raw["runtime"] == ".NET 10.0.15", "phase or runtime")
    must(raw["runtimeAssembly"].endswith("+" + sha) and raw["architecture"] == "X64"
         and raw["availableProcessors"] == 2 and raw["serverGc"] is False, "binary or runtime profile")
    must(raw["valid"] and raw["cadenceQualified"] and raw["PhysicalSession"], "product or cadence receipt")
    for phase in ("initial", "warmDrain", "final"):
        end = raw[phase]
        must(end["IsDrained"] and end["SameConnection"] and end["InvalidDeliveries"] == 0
             and end["Delivered"] == end["ExpectedDeliveries"], f"physical boundary {phase}")

    frequency = raw["stopwatchFrequency"]
    must(frequency > 0, "clock")
    for name, seconds in (("warm", 15), ("measured", 30)):
        w = raw[name]
        must(w["OfferedRate"] == RATE and w["Seconds"] == seconds and w["Planned"] == RATE * seconds
             and len(w["PerTick"]) == seconds * 50, f"schedule {name}")
        must(w["HasCompleteAccounting"] and w["CadenceQualified"]
             and w["Planned"] == w["Succeeded"] + w["Errors"] + w["MissedCadenceOffers"]
             and w["Attempted"] == w["Succeeded"] + w["Errors"] and w["Errors"] == 0
             and 0 <= w["DeliveredAtStop"] <= w["Succeeded"] <= w["Planned"]
             and w["MaxDeliveryBacklog"] <= RATE // 50 * 2, f"offer/cadence/backlog {name}")
        must(w["CpuEnd"] >= w["CpuStart"] and w["Stop"] > w["Start"], f"CPU endpoints {name}")
        elapsed = (w["Stop"] - w["Start"]) / frequency
        must(0.97 * RATE <= w["Planned"] / elapsed <= 1.01 * RATE
             and 0.97 * RATE <= w["Succeeded"] / elapsed <= 1.01 * RATE
             and 0.97 * RATE <= w["DeliveredAtStop"] / elapsed <= 1.01 * RATE,
             f"real offered/accepted/received rates outside 97–101% in {name}")

    w = raw["measured"]
    elapsed = (w["Stop"] - w["Start"]) / frequency
    delivered = raw["delivered"]
    must(raw["warmDrain"]["Delivered"] == raw["warm"]["Succeeded"]
         and raw["final"]["Delivered"] - raw["warmDrain"]["Delivered"] == delivered == w["Succeeded"],
         "business delivery delta mismatch")
    must(raw["drainedStop"] >= w["Stop"] and raw["tailCpuTicks"] >= 0 and delivered > 0, "physical tail")
    cpu = (w["CpuEnd"] + raw["tailCpuTicks"] - w["CpuStart"]) / delivered
    p99 = w["CallerP99Microseconds"]
    must(math.isfinite(cpu) and cpu > 0 and p99 is not None and math.isfinite(p99) and p99 > 0
         and math.isclose(cpu, raw["cpuTicksIncludingDrainPerDelivery"]), "CPU or local Send-P99 value")
    return dict(cpuTicksPerDelivered=cpu, callerP99Microseconds=p99,
                offeredPerSecond=w["Planned"] / elapsed, attemptedPerSecond=w["Attempted"] / elapsed,
                deliveredPerSecond=w["DeliveredAtStop"] / elapsed,
                deliveredIncludingDrainPerSecond=delivered * frequency / (raw["drainedStop"] - w["Start"]),
                maxDeliveryBacklog=w["MaxDeliveryBacklog"], maxClientBytes=w["MaxClientSendBytes"],
                maxServerBytes=w["MaxServerSendBytes"], delivered=delivered,
                planned=w["Planned"], missed=w["MissedCadenceOffers"])


def relative_gap(x, y):
    return abs(x - y) / ((x + y) / 2)


def run_sequence(run, report, save):
    aa, ab = report["aa"], report["ab"]
    for i in range(1, AA_PAIRS + 1):
        a = run("a", f"aa-{i}-1-a")
        b = run("a", f"aa-{i}-2-a")
        cpu = relative_gap(a["cpuTicksPerDelivered"], b["cpuTicksPerDelivered"])
        p99 = relative_gap(a["callerP99Microseconds"], b["callerP99Microseconds"])
        aa.append(dict(pair=i, first=a, second=b, cpuGap=cpu, p99Gap=p99,
                       withinLimits=cpu <= CPU_AA_LIMIT and p99 <= P99_AA_LIMIT))
        save()
    report["aaWithinLimits"] = all(p["withinLimits"] for p in aa)
    report["status"] = ("A/A numeric thresholds passed; paired diagnostic"
                        if report["aaWithinLimits"] else "UNQUALIFIED: exploratory A/B only; NO MERGE")
    save()
    for i, order in enumerate(AB_ORDERS, start=1):
        pair = {role: run(role, f"ab-{i}-{pos}-{role}") for pos, role in enumerate(order, start=1)}
        changes = {key: 100 * (pair["b"][key] / pair["a"][key] - 1)
                   if pair["a"][key] else None for key in KEYS}
        ab.append(dict(pair=i, order=order, a=pair["a"], b=pair["b"], candidateRelativeChangePct=changes))
        save()
    report["complete"] = True
    report["descriptive"] = {
        role: {key: statistics.median(p[role][key] for p in ab) for key in KEYS} for role in ("a", "b")
    }
    report["medianPairedChangePct"] = {
        key: statistics.median([x for p in ab if (x := p["candidateRelativeChangePct"][key]) is not None])
        if any(p["candidateRelativeChangePct"][key] is not None for p in ab) else None for key in KEYS
    }
    save()


def self_test():
    def run_case(*, numeric_bad=False, hard_bad_at=None):
        report, calls = dict(aa=[], ab=[]), []
        def run(role, label):
            calls.append((role, label))
            if len(calls) == hard_bad_at:
                raise HardIneligible(label)
            metrics = {k: 100 for k in KEYS}
            if numeric_bad and label == "aa-1-2-a":
                metrics["cpuTicksPerDelivered"] = 112
            return metrics
        try:
            run_sequence(run, report, lambda: None)
        except HardIneligible:
            return report, calls
        return report, calls
    stable, flow = run_case()
    assert stable["complete"] and stable["aaWithinLimits"] and len(flow) == 24
    assert ''.join(role for role, _ in flow) == "a" * 8 + "".join(AB_ORDERS)
    unstable, flow = run_case(numeric_bad=True)
    assert unstable["complete"] and not unstable["aaWithinLimits"] and len(flow) == 24
    assert "NO MERGE" in unstable["status"]
    stopped, flow = run_case(hard_bad_at=2)
    assert len(flow) == 2 and not stopped["ab"]
    stopped, flow = run_case(numeric_bad=True, hard_bad_at=11)
    assert len(flow) == 11 and len(stopped["ab"]) == 1 and not stopped.get("complete")
    print("PASS: same-job order, numeric A/A exploratory branch, and hard-ineligible stops (synthetic).")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--self-test", action="store_true")
    p.add_argument("--a", type=Path)
    p.add_argument("--b", type=Path)
    p.add_argument("--cpus")
    p.add_argument("--out", type=Path)
    opt = p.parse_args()
    if opt.self_test:
        self_test()
        return
    if not all((opt.a, opt.b, opt.cpus, opt.out)):
        p.error("require both DLLs, one shared CPU-affinity string and evidence output")
    opt.out.mkdir(parents=True, exist_ok=True)
    dlls = {"a": opt.a.resolve(), "b": opt.b.resolve()}
    shas = {"a": DEV, "b": CANDIDATE}
    report = dict(status="checking A/A", comparisonRate=RATE, warmSeconds=15, steadySeconds=30,
                  maxCpuAaGap=CPU_AA_LIMIT, maxP99AaGap=P99_AA_LIMIT, mergeAuthority="none",
                  complete=False, cpus=opt.cpus, shas=shas, aa=[], ab=[], executed=[])
    output = opt.out / "comparison.json"
    def save():
        part = output.with_suffix(".tmp")
        part.write_text(json.dumps(report, indent=2) + "\n")
        part.replace(output)
    def run(role, label):
        raw_path = opt.out / f"{label}.json"
        entry = dict(role=role, sha=shas[role], label=label, utcStart=datetime.now(timezone.utc).isoformat())
        report["executed"].append(entry)
        try:
            with raw_path.open("x") as stdout, (opt.out / f"{label}.stderr").open("x") as stderr:
                result = subprocess.run(["taskset", "-c", opt.cpus, "dotnet", str(dlls[role]),
                                         "--trial", "8000"], stdout=stdout, stderr=stderr, timeout=95)
            entry["exit"] = result.returncode
            must(result.returncode == 0, f"{label} exited {result.returncode}")
            metrics = verified_metrics(json.loads(raw_path.read_text()), shas[role])
            entry["hardEligible"] = True
            print(label, json.dumps(metrics), flush=True)
            return metrics
        except (HardIneligible, OSError, subprocess.TimeoutExpired, ValueError, KeyError, TypeError) as exc:
            entry["hardEligible"] = False
            entry["reason"] = str(exc)
            raise HardIneligible(f"{label}: {exc}") from exc
        finally:
            entry["utcEnd"] = datetime.now(timezone.utc).isoformat()
            save()
    try:
        run_sequence(run, report, save)
    except HardIneligible as exc:
        report["status"] = "HARD INELIGIBLE: stop; NO MERGE"
        report["reason"] = str(exc)
        save()
        raise SystemExit(str(exc))
    print(report["status"], flush=True)


if __name__ == "__main__":
    main()
