"""Synthetic allocation receipts only. No builds, workloads or platform overrides."""

import io
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stdout, redirect_stderr
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
from uuid import uuid4

import run
import summarize as report

NAME = "tcp-unary-plain"
MANIFEST = report.digest(report.matrix.MANIFEST)


def fixture(target, arm, name, rate):
    target.mkdir()
    plan = report.feature_plan(name, MANIFEST)
    report.matrix.write_new(target / "plan.json", plan)
    entry = plan["profiles"][0]
    meter = dict.fromkeys(("started", "completed", "activeAdded", "activeRemoved", "duration"), 0)
    samples = [dict(kind=kind, requested=n, completed=n, valid=True, meterValid=True, startAllocatedBytes=1000,
                    logicalAllocatedBytes=1000, drainedAllocatedBytes=1000 + n * (rate if kind == "rpc" else 80),
                    meterReceipt=dict(unexpected=0, attempts=0, client=meter, server=meter))
               for _ in range(2) for n in (128, 512) for kind in ("harness", "rpc", "injected-tail")]
    (target / name).mkdir()
    raw = target / name / "raw.json"
    report.matrix.write_new(raw, dict(schemaVersion=2, physicalSession=str(uuid4()), shape=entry["shape"],
                                      transport=entry["transport"], runtimeProfile="Balanced", meterMode="off",
                                      concurrency=1, configuration="Release", runtimePatch="10.0.1", jit=True,
                                      meterInstrumentCount=1, receipt="PASS", error=None, traceOnly=False,
                                      profile="sync-untimed", samples=samples))
    report.matrix.write_new(target / name / "receipt.json", dict(schemaVersion=1, configuration=entry,
                            state="passed", manifestSha256=MANIFEST, rawSha256=report.digest(raw)))
    result = dict(featureProfile=name, state="passed", rawReport=entry["rawReport"], receipt=f"{name}/receipt.json")
    report.matrix.write_new(target / "summary.json", dict(schemaVersion=1, qualification="smoke-only",
                            performanceDecision="not-assessed", mode="allocation", manifestSha256=MANIFEST,
                            benchmarkDllSha256=arm["dllSha256"], checkoutCommit=arm["commit"], checkoutDirty=False,
                            selected=1, passed=1, failed=0, notRun=0, results=[result]))


