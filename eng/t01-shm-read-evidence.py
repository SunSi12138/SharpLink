import argparse
import json
from pathlib import Path
import re
import statistics
import subprocess

MODES = ("none", "cancelable")
CONTROLS = ("caller-cancel", "cancel-pending", "eof", "release")


def valid_receipt(row, mode, expected_sha, *, baseline):
    return (
        row["mode"] == mode and row["pid"] > 0 and row["runtime"] == ".NET 10.0.15"
        and row["runtimeAssembly"].endswith("+" + expected_sha) and row["architecture"] == "X64"
        and row["readerCanBeCanceled"] is (mode == "cancelable")
        and not row["readerCancellationRequested"] and not row["writerCanBeCanceled"]
        and row["warmupExpected"] == row["pendingWarmupReads"] == 12_000
        and row["measuredExpected"] == row["pendingAndConsumedReads"] == 40_000
        and 0 <= row["allocationBefore"] <= row["allocationAfterReads"] <= row["allocationAfterCleanup"]
        and row["allocatedBytes"] == row["allocationAfterReads"] - row["allocationBefore"]
        and row["teardownAndRemainderBytes"] == row["allocationAfterCleanup"] - row["allocationAfterReads"]
        and (not baseline or row["allocatedBytes"] > 0)
    )


def gap(a, b):
    return abs(a - b) / ((a + b) / 2)


def qualify(mode, run):
    aa, ab = [], []
    for i in range(3):
        left, right = [run("a", mode, f"aa-{i + 1}-{pos}") for pos in (1, 2)]
        aa.append({"a1": left, "a2": right, "gap": gap(left, right)})
        if aa[-1]["gap"] > 0.03:
            return {"status": "A/A unstable: no candidate windows for this token mode", "aa": aa, "ab": ab}
    for i, order in enumerate(("ab", "ba", "ba", "ab"), start=1):
        rows = {p: run(p, mode, f"ab-{i}-{j}-{p}") for j, p in enumerate(order, start=1)}
        ab.append({"order": order, **rows, "saved": rows["a"] - rows["b"],
                   "savedFraction": 1 - rows["b"] / rows["a"]})
    # Descriptive threshold used in the historical narrow study; not RPC or release acceptance.
    return {"status": ("localized allocation win" if all(r["savedFraction"] >= 0.03 for r in ab)
                       else "no qualified localized allocation win"), "aa": aa, "ab": ab,
            "medianSavedBytesPerPendingRead": statistics.median(r["saved"] for r in ab)}


def self_test():
    actual_control, actual_candidate = "a" * 40, "b" * 40
    base = dict(mode="none", pid=1, runtime=".NET 10.0.15", runtimeAssembly="3.0.0+" + actual_control,
                architecture="X64", readerCanBeCanceled=False, readerCancellationRequested=False,
                writerCanBeCanceled=False, warmupExpected=12_000, pendingWarmupReads=12_000,
                measuredExpected=40_000, pendingAndConsumedReads=40_000, allocationBefore=100,
                allocationAfterReads=40_100, allocationAfterCleanup=41_100, allocatedBytes=40_000,
                teardownAndRemainderBytes=1_000)
    assert valid_receipt(base, "none", actual_control, baseline=True)
    assert not valid_receipt(dict(base, writerCanBeCanceled=True), "none", actual_control, baseline=True)
    assert not valid_receipt(dict(base, pendingAndConsumedReads=39_999), "none", actual_control, baseline=True)
    assert not valid_receipt(base, "cancelable", actual_control, baseline=True)
    assert not valid_receipt(base, "none", actual_candidate, baseline=False)
    called = []
    def unstable(product, mode, label):
        called.append(product)
        return 100 if len(called) == 1 else 110
    assert qualify("none", unstable)["ab"] == [] and called == ["a", "a"]
    def stable(product, mode, label):
        return 100 if product == "a" else 90
    assert qualify("none", stable)["medianSavedBytesPerPendingRead"] == 10
    print("receipt and A/A stop controls passed (synthetic only)")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--self-test", action="store_true")
    p.add_argument("--a", type=Path)
    p.add_argument("--b", type=Path)
    p.add_argument("--a-sha")
    p.add_argument("--b-sha")
    p.add_argument("--out", type=Path)
    a = p.parse_args()
    if a.self_test:
        self_test()
        return
    if not all((a.a, a.b, a.out, a.a_sha, a.b_sha)):
        p.error("supply both exact-binary DLL paths, actual checkout SHAs, and an output directory")
    if a.a_sha == a.b_sha or not all(re.fullmatch(r"[0-9a-f]{40}", sha) for sha in (a.a_sha, a.b_sha)):
        p.error("actual checkout SHAs must be distinct 40-digit lowercase hexadecimal IDs")
    a.out.mkdir(parents=True, exist_ok=True)
    dll = {"a": a.a.resolve(), "b": a.b.resolve()}
    shas = {"a": a.a_sha, "b": a.b_sha}

    def execute(product, plabel, *argv):
        out = a.out / f"{plabel}.json"
        err = a.out / f"{plabel}.stderr.log"
        with out.open("x") as stdout, err.open("x") as stderr:
            subprocess.run(["dotnet", str(dll[product]), *argv], stdout=stdout, stderr=stderr,
                           timeout=75, check=True)
        return json.loads(out.read_text())

    for product in ("a", "b"):
        for control in CONTROLS:
            row = execute(product, f"{product}-control-{control}", "control", control)
            if row != {"control": control, "outcome": "PASS"}:
                raise ValueError(f"Unexpected lifetime control receipt: {row}")

    def allocation(product, mode, label):
        row = execute(product, f"{mode}-{label}", "measure", mode)
        if not valid_receipt(row, mode, shas[product], baseline=(product == "a")):
            raise ValueError(f"Unexpected allocation receipt: {row}")
        return row["allocatedBytes"] / row["pendingAndConsumedReads"]

    conclusions = {}
    for mode in MODES:
        conclusions[mode] = qualify(mode, allocation)
        (a.out / "decision.json").write_text(json.dumps(conclusions, indent=2) + "\n")
    if any(v["status"] != "localized allocation win" for v in conclusions.values()):
        raise SystemExit("At least one token mode did not qualify; inspect the retained results.")


if __name__ == "__main__":
    main()
