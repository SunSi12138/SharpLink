import json
import re
import statistics
import sys
from collections import Counter
from pathlib import Path

CASES = ("single", "nested", "parallel-a", "parallel-b")
EXPECTED = Counter((case, sample) for case in CASES for sample in range(3))
PATTERN = re.compile(
    r"^\[ObservableMeter\] case=(\S+) sample=(\d+) polls=(\d+) thread=(\d+) "
    r"bytes=(\d+) nsPerPoll=([0-9.]+) start=(\d+) end=(\d+)$",
    re.MULTILINE,
)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_receipt(path, arm, jit):
    content = path.read_text()
    headers = re.findall(r"^\[ObservableMeter\] mode=(\S+) runtime=(\S+) tiered=(\S+)$", content, re.MULTILINE)
    require(len(headers) == 1 and headers[0][0] == arm
            and headers[0][1].startswith("10.")
            and headers[0][2] == ("0" if jit == "fixed" else "default"),
            f"{path}: invalid mode/runtime/JIT provenance")

    rows = [
        {"case": m[1], "sample": int(m[2]), "polls": int(m[3]), "thread": int(m[4]),
         "bytes": int(m[5]), "nsPerPoll": float(m[6]), "start": int(m[7]), "end": int(m[8])}
        for m in PATTERN.finditer(content)
    ]
    require(Counter((r["case"], r["sample"]) for r in rows) == EXPECTED,
            f"{path}: missing or duplicate declared window")
    require(all(r["polls"] == 8192 and r["thread"] > 0 and r["start"] < r["end"] for r in rows),
            f"{path}: invalid poll count/thread/window")
    by_case = {case: sorted((r for r in rows if r["case"] == case), key=lambda r: r["sample"])
               for case in CASES}
    threads = {case: {r["thread"] for r in subset} for case, subset in by_case.items()}
    require(all(len(ids) == 1 for ids in threads.values()), f"{path}: case changed recording thread")
    require(threads["single"] == threads["nested"], f"{path}: nested recording moved off the main thread")
    require(len(threads["single"] | threads["parallel-a"] | threads["parallel-b"]) == 3,
            f"{path}: parallel recording threads are not independent")
    require(all(left["end"] <= right["start"]
                for subset in by_case.values() for left, right in zip(subset, subset[1:])),
            f"{path}: samples on the same thread overlap or are out of order")
    for left, right in zip(by_case["parallel-a"], by_case["parallel-b"]):
        require(max(left["start"], right["start"]) < min(left["end"], right["end"]),
                f"{path}: parallel sample {left['sample']} has no actual window overlap")

    positive = re.findall(r"^\[ObservableMeter\] positiveControlBytes=(\d+) rejected=True$", content, re.MULTILINE)
    require(len(positive) == 1 and int(positive[0]) >= 128 * 128, f"{path}: missing rejected positive control")
    receipts = re.findall(r"^\[ObservableMeter\] (ZERO|NONZERO) instruments=5 windows=12 rawBytes=\[([^\]]*)\]$",
                          content, re.MULTILINE)
    require(len(receipts) == 1, f"{path}: missing final receipt")
    result, raw = receipts[0]
    ordered = [r["bytes"] for case in CASES for r in by_case[case]]
    require([int(value) for value in raw.split(", ")] == ordered, f"{path}: final raw receipt differs from windows")
    require((result == "ZERO") == all(value == 0 for value in ordered), f"{path}: inconsistent zero verdict")
    return rows


def summarize(root, mode):
    require(mode in ("qualification", "historical-ab"), "unknown qualification mode")
    arms = ("candidate",) if mode == "qualification" else ("baseline", "candidate")
    summary = []
    for jit in ("default", "fixed"):
        for arm in arms:
            logs = sorted(root.glob(f"{jit}-{arm}-*.log"))
            require(len(logs) == 2, f"{jit}/{arm}: expected two fresh-process receipts")
            all_rows = [row for log in logs for row in read_receipt(log, arm, jit)]
            for case in CASES:
                rows = [r for r in all_rows if r["case"] == case]
                raw = [r["bytes"] for r in rows]
                item = {
                    "jit": jit, "arm": arm, "case": case, "rawBytes": raw,
                    "medianBytesPerPoll": statistics.median(r["bytes"] / r["polls"] for r in rows),
                    "medianNsPerPoll": statistics.median(r["nsPerPoll"] for r in rows),
                    "strictZero": all(value == 0 for value in raw),
                }
                print(json.dumps(item), flush=True)
                summary.append(item)
    (root / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
    # A historical baseline is not a positive control. The mandatory qualification
    # uses only current source; any nonzero raw window in a selected arm fails.
    require(all(item["strictZero"] for item in summary), "nonzero allocation window")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: summarize.py EVIDENCE_DIR qualification|historical-ab")
    summarize(Path(sys.argv[1]), sys.argv[2])
