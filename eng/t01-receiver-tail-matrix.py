"""Serial, fixed #1001 T01 receiver-tail matrix; no adaptive reruns or merge decision."""
import argparse
from datetime import datetime, timezone
import gzip
import json
import math
from pathlib import Path
from statistics import median
import subprocess
import uuid

from importlib.machinery import SourceFileLoader
from importlib.util import module_from_spec, spec_from_loader

loader = SourceFileLoader("receiver_oracle", str(Path(__file__).with_name("t01-receiver-tail-oracle.py")))
spec = spec_from_loader(loader.name, loader)
assert spec is not None
oracle = module_from_spec(spec)
loader.exec_module(oracle)

ASSAY = ("a", "hold", "a")
BLOCKS = ("abba", "baab", "abba", "baab")
AA_LIMITS = {"cpuTicksPerDelivery": 3, "callerP99Us": 5, "submitToDeliveryP99Us": 5}


def utc():
    return datetime.now(timezone.utc).isoformat()


def write_json(path, value):
    with path.open("w") as f:
        json.dump(value, f, indent=2, allow_nan=False)
        f.write("\n")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def abs_calibration_us(calibration, frequency):
    pairs = calibration["pairs"]
    require(calibration["iterations"] == 65_536 and calibration["stopwatchFrequency"] == frequency
            and calibration["writesAndClockReadsPerTimedIteration"] == 4 and len(pairs) == 6,
            "wrong calibration profile")
    deltas = []
    for i, pair in enumerate(pairs):
        require(pair["firstTimed"] is bool(i % 2) and min(pair["first"], pair["second"]) > 0,
                "invalid or unbalanced clock calibration")
        delta = pair["first"] - pair["second"]
        deltas.append(delta if pair["firstTimed"] else -delta)
    return abs(median(deltas)) * 1_000_000 / (frequency * calibration["iterations"])


def row_from_receipt(receipt, verified, role):
    positive = role == "hold"
    frequency = receipt["stopwatchFrequency"]
    w, warm = receipt["measured"], receipt["warm"]
    require(receipt["phase"] == oracle.PHASES[int(positive)], "wrong execution role")
    require(uuid.UUID(receipt["PhysicalSession"]).int != 0, "missing physical session ID")
    for label, expected in (("initial", 0), ("warmDrain", warm["Succeeded"]),
                            ("final", warm["Succeeded"] + w["Succeeded"])):
        drain = receipt[label]
        require(drain["ExpectedDeliveries"] == drain["Delivered"] == expected
                and all(drain[x] == 0 for x in (
                    "InvalidDeliveries", "LogicalClientCalls", "PendingClientCalls", "ClientReservations",
                    "ClientSendBytes", "GlobalServerCalls", "PendingServerAdmissions", "ServerConnectionCalls",
                    "ServerCancellations", "ServerSendBytes"))
                and all(drain[x] is True for x in (
                    "SameConnection", "ClientSendIdle", "ClientReceivePending", "ServerSendIdle",
                    "ServerReceivePending", "IsDrained")), f"{label}: physical drain counters")
    for window in (w, warm):
        series = window["PerTick"]
        require(len(series) == window["Seconds"] * 50
                and 0 <= window["DeliveredAtStop"] <= window["Succeeded"]
                and 0 <= window["MaxDeliveryBacklog"] <= 320
                and max(tick["DeliveryBacklog"] for tick in series) == window["MaxDeliveryBacklog"]
                and all(tick["DeliveryBacklog"] == max(0, tick["Succeeded"] - tick["Delivered"])
                        and 0 <= tick["DeliveryBacklog"] <= 320
                        and min(tick["Succeeded"], tick["Delivered"], tick["ClientSendBytes"],
                                tick["ServerSendBytes"]) >= 0 for tick in series)
                and series[-1]["Succeeded"] == window["Succeeded"], "inconsistent backlog series")
    require(receipt["drainedStop"] >= w["Stop"] and receipt["tailCpuTicks"] >= 0
            and w["CpuEnd"] > w["CpuStart"], "invalid CPU or drain endpoints")
    cpu = receipt["cpuTicksIncludingDrainPerDelivery"]
    expected = (w["CpuEnd"] - w["CpuStart"] + receipt["tailCpuTicks"]) / receipt["delivered"]
    require(isinstance(cpu, (int, float)) and cpu > 0 and math.isclose(cpu, expected, rel_tol=1e-12),
            "invalid CPU/delivery accounting")
    row = dict(role=role, cpuTicksPerDelivery=cpu, tailCpuTicks=receipt["tailCpuTicks"],
               physicalSession=receipt["PhysicalSession"], fullyDrained=receipt["delivered"],
               attempted=w["Attempted"], planned=w["Planned"], missed=w["MissedCadenceOffers"],
               deliveredAtStop=w["DeliveredAtStop"], maxBacklog=w["MaxDeliveryBacklog"])
    for key, output in (("Planned", "plannedPerSecond"), ("Attempted", "attemptedPerSecond"),
                        ("DeliveredAtStop", "deliveredAtStopPerSecond")):
        row[output] = w[key] * frequency / (w["Stop"] - w["Start"])
    row["drainSeconds"] = (receipt["drainedStop"] - w["Stop"]) / frequency
    for key, output in (("CallerCompletionP99Ticks", "callerP99Us"), ("SubmitToEntryP99Ticks", "submitToEntryP99Us"),
                        ("SubmitToDeliveryP99Ticks", "submitToDeliveryP99Us"),
                        ("IntendedToDeliveryP99ForMatchedTicks", "intendedToDeliveryP99ForMatchedUs"),
                        ("FullOfferedPopulationP99Ticks", "fullOfferedPopulationP99Us"),
                        ("SubmitSlipP99Ticks", "submitSlipP99Us"), ("MinimumSelectedHoldTicks", "minimumHoldUs")):
        value = verified[key]
        require(value is None or type(value) is int and value >= 0, "invalid quantile/hold: " + key)
        row[output] = None if value is None else value * 1_000_000 / frequency
    require(all(row[key] is not None and row[key] > 0 for key in ("callerP99Us", "submitToDeliveryP99Us")),
            "missing or nonpositive P99")
    row["held"] = verified["HeldOffers"]
    require(positive or (not row["held"] and row["minimumHoldUs"] is None), "unexpected hold in primary trial")
    row["calibrationAbsMediansUs"] = [abs_calibration_us(receipt["receiverCalibration"][x], frequency)
                                     for x in ("before", "after")]
    return row


