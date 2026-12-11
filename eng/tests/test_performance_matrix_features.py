import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from argparse import Namespace
from copy import deepcopy
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
RUNNER = ROOT / "eng/feature-matrix.py"
spec = importlib.util.spec_from_file_location("feature_matrix", RUNNER)
feature_matrix = importlib.util.module_from_spec(spec)
spec.loader.exec_module(feature_matrix)


class FeatureMatrixTests(unittest.TestCase):
    def invoke(self, *profiles, output):
        args = [sys.executable, str(RUNNER), "--mode", "performance", "--output", str(output),
                "--dotnet", "/must-not-start-in-plan-only"]
        for profile in profiles:
            args += ["--feature-profile", profile]
        return subprocess.run(args, cwd=ROOT, check=False, capture_output=True, text=True,
                              env={**os.environ, "SHARPLINK_MATRIX_PLAN_ONLY": "1"})

    def test_single_and_multiple_plan_do_not_create_outputs_or_cross_product(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "attempt"
            single = self.invoke("tcp-unary-meter", output=output)
            multi = self.invoke("tcp-unary-meter", "tcp-unary-plain", "tcp-named-stream-credit512", output=output)
            self.assertEqual((0, 0), (single.returncode, multi.returncode), multi.stderr)
            one, all_profiles = (json.loads(reply.stdout) for reply in (single, multi))
            self.assertEqual(one["manifestSha256"], all_profiles["manifestSha256"])
            self.assertEqual(set(one["configurationFamilies"]), {f"F{i:02}" for i in range(1, 11)})
            meter, plain, stream = all_profiles["profiles"]
            self.assertEqual([meter], one["profiles"])
            self.assertEqual(("on", "off"), (meter["meter"], plain["meter"]))
            self.assertEqual("Balanced", meter["performanceProfile"])
            self.assertEqual({"elapsedTicks": "raw.frequency", "latencyTicks": "raw.frequency",
                              "cpuTicks": 10_000_000}, meter["ticksPerSecond"])
            self.assertNotEqual(meter["rawReport"], plain["rawReport"])
            self.assertEqual("planned", stream["state"])
            self.assertEqual("tcp-loopback-two-process", stream["transport"])
            self.assertEqual([["timed-stream", 1024, 128]], stream["windows"])
            self.assertFalse(output.exists())

    def test_bad_selections_and_existing_attempt_are_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "attempt"
            for profiles in (("unknown",), ("tcp-unary-plain", "tcp-unary-plain")):
                self.assertEqual(2, self.invoke(*profiles, output=output).returncode)
            output.mkdir()
            sentinel = output / "summary.json"
            sentinel.write_text("first attempt", encoding="utf-8")
            result = subprocess.run([sys.executable, str(RUNNER), "--mode", "allocation",
                                     "--feature-profile", "tcp-unary-plain", "--output", str(output)],
                                    cwd=ROOT, capture_output=True, text=True,
                                    env={**os.environ, "SHARPLINK_MATRIX_PLAN_ONLY": "0"})
            self.assertEqual(2, result.returncode)
            self.assertEqual("first attempt", sentinel.read_text(encoding="utf-8"))

    def test_unimplemented_cell_is_recorded_without_being_passed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            manifest = json.loads(feature_matrix.MANIFEST.read_text(encoding="utf-8"))
            manifest["profiles"]["unavailable-test-profile"] = {"families": ["F04"], "reason": "not implemented"}
            substitute = root / "manifest.json"
            substitute.write_text(json.dumps(manifest), encoding="utf-8")
            args = Namespace(mode="allocation", feature_profile=["unavailable-test-profile"], output=root / "attempt")
            with patch.object(feature_matrix, "MANIFEST", substitute):
                self.assertEqual(1, feature_matrix.run(args, feature_matrix.make_plan(args)))
            summary = json.loads((args.output / "summary.json").read_text(encoding="utf-8"))
            self.assertEqual((0, 0, 1), (summary["passed"], summary["failed"], summary["notRun"]))
            self.assertEqual("not-run", summary["results"][0]["state"])

    @staticmethod
    def named_allocation_raw():
        plan = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=["tcp-named-stream-credit512"]))
        entry = plan["profiles"][0]
        physical = "00000000-0000-0000-0000-000000000214"
        rows = []
        for kind, count, flows in entry["windows"]:
            items = 2 * count * flows
            make_side = lambda n: {"completed": flows, "cpuTicks": 0, "startAllocatedBytes": 0,
                                  "logicalAllocatedBytes": 0, "drainedAllocatedBytes": n * items + flows * 16}
            rows.append(dict(kind=kind, itemsPerDirection=count, flows=flows, totalInputItems=items,
                             sameSessionDrained=True, client=make_side(3), server=make_side(7),
                             elapsedTicks=0, latencyTicks=None))
        report = dict(schemaVersion=1, featureProfile=entry["featureProfile"], mode="allocation",
                      transport=entry["transport"], shape=entry["shape"], runtimeProfile="Balanced",
                      concurrency=1, configuration="Release", runtimePatch="10.0.15", jit=True,
                      clientPid=12, serverPid=21, physicalSession=physical, serverPhysicalSession=physical,
                      frequency=1_000_000, windows=rows,
                      creditWitness=dict(creditBytes=512, clientWaiters=2, completedItemsPerDirection=256,
                                         directionCount=2, directions=[1, 2], sameSession=True, separateWindow=True))
        return entry, report

    def test_named_receipt_separates_fixed_cost_and_combined_directions(self):
        entry, report = self.named_allocation_raw()
        result = feature_matrix.validate_raw(entry, report)
        for item in result["rounds"]:
            self.assertEqual((16, 16), tuple(item[side]["fixedBytesPerFlow"] for side in ("client", "server")))
            self.assertEqual((3, 7), tuple(item[side]["steadyBytesPerCombinedInputItem"] for side in ("client", "server")))

    def test_named_rejects_fake_split_or_missing_physical_witness(self):
        entry, report = self.named_allocation_raw()
        for change in (lambda r: r.update(serverPid=r["clientPid"]),
                       lambda r: r.update(serverPhysicalSession="00000000-0000-0000-0000-000000000313"),
                       lambda r: r["creditWitness"].update(clientWaiters=1),
                       lambda r: r["windows"][2].update(totalInputItems=16 * 128),
                       lambda r: r["windows"][3].update(sameSessionDrained=False),
                       lambda r: r["windows"][3]["server"].update(completed=0),
                       lambda r: r["windows"][3]["server"].update(startAllocatedBytes=1_000_000),
                       lambda r: r["windows"].append(r["windows"][2])):
            candidate = deepcopy(report)
            change(candidate)
            with self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, candidate)

    def test_raw_schema_and_physical_session_are_required(self):
        for mode, version in (("allocation", 2), ("performance", 1)):
            entry = {"mode": mode, "featureProfile": "tcp-unary-plain"}
            for bad_version in (None, str(version), float(version), True, 3 - version):
                with self.subTest(mode=mode, schema=bad_version):
                    with self.assertRaisesRegex(ValueError, "schema version"):
                        feature_matrix.validate_raw(entry, {"schemaVersion": bad_version})
            for bad_session in (None, "", "missing", "00000000-0000-0000-0000-000000000000"):
                with self.subTest(mode=mode, session=bad_session):
                    with self.assertRaisesRegex(ValueError, "physicalSession"):
                        feature_matrix.validate_raw(entry, {"schemaVersion": version, "physicalSession": bad_session})

    def test_witness_is_not_inferred_from_configuration(self):
        counts = {"started": 4, "completed": 4, "activeAdded": 4, "activeRemoved": 4, "duration": 4}
        receipt = {"attempts": 4, "unexpected": 0, "client": counts, "server": dict(counts)}
        feature_matrix.validate_meter(receipt, 4)
        receipt["server"]["duration"] = 0
        with self.assertRaisesRegex(ValueError, "server Meter"):
            feature_matrix.validate_meter(receipt, 4)
        with self.assertRaisesRegex(ValueError, "unexpected Meter"):
            feature_matrix.validate_meter(receipt, 0)


if __name__ == "__main__":
    unittest.main()
