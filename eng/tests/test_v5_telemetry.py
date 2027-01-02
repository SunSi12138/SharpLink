"""Synthetic inputs for the RFC-526 replayer only. No performance evidence is produced."""
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location(
    "telemetry", Path(__file__).resolve().parents[1] / "perf/v5/telemetry/replay.py")
telemetry = importlib.util.module_from_spec(spec)
spec.loader.exec_module(telemetry)
SHA = "a" * 40


def synthetic():
    data = dict(commit=SHA, serverCommit=SHA, instruments=list(telemetry.INSTRUMENTS), frequency=10**9,
                run="4312", attempt="2", startedMs=1000, completedMs=92000,
                runtime="10.0.16", cores=4, serverGc=False, transport="TCP loopback", workers=8,
                warmupPerRow=1024, countsIncludeWarmup=True, rows=[])
    for i in range(15):
        r, p = divmod(i, 3)
        mode = (r + p) % 3
        n = 9216 if mode else 0
        w = 1024 if mode else 0
        warmup = dict(Calls=2*w, Attempts=w, Activities=3*w if mode == 2 else 0, Acquired=w, Returned=w, Active=0)
        observers = {}
        for phase in ("before", "warmup", "measured", "drained", "after"):
            enabled = phase not in ("before", "after")
            observers[phase] = dict(enabledInstruments=7 if enabled and mode else 0,
                                    activityListener=enabled and mode == 2)
        seconds = 1 + r
        allocated = 8192 * (r + 100)
        start = (1 + 6*i) * 10**9
        first = (1 + i) * 10**6
        data["rows"].append(dict(round=r+1, position=p+1, mode=telemetry.MODES[mode],
                                 warmupValidated=1024, warmupCounters=warmup, validated=8192, observers=observers,
                                 startTimestamp=start, endTimestamp=start + seconds*10**9,
                                 startBytes=first, endBytes=first+allocated, elapsedSeconds=seconds,
                                 throughput=8192/seconds, allocatedBytes=allocated,
                                 allocatedBytesPerCall=allocated/8192, Calls=2*n, Attempts=n,
                                 Activities=3*n if mode == 2 else 0, Acquired=n, Returned=n, Active=0))
    return data


def encode(data):
    return json.dumps(data).encode()