def assay(rows):
    first, hold, last = rows
    separation = hold["submitToDeliveryP99Us"] - max(first["submitToDeliveryP99Us"], last["submitToDeliveryP99Us"])
    minimum_calibrated_gap = 10 * max(x for row in rows for x in row["calibrationAbsMediansUs"])
    eligible = (hold["held"] * 100 >= hold["planned"] * 3
                and hold["minimumHoldUs"] is not None and hold["minimumHoldUs"] >= 1_000
                and separation >= max(500, minimum_calibrated_gap))
    return dict(hardEligible=eligible, observedGapUs=separation,
                requiredGapUs=max(500, minimum_calibrated_gap), minimumHoldUs=hold["minimumHoldUs"],
                held=hold["held"], interpretation="Large injected fixture-boundary hold only, not 2–5% sensitivity.")


def gap(a, b):
    return {key: 200 * abs(a[key] - b[key]) / (a[key] + b[key]) for key in AA_LIMITS}


def collect(run, status, save):
    rows = [run(f"assay-{i:02d}-{role}", role) for i, role in enumerate(ASSAY, 1)]
    status["assay"] = assay(rows)
    save()
    require(status["assay"]["hardEligible"], "dev-only large-hold assay inconclusive; no candidate runs permitted")
    for index, order in enumerate(BLOCKS, 1):
        a, b = (run(f"block-{index:02d}-aa-{i:02d}-a", "a") for i in (1, 2))
        gaps = gap(a, b)
        status["aa"].append(dict(block=index, order=order, gapPercent=gaps,
                                 qualified=all(gaps[k] <= AA_LIMITS[k] for k in gaps)))
        if not status["aa"][-1]["qualified"]:
            print(f"A/A {index}: numeric drift {gaps}; collecting only predeclared exploratory rows", flush=True)
        save()
        for i, role in enumerate(order, 1):
            run(f"block-{index:02d}-{order}-{i:02d}-{role}", role)


