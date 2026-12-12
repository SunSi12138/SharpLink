"""Offline campaign accounting. Synthetic receipts only; no process under load."""
import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from argparse import Namespace
from copy import deepcopy
from pathlib import Path
from unittest.mock import patch

script = Path(__file__).resolve().parents[1] / "feature-campaign.py"
spec = importlib.util.spec_from_file_location("campaign", script)
campaign = importlib.util.module_from_spec(spec)
spec.loader.exec_module(campaign)
matrix = campaign.batches.matrix
CELL = "tcp-oneway-plain"


def settings():
    arms = {k: dict(commit=k.lower() * 40, dllSha256=campaign.digest(k.encode()),
                    bundleSha256=campaign.digest(("bundle" + k).encode())) for k in "AB"}
    host = dict(hostId="host1", bootId="boot1", os="linux", architecture="x64", cpu="fixture",
                sdk="11.0.100", runtimePatch="10.0.15", resourceConfigSha256="d" * 64)
    return dict(schemaVersion=1, profiles=[CELL], policySha256="f" * 64, aaPairs=1, pairedBlocks=1,
                machine=host, arms=arms)


class CampaignTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(tmp.cleanup)
        cls.root = Path(tmp.name)
        config = settings()
        source = cls.root / "spec.json"
        source.write_text(json.dumps(config))
        reply = subprocess.run([sys.executable, "-B", str(script), "plan", "--spec", str(source)],
                               check=True, capture_output=True)
        cls.locked = reply.stdout
        cls.digest = campaign.digest(reply.stdout)
        if cls.digest not in reply.stderr.decode():
            raise AssertionError("plan digest must describe the exact output bytes")
        lock = campaign.decode(cls.locked)
        cls.ledger = dict(lockSha256=cls.digest, runs=[])
        for i, pos in enumerate(lock["positions"]):
            directory = cls.root / str(i)
            cls.fake_batch(pos["arm"], directory, i, lock["cells"][CELL])
            cls.ledger["runs"].append(dict(position=pos, machine=config["machine"],
                                           artifact=config["arms"][pos["arm"]], directory=str(i),
                                           startNs=i * 100, endNs=i * 100 + 70))

    @staticmethod
    def fake_batch(arm, directory, index, plan):
        binary = directory.with_suffix(".txt")
        binary.write_bytes(arm.encode())
        entry, = plan["profiles"]
        session = f"00000000-0000-0000-0000-{index + 1:012d}"
        clock = dict(elapsedTicks=123, frequency=1000, cpuTicks=1010)
        report = dict(schemaVersion=1, featureProfile=CELL, mode="performance", shape=entry["shape"],
                      transport=entry["transport"], runtimeProfile="Balanced", clientIssuers=1,
                      configuration="Release", runtimePatch="10.0.15", jit=True, clientPid=1, serverPid=2,
                      physicalSession=session, serverPhysicalSession=session,
                      windows=[dict(id=i, kind=kind, localAccepted=n, remoteReceived=n, remoteCompleted=n,
                                    sameSessionDrained=True, client=clock, server=clock)
                               for i, (kind, n) in enumerate(entry["windows"])])

        def synthesize(*args, **kwargs):
            matrix.write_new(directory / entry["rawReport"], report)
            return Namespace(returncode=0)

        with patch.object(matrix, "BENCHMARK", binary), \
                patch.object(matrix.subprocess, "check_output", side_effect=[arm.lower() * 40, ""]), \
                patch.object(matrix.subprocess, "run", side_effect=synthesize), patch("builtins.print"):
            if matrix.run(Namespace(output=directory, dotnet="not-executed"), plan) != 0:
                raise AssertionError("synthetic batch failed")

    def check(self, ledger, lock=None):
        path = self.root / "ledger.json"
        path.write_text(json.dumps(ledger))
        return campaign.verify(lock or self.locked, self.digest, path)

    def test_plan_order_and_replay(self):
        self.assertEqual(["AA", "AB", "BA"], [
            "".join(r["position"]["arm"] for r in self.ledger["runs"][i:i + 2]) for i in (0, 2, 4)])
        lock = self.root / "lock.json"
        lock.write_bytes(self.locked)
        expected = self.check(self.ledger)
        reply = subprocess.run([sys.executable, "-B", str(script), "verify", "--plan", str(lock),
                                "--ledger", str(self.root / "ledger.json"), "--sha256", self.digest],
                               check=True, capture_output=True)
        self.assertEqual(expected, json.loads(reply.stdout))
        self.assertEqual("not-assessed", expected["performanceDecision"])
        self.assertEqual(6, len({r["rawSha256"] for r in expected["runs"]}))

    def test_invalid_settings_and_lock(self):
        for change in (dict(profiles=[CELL, CELL]), dict(profiles=["tcp-ack-plain"]),
                       dict(pairedBlocks=0), dict(aaPairs=False), dict(policySha256="")):
            with self.assertRaises(ValueError):
                campaign.plan({**settings(), **change})
        config = settings()
        arms = config["arms"]
        arms["B"] = dict(arms["A"], bundleSha256=arms["B"]["bundleSha256"])
        with self.assertRaisesRegex(ValueError, "distinct commit/DLL"):
            campaign.plan(config)
        with self.assertRaisesRegex(ValueError, "lock digest"):
            self.check(self.ledger, self.locked + b" ")
        with self.assertRaisesRegex(ValueError, "different lock"):
            self.check(dict(self.ledger, lockSha256="b" * 64))

    def test_incorrect_order_environment_artifacts_and_reuse(self):
        for change in (dict(directory="0"), dict(startNs=68), dict(endNs=100),
                       dict(position=dict(cell=CELL, arm="A", round=1, order=True)),
                       dict(artifact=settings()["arms"]["B"]),
                       dict(artifact=dict(settings()["arms"]["A"], bundleSha256="0" * 64)),
                       dict(machine=dict(settings()["machine"], bootId="boot2")),
                       dict(machine=dict(settings()["machine"], hostId="host2")),
                       dict(machine=dict(settings()["machine"], resourceConfigSha256="1" * 64))):
            ledger = deepcopy(self.ledger)
            ledger["runs"][1].update(change)
            with self.assertRaises(ValueError):
                self.check(ledger)
        rows = self.ledger["runs"]
        for wrong in (rows[:-1], rows + rows[:1], [rows[1], rows[0], *rows[2:]], [rows[0], *rows[:-1]]):
            with self.assertRaises(ValueError):
                self.check(dict(self.ledger, runs=wrong))

    def test_distinct_directory_with_copied_or_other_arm_receipt_is_rejected(self):
        for index, failure in ((0, "duplicate raw"), (3, "provenance")):
            ledger = deepcopy(self.ledger)
            alias = f"copy{index}"
            self.fake_batch(ledger["runs"][index]["position"]["arm"], self.root / alias,
                            index, campaign.decode(self.locked)["cells"][CELL])
            ledger["runs"][1]["directory"] = alias
            with self.assertRaisesRegex(ValueError, failure):
                self.check(ledger)
