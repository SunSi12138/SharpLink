"""Synthetic split evidence: never build or launch a benchmark."""

import importlib.util
import json
from argparse import Namespace
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import patch


script = Path(__file__).resolve().parents[1] / "verify-feature-batches.py"
spec = importlib.util.spec_from_file_location("batches", script)
batches = importlib.util.module_from_spec(spec)
spec.loader.exec_module(batches)
matrix = batches.matrix
collect = runpy.run_path(str(script.with_name("run-feature-allocations.py")))["collect"]
COMMIT = "a" * 40


class BatchEvidenceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        names = ["tcp-oneway-plain", "tcp-ack-plain"]
        self.expected = matrix.make_plan(Namespace(mode="allocation", feature_profile=names))
        self.batches = []
        for index, name in enumerate(names):
            directory = self.root / str(index)
            binary = self.root / f"synthetic-{index}.txt"
            binary.write_text(name)
            dll = matrix.hashlib.sha256(binary.read_bytes()).hexdigest()
            self.batches.append((directory, dll))
            plan = matrix.make_plan(Namespace(mode="allocation", feature_profile=[name]))
            entry, = plan["profiles"]
            report = dict(schemaVersion=1, featureProfile=name, mode="allocation", shape=entry["shape"],
                          transport=entry["transport"], runtimeProfile="Balanced", clientIssuers=1,
                          configuration="Release", runtimePatch="10.0.15", jit=True, clientPid=1, serverPid=2,
                          physicalSession="00000000-0000-0000-0000-000000000119", windows=[])
            report["serverPhysicalSession"] = report["physicalSession"]
            if index:
                report["ackWitness"] = "pending-until-handler-release"
            for i, (kind, count) in enumerate(entry["windows"]):
                side = dict(startAllocatedBytes=i * 1000, logicalAllocatedBytes=i * 1000 + count,
                            drainedAllocatedBytes=i * 1000 + count)
                row = dict(id=i, kind=kind, remoteReceived=count, remoteCompleted=count,
                           sameSessionDrained=True, client=side, server=side)
                row["clientAcknowledged" if index else "localAccepted"] = count
                report["windows"].append(row)

            def synthetic(*args, **kwargs):
                matrix.write_new(directory / entry["rawReport"], report)
                return Namespace(returncode=0)

            with patch.object(matrix, "BENCHMARK", binary), \
                    patch.object(matrix.subprocess, "check_output", side_effect=[COMMIT, ""]), \
                    patch.object(matrix.subprocess, "run", side_effect=synthetic), patch("builtins.print"):
                self.assertEqual(0, matrix.run(Namespace(output=directory, dotnet="not-executed"), plan))
        self.plans = [path / "plan.json" for path, _ in self.batches]

    def test_collect_all_supported_allocations_and_replay(self):
        manifest = json.loads(matrix.MANIFEST.read_bytes())
        plain, ack = [p["featureProfile"] for p in self.expected["profiles"]]
        names = [plain, "tcp-unary-idempotent-off-split", ack]
        manifest["profiles"] = {name: manifest["profiles"][name] for name in names}
        source = self.root / "manifest.json"
        source.write_text(json.dumps(manifest))
        output = self.root / "all"
        output.mkdir()
        originals = {plain: self.batches[0][0], ack: self.batches[1][0]}

        def synthetic(command, **kwargs):
            build = json.loads((output / "build.json").read_bytes())
            self.assertEqual({"checkoutCommit": COMMIT, "benchmarkDllSha256": self.batches[0][1]}, build)
            raw = Path(command[-1])
            name = raw.parent.name
            raw.write_bytes((originals[name] / name / raw.name).read_bytes())
            return Namespace(returncode=0)

        with patch.object(matrix, "MANIFEST", source), patch.object(matrix, "BENCHMARK", self.root / "synthetic-0.txt"), \
                patch.object(matrix.subprocess, "check_output", side_effect=[COMMIT, ""]), \
                patch.object(matrix.subprocess, "run", side_effect=synthetic), patch("builtins.print"):
            self.assertEqual(0, collect(vars(batches), COMMIT, output))
        catalog = json.loads((output / "catalog.json").read_bytes())
        self.assertEqual(["planned", "not-run", "planned"], [p["state"] for p in catalog["profiles"]])
        verified = json.loads((output / "verified.json").read_bytes())
        self.assertEqual([plain, ack], verified["profiles"])
        self.assertEqual("receipts-replayed", verified["verification"])

    def test_collect_rejects_empty_allocation_selection(self):
        manifest = json.loads(matrix.MANIFEST.read_bytes())
        name = "tcp-unary-idempotent-off-split"
        manifest["profiles"] = {name: manifest["profiles"][name]}
        source = self.root / "manifest.json"
        source.write_text(json.dumps(manifest))
        with patch.object(matrix, "MANIFEST", source), self.assertRaisesRegex(ValueError, "no supported"):
            collect(vars(batches), COMMIT, self.root)
        self.assertFalse((self.root / "batch").exists())

    def test_plans_are_a_frozen_partition(self):
        def check(paths):
            return batches.verify(self.expected, paths, None, None)
        self.assertEqual("plans-only", check(self.plans[::-1])["verification"])
        for paths in (self.plans[:1], self.plans + self.plans[:1]):
            with self.assertRaises(ValueError):
                check(paths)
        data = json.loads(self.plans[0].read_bytes())
        data["profiles"][0]["windows"][0][1] += 1
        self.plans[0].write_text(json.dumps(data))
        with self.assertRaises(ValueError):
            check(self.plans)

    def test_replay_requires_exact_sha_and_raw_evidence(self):
        def check():
            return batches.verify(self.expected, None, self.batches, COMMIT)
        self.assertEqual(2, len(check()["rawSha256"]))
        root, _ = self.batches[1]
        for name, change in (("summary.json", lambda r: r.update(checkoutDirty=True)),
                             ("summary.json", lambda r: r.update(checkoutCommit="b" * 40)),
                             ("summary.json", lambda r: r.update(benchmarkDllSha256="0" * 64)),
                             ("summary.json", lambda r: r.update(results=[])),
                             ("summary.json", lambda r: r["results"][0].update(state="not-run")),
                             ("tcp-ack-plain/receipt.json", lambda r: r.update(measurement={})),
                             ("tcp-ack-plain/raw.json", lambda r: r.update(clientPid=4))):
            path = root / name
            original = path.read_bytes()
            obj = json.loads(original)
            change(obj)
            path.write_text(json.dumps(obj))
            with self.assertRaises(ValueError):
                check()
            path.write_bytes(original)
        extra = root / "unexpected"
        extra.mkdir()
        (extra / "raw.json").write_text("{}")
        with self.assertRaisesRegex(ValueError, "extra artifacts"):
            check()
        (extra / "raw.json").unlink()
        raw = root / "tcp-ack-plain/raw.json"
        receipt = raw.with_name("receipt.json")
        data = json.loads(raw.read_bytes())
        data["windows"][2]["clientAcknowledged"] = 0
        raw.write_text(json.dumps(data))
        witness = json.loads(receipt.read_bytes())
        witness["rawSha256"] = matrix.hashlib.sha256(raw.read_bytes()).hexdigest()
        receipt.write_text(json.dumps(witness))
        with self.assertRaisesRegex(ValueError, "clientAcknowledged"):
            check()


if __name__ == "__main__":
    unittest.main()