def invoke(args):
    out = args.out
    status = dict(state="running", rows=[], aa=[], aaLimitsPercent=AA_LIMITS, plannedBlocks=list(BLOCKS),
                  rate=8000, note="Descriptive only; no merge or product timing-equivalence decision.")
    out.mkdir(parents=True, exist_ok=True)

    def save():
        tmp = out / "matrix-status.json.tmp"
        write_json(tmp, status)
        tmp.replace(out / "matrix-status.json")

    def run(tag, role):
        baseline = role != "b"
        product_dll, sha = (args.a, args.dev_sha) if baseline else (args.b, args.candidate_sha)
        mode = "--positive-control" if role == "hold" else "--trial"
        raw, receipt, err = (out / (tag + suffix) for suffix in (".bin.gz", ".json", ".stderr"))
        print(f"{utc()} START {tag} sha={sha}", flush=True)
        boundary = dict(tag=tag, role=role, sha=sha, started=utc(), ended=None, exitCode=None)
        trace = out / (tag + ".boundary.json")
        write_json(trace, boundary)
        try:
            with receipt.open("x") as stdout, err.open("x") as stderr:
                result = subprocess.run(["taskset", "-c", args.cpus, "dotnet", product_dll, mode, "8000", raw],
                                        stdout=stdout, stderr=stderr, timeout=95, check=False)
            boundary["exitCode"] = result.returncode
            require(result.returncode == 0, f"{tag} process exited {result.returncode}")
            result_json = json.loads(receipt.read_text())
            with gzip.open(raw, "rb") as source:
                verified = oracle.verify(source, result_json, sha)
            write_json(out / (tag + ".raw-verified.json"), verified)
            row = row_from_receipt(result_json, verified, role)
            status["rows"].append(dict(tag=tag, sha=sha, **row))
            save()
            print(f"{utc()} VALID {tag} callerP99Us={row['callerP99Us']:.3f} "
                  f"receiverP99Us={row['submitToDeliveryP99Us']:.3f} maxBacklog={row['maxBacklog']}", flush=True)
            return row
        except (OSError, ValueError, KeyError, TypeError, AttributeError, EOFError, subprocess.SubprocessError) as error:
            boundary["error"] = str(error)
            raise
        finally:
            boundary["ended"] = utc()
            write_json(trace, boundary)

    save()
    try:
        collect(run, status, save)
    except (OSError, ValueError, KeyError, TypeError, AttributeError, EOFError, subprocess.SubprocessError) as error:
        status.update(state="STOPPED; NO MERGE", error=str(error))
        save()
        print(status["state"] + ": " + str(error), flush=True)
        return 1
    qualified = all(item["qualified"] for item in status["aa"])
    status["state"] = "A/A QUALIFIED; DESCRIPTIVE ONLY" if qualified else "UNQUALIFIED; NO MERGE"
    save()
    print(status["state"], flush=True)
    return 0 if qualified else 2


def self_test():
    def exercise(failed_assay=False, aa_drift=False, fail_at=None):
        seen = []
        status = {"aa": []}
        def run(tag, role):
            seen.append(role)
            if len(seen) == fail_at:
                raise ValueError("mock hard-invalid receipt")
            return dict(role=role, planned=240_000, held=9600 if role == "hold" else 0,
                        minimumHoldUs=2_000 if role == "hold" else None, callerP99Us=5,
                        submitToDeliveryP99Us=2_000 if role == "hold" and not failed_assay else 100,
                        cpuTicksPerDelivery=70 if aa_drift and tag.endswith("aa-02-a") else 50,
                        calibrationAbsMediansUs=[0.10, 0.12])
        try:
            collect(run, status, lambda: None)
        except ValueError:
            if not failed_assay and fail_at is None:
                raise
        if failed_assay:
            assert seen == list(ASSAY) and not status["assay"]["hardEligible"]
        elif fail_at:
            assert len(seen) == fail_at
        else:
            assert seen == list(ASSAY + tuple("".join("aa" + order for order in BLOCKS)))
            assert all(x["qualified"] is (not aa_drift) for x in status["aa"])
    exercise()
    exercise(failed_assay=True)
    exercise(aa_drift=True)
    exercise(fail_at=9)
    print("PASS: dev-only assay gate, 27 exact serial arms, numeric drift continuation, hard stop.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--a", type=Path)
    parser.add_argument("--b", type=Path)
    parser.add_argument("--dev-sha")
    parser.add_argument("--candidate-sha")
    parser.add_argument("--cpus")
    parser.add_argument("--out", type=Path)
    args = parser.parse_args()
    if args.self_test:
        self_test()
        return 0
    if not all((args.a, args.b, args.dev_sha, args.candidate_sha, args.cpus, args.out)):
        parser.error("both prepared DLLs and exact product commits, CPU affinity and output directory required")
    return invoke(args)


if __name__ == "__main__":
    raise SystemExit(main())