class AllocationTests(unittest.TestCase):
    def test_selection(self):
        linux = report.selection("linux", None, ["AB"])
        windows = report.selection("win32", None, ["BA"])
        self.assertEqual((len(linux["features"]), len(windows["features"])), (48, 46))
        self.assertEqual(set(linux["features"]) - set(windows["features"]), {"uds-unary-plain", "uds-unary-meter"})
        self.assertEqual(len(report.selection("linux", windows["unsupported"], ["AB"])["unselected"]), 46)
        for invalid in (windows["unsupported"], windows["timingOnly"], [NAME, NAME], ["missing"]):
            with self.assertRaises(ValueError):
                report.selection("win32", invalid, ["AB"])

    def test_metrics(self):
        def metric(m, adapter="test"):
            return report.metrics({"adapter": adapter}, {}, m)

        row = dict(fixedBytesPerFlow=10, controlBytes=40, steadyBytesPerInputItem=-1.5, steadyBytesPerOutputItem=3)
        values = metric(dict(rounds=[dict(client=row, server=row)]))
        self.assertEqual(values["sum.steadyBytesPerInputItem"], -3)
        self.assertEqual(values["sum.steadyBytesPerOutputItem"], 6)
        self.assertNotIn("sum.controlBytes", values)
        sides = dict(client=10, server=20)
        self.assertEqual(metric(dict(bytesPerTerminal=sides))["sum.bytesPerTerminal"], 30)
        self.assertEqual(metric(dict(bytesPerOperation=sides, denominator="rpc"))["server.bytesPerLogicalRpc"], 20)
        role = dict(drainedBytesPerRpc=4)
        windows = [dict(kind="control"), dict(kind="rpc", calls=128, client=role, server=role)]
        self.assertEqual(metric(dict(windows=windows), "oneway")["sum.drainedBytesPerRpc@128"], 8)
        windows = [dict(requestedIterations=16, bytesPerRejection=2),
                   dict(requested=512, bytesPerTerminal=8, bytesPerAttempt=4),
                   dict(count=64, bytesPerHostCall=5)]
        self.assertEqual(metric(dict(windows=windows)), {"bytesPerRejection@16": 2, "bytesPerTerminal@512": 8,
                                                       "bytesPerAttempt@512": 4, "bytesPerHostCall@64": 5})

    def test_wrong_sha_or_dirty_checkout(self):
        path = Path(__file__).resolve().parent
        for sha, dirty in (("b" * 40, ""), ("a" * 40, "?? file")):
            with patch.object(subprocess, "check_output", side_effect=[str(path), sha, dirty]):
                with self.assertRaises(ValueError):
                    run.check_source(path, "a" * 40)

    def test_build_output_and_sdk_must_match_the_matrix(self):
        with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as tmp:
            root = Path(tmp).resolve()
            sources = (root / "A", root / "B")
            for source in sources:
                (source / "eng/perf").mkdir(parents=True)
                (source / "eng/perf/feature-profiles.json").write_bytes(report.matrix.MANIFEST.read_bytes())
                (source / "eng/feature-matrix.py").touch()
                (source / "SharpLink.Benchmarks.dll").write_bytes(b"stale")
            args = SimpleNamespace(baseline=(sources[0], "a" * 40), candidate=(sources[1], "b" * 40),
                                   output=root / "report", dotnet=sys.executable, physical16=False,
                                   resume=False, no_restore=True)
            schedule = report.selection(sys.platform, [NAME], ["AB"])
            sdk, redirect = "11.0.100", True

            def build(command, cwd, **kwargs):
                self.assertIn("-t:Rebuild", command)
                self.assertIn("-getProperty:TargetPath,NETCoreSdkVersion", command)
                self.assertIn("--no-restore", command)
                option = "-getResultOutputFile:"
                result, = [Path(v[len(option):]) for v in command if v.startswith(option)]
                target = cwd / ("redirected.dll" if redirect else "SharpLink.Benchmarks.dll")
                target.write_bytes(b"new")
                report.matrix.write_new(result, {"Properties": {"TargetPath": str(target), "NETCoreSdkVersion": sdk}})

            layout = {"build_dir": lambda path, project: path}
            with patch.object(run, "check_source"), patch.object(run.runpy, "run_path", return_value=layout), \
                    patch.object(subprocess, "check_output", return_value="11.0.100"), \
                    patch.object(subprocess, "run", side_effect=build) as builds:
                with self.assertRaisesRegex(ValueError, "TargetPath"):
                    run.prepare(args, schedule)
                self.assertFalse((args.output / "campaign.json").exists())
                redirect, sdk, args.output = False, "11.0.101", root / "wrong-sdk"
                with self.assertRaisesRegex(ValueError, "SDK"):
                    run.prepare(args, schedule)
                sdk, args.output = "11.0.100", root / "valid"
                _, config = run.prepare(args, schedule)
                self.assertEqual(config["arms"]["A"]["targetPath"], str(sources[0] / "SharpLink.Benchmarks.dll"))
                args.resume = True
                builds.reset_mock()
                self.assertEqual(run.prepare(args, schedule)[1], config)
                builds.assert_not_called()

    def test_pair_retry_and_replay(self):
        with tempfile.TemporaryDirectory(dir=Path(__file__).parent) as tmp:
            root = Path(tmp).resolve()
            arms = {k: dict(commit=k.lower() * 40, dllSha256=k.lower() * 64, path=str(root)) for k in "AB"}
            config = dict(schemaVersion=1, arms=arms, manifestSha256=MANIFEST,
                          schedule=report.selection(sys.platform, [NAME], ["AB", "BA"]),
                          machine=dict(platform=sys.platform, host="fixture", affinity=None, dotnet="fixture"))
            report.matrix.write_new(root / "campaign.json", config)
            pending = report.summarize([root])
            self.assertEqual([r["state"] for r in pending["missingPairs"]], ["not-run", "not-run"])
            (root / "01-02/0001").mkdir(parents=True)
            self.assertEqual(report.summarize([root])["missingPairs"][1]["state"], "interrupted")
            visits = []

            def fake(command, **kwargs):
                target = Path(command[-1])
                key = target.name
                visits.append(key)
                if len(visits) == 1:
                    raise subprocess.CalledProcessError(1, command)
                fixture(target, arms[key], NAME, 12 if key == "A" else 9)

            with patch.object(subprocess, "run", side_effect=fake), redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
                self.assertEqual(run.run(root, config), 1)
                partial = report.summarize([root])
                self.assertEqual(partial["complete"], 0)
                self.assertEqual(len(partial["missingPairs"]), 1)
                self.assertEqual(partial["missingPairs"][0]["state"], "failed")
                self.assertEqual(run.run(root, config), 0)
                self.assertEqual(run.run(root, config), 0)
                self.assertEqual("".join(visits), "ABBAAB")
                out = root / "report"
                with patch.object(sys, "argv", ["summarize.py", str(root), "--output", str(out)]):
                    self.assertEqual(report.main(), 0)
            self.assertTrue((root / "01-01/0001/pair.json").exists())
            summary = report.read(out / "summary.json")
            self.assertEqual(summary["complete"], 1)
            self.assertEqual([r["percent"] for r in summary["comparisons"]], [-25.0, -25.0])
            self.assertIn("bytesPerLogicalRpc@512", (out / "comparison.csv").read_text())
            with self.assertRaisesRegex(ValueError, "overlap"):
                report.summarize([root, root])
            receipt = root / "01-01/0002/A" / NAME / "receipt.json"
            receipt.write_bytes(receipt.read_bytes() + b" ")
            with self.assertRaisesRegex(ValueError, "hash mismatch"):
                report.summarize([root])


if __name__ == "__main__":
    unittest.main()
