import json
import re
import statistics
import sys
from pathlib import Path

root = Path(sys.argv[1])
pattern = re.compile(
    r"\[ObservableMeter\] case=(\S+) sample=(\d+) polls=(\d+) thread=(\d+) bytes=(\d+) nsPerPoll=([0-9.]+)"
)
summary = []
for jit in ("default", "fixed"):
    for arm in ("baseline", "candidate"):
        logs = sorted(root.glob(f"{jit}-{arm}-*.log"))
        assert len(logs) == 2
        all_rows = []
        for log in logs:
            rows = [
                {"case": m[1], "sample": int(m[2]), "polls": int(m[3]), "thread": int(m[4]),
                 "bytes": int(m[5]), "nsPerPoll": float(m[6])}
                for m in pattern.finditer(log.read_text())
            ]
            assert len(rows) == 12, log
            assert all(r["polls"] == 8192 for r in rows), log
            assert {r["case"] for r in rows} == {"single", "nested", "parallel-a", "parallel-b"}, log
            assert "instruments=5 windows=12" in log.read_text(), log
            positive = re.search(r"\[ObservableMeter\] positiveControlBytes=(\d+) rejected=True", log.read_text())
            assert positive and int(positive[1]) >= 128 * 128, log
            all_rows.extend(rows)
        for case in ("single", "nested", "parallel-a", "parallel-b"):
            rows = [r for r in all_rows if r["case"] == case]
            assert len(rows) == 6
            raw = [r["bytes"] for r in rows]
            item = {"jit": jit, "arm": arm, "case": case, "rawBytes": raw,
                    "medianBytesPerPoll": statistics.median(r["bytes"] / r["polls"] for r in rows),
                    "medianNsPerPoll": statistics.median(r["nsPerPoll"] for r in rows),
                    "strictZero": all(b == 0 for b in raw)}
            print(json.dumps(item), flush=True)
            summary.append(item)
(root / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
# Both arms now retain the original scalar polling path. An allocation in either
# arm is evidence of a failed qualification, not a successful positive control.
assert all(r["strictZero"] for r in summary)