class ReplayTests(unittest.TestCase):
    def reject(self, change):
        data = synthetic()
        change(data)
        with self.assertRaises(ValueError):
            telemetry.replay(encode(data), SHA)

    def test_rotations_digest_and_medians(self):
        raw = encode(synthetic())
        summary = telemetry.replay(raw, SHA)
        self.assertEqual(summary["rawSha256"], hashlib.sha256(raw).hexdigest())
        self.assertEqual(summary["evidence"], "listener-checkpoints")
        self.assertEqual(summary["medians"], {mode: dict(throughput=8192/3, allocatedBytesPerCall=102)
                                              for mode in telemetry.MODES})

    def test_missing_duplicate_or_reordered_rows(self):
        self.reject(lambda d: d["rows"].pop())
        self.reject(lambda d: d["rows"].reverse())
        self.reject(lambda d: d["rows"].__setitem__(3, d["rows"][0]))
        self.reject(lambda d: d["rows"][0].update(mode="meter"))

    def test_observers_include_the_ambient_state_and_disposal(self):
        for index, phase, key, value in [(0, "measured", "enabledInstruments", 1),
                                         (0, "warmup", "activityListener", True),
                                         (1, "drained", "activityListener", True),
                                         (1, "measured", "enabledInstruments", 6),
                                         (2, "before", "enabledInstruments", 7),
                                         (2, "measured", "activityListener", False),
                                         (2, "after", "activityListener", True),
                                         (2, "drained", "activityListener", 1)]:
            with self.subTest(index=index, phase=phase, key=key):
                self.reject(lambda d: d["rows"][index]["observers"][phase].update({key: value}))
        self.reject(lambda d: d["rows"][7]["observers"].pop("after"))
        self.reject(lambda d: d["instruments"].pop())

    def test_exact_counts_and_numerical_integrity(self):
        for key, value in (("round", True), ("position", 3.0), ("validated", 8191),
                           ("warmupValidated", 1023), ("Calls", 16384), ("Attempts", 8192),
                           ("Acquired", 8192), ("Returned", 8192), ("Active", False),
                           ("Activities", 24576), ("allocatedBytes", -1), ("startBytes", 1),
                           ("endBytes", 1), ("allocatedBytesPerCall", 99.99), ("throughput", 8193),
                           ("startTimestamp", 1), ("endTimestamp", 1), ("elapsedSeconds", 0),
                           ("elapsedSeconds", float("nan")), ("throughput", float("inf"))):
            with self.subTest(key=key, value=value):
                self.reject(lambda d: d["rows"][2].update({key: value}))
        self.reject(lambda d: d["rows"][1]["warmupCounters"].update(Calls=2047))
        self.reject(lambda d: d["rows"][2]["warmupCounters"].update(Activities=0))
        self.reject(lambda d: d["rows"][1].update(Acquired=0, Returned=0, Active=0))
        self.reject(lambda d: d["rows"][1].update(elapsedSeconds=2, throughput=4096))
        self.reject(lambda d: d["rows"][1].update(allocatedBytes=8192, allocatedBytesPerCall=1))
        self.reject(lambda d: d["rows"][1].update(startTimestamp=1, endTimestamp=10**9+1))

    def test_revision_and_metadata(self):
        for key, value in (("commit", "b"*40), ("serverCommit", "c"*40), ("workers", 7),
                           ("cores", True), ("serverGc", 0), ("transport", "pipe"), ("frequency", 10**6),
                           ("runtime", "11.0.0"), ("warmupPerRow", 0), ("countsIncludeWarmup", 1)):
            self.reject(lambda d: d.update({key: value}))
        with self.assertRaises(ValueError):
            telemetry.replay(b'{"commit":"other",' + encode(synthetic())[1:], SHA)
        with self.assertRaises(ValueError):
            telemetry.replay(encode(synthetic()), SHA[:8])

    def test_old_artifacts_are_only_for_historical_inspection(self):
        data = synthetic()
        legacy = {key: data[key] for key in telemetry.HEADER}
        legacy["rows"] = [{key: row[key] for key in telemetry.ROW} for row in data["rows"]]
        raw = encode(legacy)
        with self.assertRaises(ValueError):
            telemetry.replay(raw, SHA)
        self.assertEqual(telemetry.replay(raw, SHA, historical=True)["evidence"], "historical-counts-only")
        with self.assertRaises(ValueError):
            telemetry.replay(encode(synthetic()), SHA, historical=True)

    def test_process_window_and_optional_local_identity(self):
        self.reject(lambda d: d.update(completedMs=89998))
        self.reject(lambda d: d.update(startedMs=True))
        self.reject(lambda d: d.update(run=None))
        self.reject(lambda d: d.update(attempt="0"))
        self.reject(lambda d: d.update(run=4312))
        local = synthetic() | dict(run=None, attempt=None)
        self.assertEqual(telemetry.replay(encode(local), SHA)["commit"], SHA)

    def test_promotion_requires_an_exact_live_attempt_and_matching_summary(self):
        step = dict(name=telemetry.STEP, conclusion="success",
                    started_at="1970-01-01T00:00:00Z", completed_at="1970-01-01T00:01:32Z")
        job = dict(name="matrix-build-test (ubuntu-latest)", conclusion="success", steps=[step])
        with tempfile.TemporaryDirectory() as path:
            folder = Path(path)

            def verify(**fields):
                raw = encode(synthetic() | fields)
                (folder / "telemetry.json").write_bytes(raw)
                (folder / "telemetry-replay.json").write_bytes(encode(telemetry.replay(raw, SHA)))
                return telemetry.verify_release(folder, SHA, 4312, 2, [job])

            self.assertEqual(verify()["evidence"], "listener-checkpoints")
            for fields in (dict(run=None, attempt=None), dict(run="4311"), dict(attempt="1"),
                           dict(startedMs=2000, completedMs=93000)):
                with self.subTest(fields=fields), self.assertRaises(ValueError):
                    verify(**fields)
            step["conclusion"] = "skipped"
            with self.assertRaisesRegex(ValueError, "Linux measurement"):
                verify()
            step["conclusion"] = "success"
            result = verify()
            result["medians"]["meter"]["throughput"] *= 2
            (folder / "telemetry-replay.json").write_bytes(encode(result))
            with self.assertRaisesRegex(ValueError, "archived replay"):
                telemetry.verify_release(folder, SHA, 4312, 2, [job])

    def test_ci_binds_linux_measurements_to_the_validation_run(self):
        root = Path(__file__).resolve().parents[2]
        for name in ("nightly", "release-gate"):
            workflow = (root / ".github/workflows" / (name + ".yml")).read_text(encoding="utf-8")
            matrix = workflow.split("\n  matrix-build-test:\n")[1].split("\n  aot-smoke:")[0]
            self.assertIn("- name: " + telemetry.STEP, matrix)
            self.assertIn("run: bash eng/perf/v5/telemetry/run.sh artifacts/telemetry", matrix)
            self.assertIn("name: telemetry-Linux-${{ github.run_id }}-${{ github.run_attempt }}", matrix)
            self.assertIn("path: artifacts/telemetry/*.json", matrix)
            self.assertNotIn("continue-on-error", matrix)
        self.assertIn('-n "telemetry-Linux-$id-$attempt" -D artifacts/telemetry', workflow)
        review = (root / "eng/release_promotion.py").read_text(encoding="utf-8")
        self.assertIn('"perf/v5/telemetry/replay.py"))["verify_release"]', review)
        self.assertIn('root / "telemetry", commit, env["VALIDATION_RUN"], attempts["validation"], validation_jobs', review)
