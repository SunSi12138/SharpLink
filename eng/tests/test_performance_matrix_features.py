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

    def test_oneway_split_allocation_witness_and_negative_controls(self):
        profiles = ["tcp-unary-plain", "tcp-oneway-plain"]
        unary, entry = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=profiles))["profiles"]
        self.assertEqual(profiles, [unary["featureProfile"], entry["featureProfile"]])
        self.assertNotEqual(unary["rawReport"], entry["rawReport"])
        timed = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=profiles))["profiles"]
        self.assertEqual(["planned", "planned"], [item["state"] for item in timed])
        session = "00000000-0000-0000-0000-000000000119"
        report = dict(schemaVersion=1, featureProfile=profiles[1], mode="allocation",
                      transport="tcp-loopback-two-process", shape="generated-oneway-int32-int32",
                      runtimeProfile="Balanced", clientIssuers=1, configuration="Release",
                      runtimePatch="10.0.15", jit=True, clientPid=1, serverPid=2,
                      physicalSession=session, serverPhysicalSession=session, windows=[])
        for i, (kind, n) in enumerate(entry["windows"]):
            start = i * 10000
            def side(rate):
                return dict(startAllocatedBytes=start, logicalAllocatedBytes=start + n * rate,
                            drainedAllocatedBytes=start + n * rate + 1)
            report["windows"].append(dict(id=i, kind=kind, localAccepted=n, remoteReceived=n, remoteCompleted=n,
                                          sameSessionDrained=True, client=side(2), server=side(5)))
        result = feature_matrix.validate_raw(entry, report)["windows"]
        self.assertEqual(6, len(result))
        self.assertNotIn("drainedBytesPerRpc", result[0]["client"])
        self.assertEqual(2, result[1]["client"]["logicalBytesPerRpc"])
        self.assertEqual(5 + 1 / 128, result[1]["server"]["drainedBytesPerRpc"])
        for parent, key, value in (((), "serverPid", 1), ((), "serverPhysicalSession", "other"),
                                   ((), "windows", report["windows"][:-1]),
                                   (("windows", 2), "id", 1), (("windows", 2), "kind", "control"),
                                   (("windows", 2), "localAccepted", 127), (("windows", 2), "remoteReceived", 129),
                                   (("windows", 2), "remoteCompleted", 127), (("windows", 2), "sameSessionDrained", False),
                                   (("windows", 2, "server"), "startAllocatedBytes", 0),
                                   (("windows", 2, "client"), "drainedAllocatedBytes", 0)):
            bad = deepcopy(report)
            target = bad
            for part in parent:
                target = target[part]
            target[key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, bad)

    def test_ack_requires_response_instead_of_local_acceptance(self):
        profiles = ["tcp-ack-plain", "tcp-input-stream-credit512"]
        plan = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=profiles))
        entry, stream = plan["profiles"]
        self.assertNotEqual(entry["rawReport"], stream["rawReport"])
        timed = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=profiles))
        self.assertEqual(["not-run", "not-run"], [p["state"] for p in timed["profiles"]])
        session = "00000000-0000-0000-0000-000000000119"
        report = dict(schemaVersion=1, featureProfile=profiles[0], mode="allocation",
                      ackWitness="pending-until-handler-release",
                      transport="tcp-loopback-two-process", shape="generated-ack-int32-int32",
                      runtimeProfile="Balanced", clientIssuers=1, configuration="Release",
                      runtimePatch="10.0.15", jit=True, clientPid=1, serverPid=2,
                      physicalSession=session, serverPhysicalSession=session, windows=[])
        for i, (kind, n) in enumerate(entry["windows"]):
            side = dict(startAllocatedBytes=i * 1000, logicalAllocatedBytes=i * 1000 + n,
                        drainedAllocatedBytes=i * 1000 + n)
            report["windows"].append(dict(id=i, kind=kind, clientAcknowledged=n, remoteReceived=n,
                                          remoteCompleted=n, sameSessionDrained=True, client=side, server=side))
        self.assertEqual(6, len(feature_matrix.validate_raw(entry, report)["windows"]))
        for change in (lambda r: r.update(ackWitness=None),
                       lambda r: r["windows"][2].update(clientAcknowledged=127),
                       lambda r: r["windows"][2].update(localAccepted=128),
                       lambda r: r["windows"][2].update(remoteCompleted=127),
                       lambda r: r["windows"][2].update(sameSessionDrained=False)):
            bad = deepcopy(report)
            change(bad)
            with self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, bad)

    def test_oneway_timing_has_independent_rates_and_clocks(self):
        profiles = ["tcp-unary-plain", "tcp-oneway-plain"]
        unary, cell = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=profiles))["profiles"]
        self.assertNotEqual(unary["rawReport"], cell["rawReport"])
        self.assertEqual([["warmup", 4096], ["rpc", 32768]], cell["windows"])
        session = "00000000-0000-0000-0000-000000000119"
        report = dict(schemaVersion=1, featureProfile=profiles[1], mode="performance",
                      transport=cell["transport"], shape=cell["shape"], runtimeProfile="Balanced",
                      clientIssuers=1, configuration="Release", runtimePatch="10.0.15", jit=True,
                      clientPid=1, serverPid=2, physicalSession=session, serverPhysicalSession=session, windows=[])
        for i, (kind, n) in enumerate(cell["windows"]):
            report["windows"].append(dict(id=i, kind=kind, localAccepted=n, remoteReceived=n, remoteCompleted=n,
                                          sameSessionDrained=True,
                                          client=dict(elapsedTicks=100, frequency=200, cpuTicks=n * 20),
                                          server=dict(elapsedTicks=500, frequency=100, cpuTicks=0)))
        result = feature_matrix.validate_raw(cell, report)
        self.assertEqual("not-measured", result["latency"])
        row, = result["windows"]
        self.assertEqual(65536, row["client"]["localAcceptedPerSecond"])
        self.assertEqual(32768 / 5, row["server"]["remoteCompletedPerSecond"])
        self.assertEqual(2, row["client"]["cpuMicrosecondsPerRpc"])
        self.assertFalse(row["server"]["cpuTicksObserved"])
        for role, key, value in (("client", "frequency", 0), ("server", "elapsedTicks", False),
                                 ("client", "cpuTicks", -1), ("server", "logicalAllocatedBytes", 0),
                                 (None, "remoteCompleted", 32767), (None, "sameSessionDrained", False)):
            bad = deepcopy(report)
            timed = bad["windows"][1]
            (timed[role] if role else timed)[key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                feature_matrix.validate_raw(cell, bad)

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

    def test_directional_flow_accounting_and_negative_controls(self):
        names = ["tcp-output-stream-credit512", "tcp-duplex-stream-credit512", "tcp-oneway-stream-credit512"]
        cells = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))["profiles"]
        self.assertEqual(names, [cell["featureProfile"] for cell in cells])
        timed = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=names))["profiles"]
        self.assertTrue(all(cell["state"] == "not-run" for cell in timed))
        for entry, directions in zip(cells, ([0], [1, 0], [1])):
            _, raw = self.named_allocation_raw()
            raw.update(featureProfile=entry["featureProfile"], shape=entry["shape"], windows=[],
                       creditWitness=deepcopy(entry["witness"]))
            self.assertEqual(directions, raw["creditWitness"]["directions"])
            self.assertEqual(directions == [1, 0], raw["creditWitness"]["simultaneousSameRequest"])
            self.assertEqual(directions == [1], raw["creditWitness"]["localReturnBeforeHandlerCompletion"])
            raw["creditWitness"]["clientWaiterKind"] = {(0,): "", (1, 0): "SizedCreditWaiter",
                                                         (1,): "CreditWaiter"}[tuple(directions)]
            for i, (kind, up, down, count) in enumerate(entry["windows"]):
                start = i * 1_000_000

                def side(fixed, sent, received):
                    end = start + count * (fixed + sent * up + received * down)
                    return dict(startAllocatedBytes=start, logicalAllocatedBytes=end, drainedAllocatedBytes=end,
                                cpuTicks=0, completed=count)

                raw["windows"].append(dict(kind=kind, flows=count, inputItemsPerFlow=up, outputItemsPerFlow=down,
                                           totalInputItems=count * up, totalOutputItems=count * down,
                                           localAccepted=count if directions == [1] else None,
                                           remoteInputConsumed=count if 1 in directions else None,
                                           remoteCompleted=count, sameSessionDrained=True,
                                           client=side(16, 2, 3), server=side(32, 5, 7)))
            result = feature_matrix.validate_raw(entry, raw)
            self.assertEqual(2, len(result["rounds"]))
            for pair in result["rounds"]:
                for role, fixed, up, down in (("client", 16, 2, 3), ("server", 32, 5, 7)):
                    expected = dict(controlBytes=0, fixedBytesPerFlow=fixed)
                    if 1 in directions:
                        expected["steadyBytesPerInputItem"] = up
                    if 0 in directions:
                        expected["steadyBytesPerOutputItem"] = down
                    self.assertEqual(expected, pair[role])
            for fail in (lambda r: r["creditWitness"].update(directions=[1, 2]),
                         lambda r: r["creditWitness"].update(clientWaiterKind="unrelated"),
                         lambda r: r["creditWitness"].update(simultaneousSameRequest=directions != [1, 0]),
                         lambda r: r["creditWitness"].update(localReturnBeforeHandlerCompletion=directions != [1]),
                         lambda r: r["windows"][2].update(totalInputItems=123),
                         lambda r: r["windows"][2].update(totalOutputItems=123),
                         lambda r: r["windows"][2].update(remoteCompleted=15),
                         lambda r: r["windows"][2].update(remoteInputConsumed=15),
                         lambda r: r["windows"][2].update(localAccepted=15),
                         lambda r: r["windows"][2].update(sameSessionDrained=False),
                         lambda r: r["windows"][2]["client"].update(cpuTicks=1),
                         lambda r: r["windows"].reverse()):
                bad = deepcopy(raw)
                fail(bad)
                with self.subTest(profile=entry["featureProfile"]), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, bad)

    def test_single_input_has_one_waiter_and_one_item_denominator(self):
        name = "tcp-input-stream-credit512"
        entry, = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=[name]))["profiles"]
        _, report = self.named_allocation_raw()
        report.update(featureProfile=name, shape="generated-single-input-fixed4")
        report["creditWitness"].update(clientWaiters=1, directionCount=1, directions=[1])
        for row in report["windows"]:
            row["totalInputItems"] //= 2
        result = feature_matrix.validate_raw(entry, report)
        self.assertEqual("single-input-items", result["itemDenominator"])
        for item in result["rounds"]:
            self.assertEqual((16, 16), tuple(item[side]["fixedBytesPerFlow"] for side in ("client", "server")))
            self.assertEqual((6, 14), tuple(item[side]["steadyBytesPerInputItem"] for side in ("client", "server")))
        for change in (lambda r: r["creditWitness"].update(directions=[2]),
                       lambda r: r["creditWitness"].update(clientWaiters=True),
                       lambda r: r["creditWitness"].update(clientWaiters=0),
                       lambda r: r["creditWitness"].update(creditBytes=1024),
                       lambda r: r["windows"][2].update(totalInputItems=16 * 128 * 2),
                       lambda r: r["windows"][2].update(sameSessionDrained=False),
                       lambda r: r["windows"][6]["server"].update(completed=15)):
            bad = deepcopy(report)
            change(bad)
            with self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, bad)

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

    def test_unary_control_profiles_are_individual_exact_cells(self):
        with tempfile.TemporaryDirectory() as td:
            out = Path(td) / "attempt"
            names = ("tcp-unary-plain", "tcp-unary-typed-deadline", "tcp-named-stream-credit512",
                     "tcp-unary-retry-first", "tcp-unary-typed", "tcp-unary-retry-once")
            run = self.invoke(*names, output=out)
            self.assertEqual(0, run.returncode, run.stderr)
            profiles = json.loads(run.stdout)["profiles"]
            self.assertEqual(list(names), [x["featureProfile"] for x in profiles])
            self.assertEqual([1, 2, 1, 2], [x["witness"]["canaryAttempts"] for x in profiles
                                          if x["adapter"] == "unary-controls"])
            self.assertFalse(out.exists())

    @staticmethod
    def unary_feature_raw(case, mode="allocation"):
        plan = feature_matrix.make_plan(Namespace(mode=mode, feature_profile=[f"tcp-unary-{case}"]))
        entry = plan["profiles"][0]
        retry = case.startswith("retry-")
        measured = []
        for kind, count in entry["windows"]:
            completed = count if kind == "rpc" else 0
            unavailable = completed if case == "retry-once" else 0
            measured.append(dict(kind=kind, requested=count, logicalCompleted=completed, unavailable=unavailable,
                                 attempts=completed + unavailable, sameSessionDrained=True,
                                 startAllocatedBytes=0, logicalAllocatedBytes=0,
                                 drainedAllocatedBytes=completed if mode == "allocation" else 0,
                                 elapsedTicks=0 if mode == "allocation" else 1_000_000,
                                 cpuTicks=0 if mode == "allocation" else 1_000,
                                 latencyTicks=None if mode == "allocation" else [5] * completed))
        deadline = 49_000_000 if case == "typed-deadline" else None
        activation = dict(attempts=2 if retry else 1, unavailable=1 if retry else 0,
                          clientTypedHits=0 if retry else 1, serverTypedHits=0 if retry else 1,
                          clientCanaryDeadlineTicks=deadline, serverCanaryDeadlineTicks=deadline, sameSessionDrained=True)
        return entry, dict(schemaVersion=1, featureProfile=entry["featureProfile"], mode=mode,
                           transport=entry["transport"], shape=entry["shape"], runtimeProfile="Balanced",
                           concurrency=1, accounting=entry["accounting"], configuration="Release", jit=True,
                           runtimePatch="10.0.15", invocation="idempotent-retry" if retry else "typed-response",
                           physicalSession="00000000-0000-0000-0000-000000000214",
                           frequency=1_000_000, activation=activation, samples=measured)

    def test_matched_unary_allocation_rejects_unwitnessed_features(self):
        cases = ("idempotent-off", "idempotent-deadline", "idempotent-retry-deadline-typed-meter")
        names = [f"tcp-unary-{case}" for case in cases]
        entries = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))["profiles"]
        self.assertEqual(names, [e["featureProfile"] for e in entries])
        self.assertEqual([[], ["F05"], ["F05", "F09", "F10"]], [e["families"] for e in entries])
        self.assertEqual(3, len({e["rawReport"] for e in entries}))
        timed = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=names))
        self.assertTrue(all(e["state"] == "planned" for e in timed["profiles"]))
        for i, entry in enumerate(entries):
            single, raw = self.unary_feature_raw(cases[i])
            self.assertEqual(entry, single)
            raw["invocation"] = "idempotent-int32"
            raw["activation"].update(clientTypedHits=int(i == 2), serverTypedHits=int(i == 2))
            if i == 1:
                raw["activation"]["heldHandlerResult"] = "DeadlineExceeded"
            if i == 2:
                raw["activation"].update(attempts=2, unavailable=1, clientCanaryDeadlineTicks=45000000,
                                         serverCanaryDeadlineTicks=44000000)
            for row in raw["samples"]:
                n = row["logicalCompleted"] if i == 2 else 0
                side = dict(started=n, completed=n, activeAdded=n, activeRemoved=n, duration=n)
                row["meterReceipt"] = dict(client=side.copy(), server=side.copy(), attempts=n, unexpected=0)
                if i == 2:
                    row["retryOutcome"] = dict(logicalTerminals=n, failedUnavailable=0, verifiedKeys=n,
                                               clientTypedHits=n, serverTypedHits=n)
            self.assertEqual(8, len(feature_matrix.validate_raw(entry, raw)["windows"]))
            for invalidate in (
                lambda r: r.update(invocation="typed-response"),
                lambda r: r["activation"].update(heldHandlerResult=None if i == 1 else "DeadlineExceeded"),
                lambda r: r["activation"].update(clientTypedHits=int(i != 2)),
                lambda r: r["activation"].update(serverCanaryDeadlineTicks=None if i == 2 else 1000),
                lambda r: r["activation"].update(attempts=1 if i == 2 else 2),
                lambda r: r["samples"][1]["meterReceipt"]["server"].update(duration=1),
                lambda r: r["samples"][0]["meterReceipt"]["client"].update(started=1),
                lambda r: r["samples"][1].update(unavailable=1, attempts=129),
                lambda r: r["samples"][1].update(sameSessionDrained=False),
                lambda r: r["samples"][1].update(cpuTicks=1),
            ):
                bad = deepcopy(raw)
                invalidate(bad)
                with self.subTest(case=cases[i]), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, bad)

    def test_combined_retry_receipts_separate_attempts_terminals_and_response_hooks(self):
        names = [f"tcp-unary-{case}" for case in feature_matrix.RETRY_OUTCOMES]
        batch = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))["profiles"]
        self.assertEqual(names, [p["featureProfile"] for p in batch])
        self.assertEqual(3, len({p["rawReport"] for p in batch}))
        timing = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=names))
        self.assertEqual(["planned", "planned", "not-run"], [p["state"] for p in timing["profiles"]])
        for index, plan in enumerate(batch):
            entry, raw = self.unary_feature_raw(plan["case"])
            self.assertEqual(entry, plan)
            raw["invocation"] = "idempotent-int32"
            raw["activation"].update(attempts=2, unavailable=1, clientCanaryDeadlineTicks=49000000,
                                     serverCanaryDeadlineTicks=48000000)
            for row in raw["samples"]:
                logical = row["logicalCompleted"]
                attempts = logical if index == 0 else logical * 2
                success = logical if index != 2 else 0
                meter = dict(attempts=attempts, retries=attempts - logical, unexpected=0)
                for role, n in (("client", logical), ("server", attempts)):
                    meter[role] = dict(started=n, activeAdded=n, activeRemoved=n, completed=success,
                                       duration=success, failedUnavailable=n - success, unavailableDuration=n - success)
                row.update(attempts=attempts, unavailable=attempts - success, logicalCompleted=success,
                           drainedAllocatedBytes=logical * 10, meterReceipt=meter,
                           retryOutcome=dict(logicalTerminals=logical, failedUnavailable=logical - success,
                                             verifiedKeys=logical, clientTypedHits=success, serverTypedHits=success))
            result = feature_matrix.validate_raw(entry, raw)["windows"][1]
            self.assertEqual(10, result["bytesPerTerminal"])
            self.assertEqual(10 if index == 0 else 5, result["bytesPerAttempt"])
            self.assertEqual(index != 2, "bytesPerLogicalRpc" in result)
            for corrupt in (
                lambda row: row.update(attempts=0),
                lambda row: row.update(logicalCompleted=1),
                lambda row: row.update(unavailable=1),
                lambda row: row.update(sameSessionDrained=False),
                lambda row: row["retryOutcome"].update(verifiedKeys=127),
                lambda row: row["retryOutcome"].update(failedUnavailable=1),
                lambda row: row["retryOutcome"].update(clientTypedHits=1),
                lambda row: row["retryOutcome"].update(serverTypedHits=1),
                lambda row: row["meterReceipt"].update(retries=1),
                lambda row: row["meterReceipt"]["client"].update(failedUnavailable=1),
                lambda row: row["meterReceipt"]["server"].update(unavailableDuration=1),
                lambda row: row["meterReceipt"]["server"].update(completed=1),
            ):
                bad = deepcopy(raw)
                corrupt(bad["samples"][1])
                with self.subTest(case=plan["case"]), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, bad)

    def test_recovered_activity_controls_require_sampling_span_outcomes_and_local_links(self):
        case = feature_matrix.COMBINED + "-recovered"
        for decision in ("none", "propagation", "all-data"):
            name = f"tcp-unary-{case}-activity-{decision}"
            for mode in ("allocation", "performance"):
                old, report = self.unary_feature_raw(case, mode)
                entry, = feature_matrix.make_plan(Namespace(mode=mode, feature_profile=[name]))["profiles"]
                self.assertEqual(entry["windows"], old["windows"])
                report.update(featureProfile=name, invocation="idempotent-int32")
                report["activation"].update(attempts=2, unavailable=1, clientCanaryDeadlineTicks=49000000,
                                            serverCanaryDeadlineTicks=48000000)
                for row in report["samples"]:
                    n = row["logicalCompleted"]
                    meter = dict(attempts=2 * n, retries=n, unexpected=0)
                    for side, failed in (("client", 0), ("server", n)):
                        meter[side] = dict(started=n + failed, activeAdded=n + failed, activeRemoved=n + failed,
                                           completed=n, duration=n, failedUnavailable=failed, unavailableDuration=failed)
                    activity = dict(mode=decision, invalid=0)
                    for role in ("client", "attempt", "server"):
                        sampled = n if role == "client" else 2 * n
                        active = 0 if decision == "none" else sampled
                        activity[role] = dict(sampled=sampled, started=active, stopped=active,
                                              errors=active // 2 if role != "client" else 0,
                                              identityTags=active if decision == "all-data" else 0,
                                              linkedAttempts=active if role == "attempt" else 0)
                    row.update(attempts=2 * n, unavailable=n, meterReceipt=meter, activityReceipt=activity,
                               retryOutcome=dict(logicalTerminals=n, verifiedKeys=n, failedUnavailable=0,
                                                 clientTypedHits=n, serverTypedHits=n))
                feature_matrix.validate_raw(entry, report)
                for corrupt in (lambda r: r.pop("activityReceipt"),
                                lambda r: r["activityReceipt"].update(invalid=False),
                                lambda r: r["activityReceipt"].update(mode="wrong"),
                                lambda r: r["activityReceipt"]["server"].update(started=1),
                                lambda r: r["activityReceipt"]["client"].update(sampled=0),
                                lambda r: r["activityReceipt"]["server"].update(identityTags=1),
                                lambda r: r["activityReceipt"]["attempt"].update(linkedAttempts=1),
                                lambda r: r["activityReceipt"]["attempt"].update(errors=1),
                                lambda r: r["activityReceipt"]["server"].update(stopped=1),
                                lambda r: r["meterReceipt"].update(attempts=0)):
                    bad = deepcopy(report)
                    corrupt(bad["samples"][-1])
                    with self.subTest(mode=mode, decision=decision), self.assertRaises(ValueError):
                        feature_matrix.validate_raw(entry, bad)
                report["featureProfile"] = old["featureProfile"]
                with self.assertRaises(ValueError):
                    feature_matrix.validate_raw(old, report)

    def test_matched_timing_requires_window_attempts_and_transforms(self):
        for case in ("idempotent-off", "idempotent-deadline", *feature_matrix.RETRY_OUTCOMES[:2]):
            entry, raw = self.unary_feature_raw(case, "performance")
            raw["invocation"] = "idempotent-int32"
            combined = case in feature_matrix.RETRY_OUTCOMES
            recovered = case.endswith("-recovered")
            ticks = 44000000 if combined else None
            raw["activation"].update(attempts=2 if combined else 1, unavailable=int(combined),
                                     heldHandlerResult="DeadlineExceeded" if case == "idempotent-deadline" else None,
                                     clientTypedHits=int(combined), serverTypedHits=int(combined),
                                     clientCanaryDeadlineTicks=ticks, serverCanaryDeadlineTicks=ticks)
            row, = raw["samples"]
            n = 1024 if combined else 0
            attempts = n * (2 if recovered else 1)
            if combined:
                row.update(attempts=attempts, unavailable=attempts - n,
                           retryOutcome=dict(logicalTerminals=n, failedUnavailable=0, verifiedKeys=n,
                                             clientTypedHits=n, serverTypedHits=n))
            meter = dict(attempts=attempts, retries=attempts - n, unexpected=0)
            for side, count in (("client", n), ("server", attempts)):
                meter[side] = dict(started=count, activeAdded=count, activeRemoved=count, duration=n, completed=n,
                                   failedUnavailable=count - n, unavailableDuration=count - n)
            row["meterReceipt"] = meter
            result = feature_matrix.validate_raw(entry, raw)
            self.assertEqual(1024, result["logicalRpcPerSecond"])
            self.assertEqual(2048 if recovered else 1024, result["attemptsPerSecond"])
            for edit in (lambda x: x["meterReceipt"]["server"].update(duration=1),
                         lambda x: x.update(sameSessionDrained=False),
                         lambda x: x.update(drainedAllocatedBytes=1024),
                         lambda x: x.update(attempts=0),
                         lambda x: x.update(latencyTicks=[])):
                bad = deepcopy(raw)
                edit(bad["samples"][0])
                with self.subTest(case=case), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, bad)
            if combined:
                row["retryOutcome"]["verifiedKeys"] -= 1
                with self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, raw)

    def test_split_unary_rejects_wrong_attempts_clocks_meter_and_missing_drain(self):
        names = ["tcp-unary-idempotent-off-split",
                 "tcp-unary-idempotent-retry-deadline-typed-meter-recovered-split"]
        alloc = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))
        self.assertEqual(["not-run", "not-run"], [cell["state"] for cell in alloc["profiles"]])
        for index, cell in enumerate(feature_matrix.make_plan(Namespace(mode="performance", feature_profile=names))["profiles"]):
            n = 1024
            retry = n * index
            attempts = n + retry
            session = "00000000-0000-0000-0000-000000000119"
            raw = dict(schemaVersion=1, mode="performance", featureProfile=names[index], configuration="Release",
                       runtimePatch="10.0.16", serverRuntimePatch="10.0.16", jit=True,
                       runtimeProfile="Balanced", method="RetryAsync(int)",
                       concurrency=1, shape=cell["shape"], accounting=cell["accounting"], transport=cell["transport"],
                       clientPid=2, serverPid=3, physicalSession=session, serverPhysicalSession=session,
                       warmupOperations=512, logicalCompleted=n, verifiedKeys=n, attempts=attempts,
                       unavailable=retry, clientTypedHits=retry, serverTypedHits=retry, sameSessionReused=True,
                       clientDrained=True, serverDrained=True, clientCanaryDeadlineTicks=50 if index else None,
                       serverCanaryDeadlineTicks=40 if index else None, latencyTicks=[1] * n)
            for role, frequency, elapsed in (("client", n, n), ("server", 4 * n, 8 * n)):
                local = role == "client"
                receipt = dict(attempts=2 * retry if local else 0, retries=retry if local else 0, unexpected=0)
                for side in ("client", "server"):
                    count = retry if side == role else 0
                    failures = count if side == "server" else 0
                    receipt[side] = dict(started=count + failures, activeAdded=count + failures, activeRemoved=count + failures,
                                         completed=count, duration=count, failedUnavailable=failures,
                                         unavailableDuration=failures)
                raw[role] = dict(frequency=frequency, elapsedTicks=elapsed, cpuTicks=10 * n if local else 0,
                                 meterReceipt=receipt)
            result = feature_matrix.validate_raw(cell, raw)
            self.assertEqual(n, result["logicalRpcPerSecond"])
            self.assertEqual(attempts / 2, result["serverAttemptsPerSecond"])
            self.assertEqual(1, result["client"]["cpuMicrosecondsPerLogicalRpc"])
            self.assertIsNone(result["server"]["cpuMicrosecondsPerLogicalRpc"])
            self.assertEqual(1 / (1 + index), result["client"]["cpuMicrosecondsPerAttempt"])
            self.assertEqual(1_000_000 / n, result["latencyMicroseconds"]["p999"])
            self.assertIsNone(result["sumCpuMicrosecondsPerLogicalRpc"])
            self.assertIsNone(result["sumCpuMicrosecondsPerAttempt"])
            observed = deepcopy(raw)
            observed["server"]["cpuTicks"] = 20 * n
            costs = feature_matrix.validate_raw(cell, observed)
            self.assertEqual(3, costs["sumCpuMicrosecondsPerLogicalRpc"])
            self.assertEqual(3 / (1 + index), costs["sumCpuMicrosecondsPerAttempt"])
            observed["client"]["cpuTicks"] = 0
            self.assertIsNone(feature_matrix.validate_raw(cell, observed)["sumCpuMicrosecondsPerAttempt"])
            for mutate in (lambda r: r.update(clientPid=3), lambda r: r.update(serverPhysicalSession=""),
                           lambda r: r.update(serverRuntimePatch="10.0.15"),
                           lambda r: r.update(clientDrained=False), lambda r: r.update(serverDrained=False),
                           lambda r: r.update(sameSessionReused=False), lambda r: r.update(mode="witness"),
                           lambda r: r.update(attempts=attempts + 1), lambda r: r.update(verifiedKeys=n - 1),
                           lambda r: r.update(unavailable=retry + 1), lambda r: r.update(clientTypedHits=retry + 1),
                           lambda r: r.update(serverCanaryDeadlineTicks=0), lambda r: r.update(latencyTicks=[2] * n),
                           lambda r: r["server"]["meterReceipt"]["client"].update(started=1),
                           lambda r: r["client"]["meterReceipt"].update(attempts=1),
                           lambda r: r["server"]["meterReceipt"]["server"].update(failedUnavailable=1),
                           lambda r: r["client"]["meterReceipt"].update(retries=1),
                           lambda r: r["server"].update(frequency=0), lambda r: r["client"].update(cpuTicks=False)):
                bad = deepcopy(raw)
                mutate(bad)
                with self.subTest(cell=names[index]), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(cell, bad)

    def test_named_terminal_is_not_a_whole_stream_or_timed_success(self):
        names = ["tcp-named-stream-credit512-deadline", "tcp-named-stream-credit512-cancel"]
        for cell in feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))["profiles"]:
            _, report = self.named_allocation_raw()
            cancel = cell["featureProfile"].endswith("-cancel")
            report.update(featureProfile=cell["featureProfile"], controlWitness=dict(
                terminalMetric="blocked-to-drain-terminal", deadlineMs=0 if cancel else 2000,
                callerToken=cancel, sameSessionReused=True, measuredTerminals=6), windows=[])
            for index, kind in enumerate(cell["windows"]):
                held = kind != "control"
                start = index * 100
                size = 20 if kind == "terminal" else 50
                row = dict(kind=kind, requestId=index + 1 if held else 0, issued=int(held), entered=int(held),
                           pendingClientWaiters=2 if held else 0, waiterMask=6 if held else 0,
                           preCreditSerializedBytes=0, preCreditSerializedWaiterCount=0,
                           clientOutcome=("caller-cancelled" if cancel else "DeadlineExceeded") if held else "control",
                           callerTokenMatched=held and cancel, serverOwnerMatched=held, serverTokenCancelled=held,
                           serverReason=("RemoteCancel" if cancel else "DeadlineExceeded") if held else "None",
                           sameSessionDrained=True)
                for i, role in enumerate(("client", "server")):
                    row[role] = dict(startAllocatedBytes=start, logicalAllocatedBytes=start + 2,
                                     drainedAllocatedBytes=start + size + i)
                report["windows"].append(row)
            measured = feature_matrix.validate_raw(cell, report)
            self.assertEqual({"client": 20, "server": 21}, measured["bytesPerTerminal"])
            self.assertFalse(measured["controlSubtraction"])
            for change in (lambda r: r["windows"].pop(), lambda r: r["controlWitness"].update(measuredTerminals=8),
                           lambda r: r["windows"][3].update(requestId=1), lambda r: r["windows"][2].update(issued=1),
                           lambda r: r["windows"][3].update(waiterMask=2), lambda r: r["windows"][3].update(entered=0),
                           lambda r: r["windows"][3].update(serverReason="None"),
                           lambda r: r["windows"][3].update(callerTokenMatched=not cancel),
                           lambda r: r["windows"][3].update(serverOwnerMatched=False),
                           lambda r: r["windows"][3].update(sameSessionDrained=False),
                           lambda r: r["windows"][3]["client"].update(logicalAllocatedBytes=0),
                           lambda r: r["windows"][3]["server"].update(startAllocatedBytes=0),
                           lambda r: r["creditWitness"].update(sameSession=False)):
                bad = deepcopy(report)
                change(bad)
                with self.subTest(case=cell["featureProfile"]), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(cell, bad)

    def test_named_timing_requires_controlled_calls_and_separate_terminal(self):
        names = ["tcp-named-stream-credit512-deadline", "tcp-named-stream-credit512-cancel"]
        alloc = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))
        self.assertTrue(all(e["denominator"] == "terminal" for e in alloc["profiles"]))
        for entry in feature_matrix.make_plan(Namespace(mode="performance", feature_profile=names))["profiles"]:
            _, raw = self.named_allocation_raw()
            cancel = entry["featureProfile"].endswith("-cancel")
            witness = dict(outcome="caller-cancelled" if cancel else "DeadlineExceeded", entered=True,
                           pendingClientWaiters=2, deadlineMs=0 if cancel else 2000, callerToken=cancel,
                           callerTokenMatched=cancel, physicalDrained=True, sameSessionReused=True,
                           serverCancellation=True, separateWindow=True, measuredCallsWithControl=128)
            side = dict(startAllocatedBytes=0, logicalAllocatedBytes=0, drainedAllocatedBytes=0,
                        completed=128, cpuTicks=100)
            row = dict(kind="timed-stream", itemsPerDirection=1024, flows=128, totalInputItems=262144,
                       client=side, server=side, sameSessionDrained=True, elapsedTicks=1000000, latencyTicks=[1] * 128)
            raw.update(mode="performance", featureProfile=entry["featureProfile"], windows=[row],
                       controlWitness=witness)
            self.assertEqual(128, feature_matrix.validate_raw(entry, raw)["flowsPerSecond"])
            for key, x in witness.items():
                bad = deepcopy(raw)
                bad["controlWitness"][key] = not x if type(x) is bool else None
                with self.subTest(field=key), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, bad)

    def test_verifies_four_unary_profiles_in_both_independent_modes(self):
        for case in ("typed", "typed-deadline", "retry-first", "retry-once"):
            entry, raw = self.unary_feature_raw(case)
            self.assertEqual(1, feature_matrix.validate_raw(entry, raw)["windows"][1]["bytesPerLogicalRpc"])
            entry, raw = self.unary_feature_raw(case, "performance")
            receipt = feature_matrix.validate_raw(entry, raw)
            self.assertEqual(1024, receipt["logicalRpcPerSecond"])
            self.assertEqual(2048 if case == "retry-once" else 1024, receipt["attemptsPerSecond"])

    def test_unary_rejects_missing_deadline_hook_attempt_or_wrong_window(self):
        for case, bad in (
            ("typed-deadline", lambda r: r["activation"].update(serverCanaryDeadlineTicks=None)),
            ("typed-deadline", lambda r: r["activation"].update(clientCanaryDeadlineTicks=0)),
            ("typed", lambda r: r["activation"].update(serverTypedHits=0)),
            ("typed", lambda r: r["activation"].update(clientCanaryDeadlineTicks=50_000)),
            ("retry-first", lambda r: r["activation"].update(attempts=1)),
            ("retry-first", lambda r: r["samples"][1].update(attempts=256, unavailable=128)),
            ("retry-once", lambda r: r["samples"][1].update(attempts=128)),
            ("retry-once", lambda r: r["samples"][1].update(sameSessionDrained=False)),
            ("retry-once", lambda r: r["samples"].append(r["samples"][1])),
        ):
            entry, raw = self.unary_feature_raw(case)
            bad(raw)
            with self.subTest(case=case), self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, raw)

    @staticmethod
    def admission_compression_raw(case, mode="allocation"):
        plan = feature_matrix.make_plan(Namespace(mode=mode, feature_profile=[f"tcp-unary-{case}"]))
        entry = plan["profiles"][0]
        queued = case == "admission-queued"
        witness = entry["witness"]
        rows = []
        for kind, count in entry["windows"]:
            complete = count if kind == "rpc" else 0
            logical = complete * (2 if queued else 1)
            rows.append(dict(kind=kind, requestedIterations=count, completedIterations=complete,
                             logicalCompleted=logical, queuedFollowers=complete if queued else 0,
                             sameSessionDrained=True, startAllocatedBytes=0, logicalAllocatedBytes=0,
                             drainedAllocatedBytes=logical if mode == "allocation" else 0,
                             elapsedTicks=0 if mode == "allocation" else 1_000_000,
                             cpuTicks=0 if mode == "allocation" else 1000,
                             latencyTicks=None if mode == "allocation" else [10] * complete))
        return entry, dict(schemaVersion=1, featureProfile=entry["featureProfile"], mode=mode,
                           transport=entry["transport"], shape=entry["shape"], runtimeProfile="Balanced",
                           concurrency=entry["concurrency"], accounting=entry["accounting"],
                           latencyKind=entry["latencyKind"], configuration="Release", jit=True,
                           runtimePatch="10.0.15", physicalSession="00000000-0000-0000-0000-000000000214",
                           frequency=1_000_000, samples=rows,
                           activation=dict(sameSessionDrained=True, admissionPermits=witness["admissionPermits"],
                                           queuedFollowers=witness["queuedFollowers"],
                                           nativeWaiters=witness["nativeWaiters"], provider=witness["zstdProvider"],
                                           payloadBytes=witness["payloadBytes"], requestThreshold=witness["requestThreshold"],
                                           clientCompressAttempts=witness["requestCompressed"],
                                           clientCompressProduced=witness["requestCompressed"],
                                           serverDecoded=witness["requestCompressed"], serverCompressAttempts=0,
                                           clientDecoded=0))

    def test_call_di_requires_real_owners_disposal_and_original_session(self):
        name = "tcp-unary-call-di-async-dispose"
        entry = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=[name]))["profiles"][0]
        counts = ("handlerEntered", "handlerPending", "handlerPublished", "handlerConsumed", "serviceCreated",
                  "serviceDisposePending", "serviceDisposed", "scopeCreated", "scopeDisposePending", "scopeDisposed",
                  "completed", "distinctOwners")
        raw = dict(schemaVersion=1, featureProfile=name, mode="performance", configuration="Release",
                   runtimePatch="10.0.15", jit=True, runtimeProfile="Balanced", concurrency=1,
                   shape="prepared-generated-unary-int32-int32-to-int32", transport="tcp-loopback-same-process",
                   accounting="client-server-process-total", physicalSession="00000000-0000-0000-0000-000000000217",
                   operations=512, warmupOperations=64, frequency=1000000, elapsedTicks=1000000,
                   cpuTicks=5120, latencyTicks=[12] * 512, sameSessionDrained=True, sameSessionReused=True,
                   activation=dict(serviceHeld=True, scopeHeld=True), lifecycleWitness=dict.fromkeys(counts, 512))
        receipt = feature_matrix.validate_raw(entry, raw)
        self.assertEqual(512, receipt["logicalRpcPerSecond"])
        self.assertEqual(1, receipt["totalCpuMicrosecondsPerLogicalRpc"])
        self.assertEqual(12, receipt["latencyMicroseconds"]["p99"])
        for group in ("lifecycleWitness", "activation"):
            for key in raw[group]:
                bad = deepcopy(raw)
                bad[group][key] = 511 if group == "lifecycleWitness" else False
                with self.subTest(key=key), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, bad)
        for key, value in (("mode", "witness"), ("warmupOperations", 2), ("operations", 4),
                           ("physicalSession", "00000000-0000-0000-0000-000000000000"),
                           ("sameSessionDrained", False), ("sameSessionReused", False),
                           ("frequency", 0), ("elapsedTicks", 0), ("cpuTicks", -1), ("latencyTicks", [12] * 511)):
            with self.subTest(key=key), self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, {**raw, key: value})

    def test_call_di_allocation_keeps_lease_controls_and_checks_each_owner(self):
        name = "tcp-unary-call-di-async-dispose"
        entry = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=[name]))["profiles"][0]
        counts = ("handlerEntered", "handlerPending", "handlerPublished", "handlerConsumed", "serviceCreated",
                  "serviceDisposePending", "serviceDisposed", "scopeCreated", "scopeDisposePending", "scopeDisposed",
                  "completed", "distinctOwners")
        rows = []
        for i, (kind, n) in enumerate(entry["windows"]):
            start = i * 10_000
            rows.append(dict(kind=kind, count=n, start=start, logical=start + n,
                             drained=start + {"empty": 9, "host": 2 * n, "tcp": 4 * n}[kind],
                             sameSessionDrained=True, lifecycleWitness=dict.fromkeys(counts, n)))
        raw = dict(schemaVersion=1, featureProfile=name, mode="allocation", configuration="Release",
                   runtimePatch="10.0.15", jit=True, runtimeProfile="Balanced", concurrency=1,
                   shape="prepared-generated-unary-int32-int32-to-int32", transport="tcp-loopback-same-process",
                   accounting="client-server-process-total", physicalSession="00000000-0000-0000-0000-000000000218",
                   warmupPerArm=64, hostBoundary="registered-call-awaiting-lease-without-transport-or-dispatch",
                   sameSessionDrained=True, sameSessionReused=True, activation=dict(serviceHeld=True, scopeHeld=True),
                   samples=rows)
        receipt = feature_matrix.validate_raw(entry, raw)
        self.assertFalse(receipt["controlSubtraction"])
        self.assertEqual(9, receipt["windows"][0]["drainedBytes"])
        self.assertEqual(2, receipt["windows"][1]["bytesPerHostCall"])
        self.assertNotIn("bytesPerLogicalRpc", receipt["windows"][1])
        self.assertEqual(4, receipt["windows"][2]["bytesPerLogicalRpc"])
        for mutate in (lambda x: x["samples"].pop(), lambda x: x["samples"].reverse(),
                       lambda x: x["samples"][2].update(logical=0), lambda x: x.update(cpuTicks=1),
                       lambda x: x["samples"][0].update(sameSessionDrained=False),
                       lambda x: x.update(sameSessionReused=False), lambda x: x.update(hostBoundary="fake")):
            bad = deepcopy(raw)
            mutate(bad)
            with self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, bad)
        for row in rows[:3]:
            for key in counts:
                row["lifecycleWitness"][key] += 1
                with self.subTest(kind=row["kind"], key=key), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, raw)
                row["lifecycleWitness"][key] -= 1

    def test_metadata_zstd_requires_delivery_and_per_window_codec_counts(self):
        for case in ("metadata-zstd-below-threshold", "metadata-zstd-compressed"):
            for mode in ("allocation", "performance"):
                entry, raw = self.admission_compression_raw(case, mode)
                self.assertEqual(["F07", "F09"], entry["families"])
                self.assertEqual("prepared-unary-bytes8192-metadata-zstd-request", entry["shape"])
                for i, row in enumerate([raw["activation"]] + raw["samples"]):
                    calls = row["completedIterations"] if i else 6
                    absent = 0 if i else 2
                    encoded = calls if case.endswith("-compressed") else 0
                    providers = dict(clientCompressAttempts=encoded, clientCompressProduced=encoded,
                                     serverDecoded=encoded, serverCompressAttempts=0, clientDecoded=0)
                    if not i:
                        row.update(providers)
                    row["metadataReceipt"] = dict(absent=absent, single=(calls - absent) // 2,
                                                  multiple=(calls - absent) // 2, **providers)
                feature_matrix.validate_raw(entry, raw)
                for i, row in enumerate([raw["activation"]] + raw["samples"]):
                    evidence = row["metadataReceipt"]
                    for key in evidence:
                        evidence[key] += 1
                        with self.subTest(case=case, mode=mode, row=i, key=key), self.assertRaises(ValueError):
                            feature_matrix.validate_raw(entry, raw)
                        evidence[key] -= 1
                raw["activation"]["clientCompressAttempts"] += 1
                with self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, raw)

    def test_admission_retry_needs_real_queue_retirement_recovery_and_handler_counts(self):
        for mode in ("allocation", "performance"):
            for outcome in ("first", "recovered"):
                name = "tcp-unary-admission-retry-deadline-" + outcome
                entry = feature_matrix.make_plan(Namespace(mode=mode, feature_profile=[name]))["profiles"][0]
                _, raw = self.admission_compression_raw("admission-queued", mode)
                raw.update(featureProfile=name, shape="prepared-unary-int32-admission-retry-deadline")
                held = dict(queuedBytes=28, nativeWaiters=1, pendingWhileHeld=2, permitsAfterFollowerTerminal=1,
                            holderEntries=1, followerEntries=0, unavailable=0, positiveDeadlines=1, latencyTicks=0)
                recovery = dict(held, terminal="Succeeded", permitsAfterFollowerTerminal=None, followerEntries=2,
                                unavailable=1, positiveDeadlines=3)
                raw["activation"] = dict(timeout=dict(held, terminal="DeadlineExceeded"),
                                         cancellation=dict(held, terminal="CallerCanceled"), recovery=recovery,
                                         budgetTicks=150_000_000, shortBudgetTicks=10_000_000, sameSessionDrained=True)
                for row in raw["samples"]:
                    n = row.pop("queuedFollowers")
                    u = n if outcome == "recovered" else 0
                    row.update(nativeWaits=n, holderEntries=n, followerEntries=n + u, unavailable=u,
                               handlerEntries=2 * n + u, positiveDeadlines=2 * n + u)
                measurement = feature_matrix.validate_raw(entry, raw)
                if mode == "allocation":
                    self.assertEqual(2, measurement["windows"][1]["bytesPerQueuePair"])
                    self.assertEqual(1, measurement["windows"][1]["bytesPerLogicalRpc"])
                else:
                    self.assertEqual(128, measurement["queuePairsPerSecond"])
                    self.assertEqual(256, measurement["logicalRpcPerSecond"])
                for group in ("timeout", "cancellation", "recovery"):
                    for field in raw["activation"][group]:
                        bad = deepcopy(raw)
                        bad["activation"][group][field] = False
                        with self.subTest(group=group, key=field), self.assertRaises(ValueError):
                            feature_matrix.validate_raw(entry, bad)
                for row in raw["samples"]:
                    for key in ("nativeWaits", "holderEntries", "followerEntries", "unavailable", "logicalCompleted",
                                "handlerEntries", "positiveDeadlines"):
                        row[key] += 1
                        with self.subTest(mode=mode, name=name, key=key), self.assertRaises(ValueError):
                            feature_matrix.validate_raw(entry, raw)
                        row[key] -= 1

    def test_full_queue_only_charges_real_rejections_on_the_held_pair(self):
        entry, raw = self.admission_compression_raw("admission-queue-full")
        timing = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=[entry["featureProfile"]]))
        self.assertEqual("not-run", timing["profiles"][0]["state"])
        self.assertEqual(3, entry["concurrency"])
        self.assertEqual(["F06"], entry["families"])
        raw["samples"] = []
        state = dict(activePermits=1, queuedCalls=1, queuedBytes=4, nativeWaiters=1, pendingCalls=2)
        for i, (kind, requested) in enumerate(entry["windows"]):
            n = requested if kind == "rpc" else 0
            first = 100 * i if n else 0
            start = 1000 * i + 100
            raw["samples"].append(dict(
                kind=kind, requestedIterations=requested, rejected=n, firstKey=first, lastKey=first + n - 1 if n else 0,
                wireCode=9 if n else 0, wireDetail=4 if n else 0,
                wireMessage="Server admission rejected the call (admission_queue; queue/queue_count)." if n else None,
                businessEntries=0, followerEntries=1, recoveryEntries=1, sameSessionDrained=True,
                before=state.copy(), after=state.copy(), setupStart=start - 100, rejectionStart=start,
                logicalEnd=start + n, heldEnd=start + 2 * n, pairDrained=start + 300, recoveryDrained=start + 400))
        receipt = feature_matrix.validate_raw(entry, raw)["windows"]
        self.assertNotIn("bytesPerRejection", receipt[0])
        self.assertEqual(2, receipt[1]["bytesPerRejection"])
        self.assertEqual(100, receipt[1]["setupBytes"])
        self.assertEqual(268, receipt[1]["pairReleaseAndDrainBytes"])
        self.assertEqual(100, receipt[1]["recoveryAndDrainBytes"])
        for corrupt in (
            lambda rows: rows[1].update(wireCode=10),
            lambda rows: rows[1].update(wireDetail=1),
            lambda rows: rows[1].update(wireMessage="Server admission rejected the call (admission_queue; queue/queue_bytes)."),
            lambda rows: rows[1].update(businessEntries=1),
            lambda rows: rows[1].update(rejected=18),
            lambda rows: rows[1].update(followerEntries=0),
            lambda rows: rows[1].update(recoveryEntries=0),
            lambda rows: rows[1].update(sameSessionDrained=False),
            lambda rows: rows[1].update(heldEnd=1000),
            lambda rows: rows[3].update(firstKey=100, lastKey=163),
            lambda rows: rows[1]["before"].update(queuedBytes=0),
            lambda rows: rows[0]["after"].update(queuedBytes=8),
            lambda rows: rows[1]["after"].update(nativeWaiters=0),
            lambda rows: rows[1]["before"].update(pendingCalls=1),
            lambda rows: rows[0].update(rejected=1),
            lambda rows: rows.pop(),
        ):
            bad = deepcopy(raw)
            corrupt(bad["samples"])
            with self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, bad)

    def test_admission_compression_modes_have_explicit_counts_and_threshold(self):
        for case in ("admission-immediate", "admission-queued", "zstd-below-threshold", "zstd-compressed"):
            entry, raw = self.admission_compression_raw(case)
            receipt = feature_matrix.validate_raw(entry, raw)["windows"][1]
            self.assertEqual(1, receipt["bytesPerLogicalRpc"])
            if case == "admission-queued":
                self.assertEqual(2, receipt["bytesPerQueuePair"])
            entry, raw = self.admission_compression_raw(case, "performance")
            receipt = feature_matrix.validate_raw(entry, raw)
            self.assertEqual(256 if case == "admission-queued" else 512, receipt["logicalRpcPerSecond"])
            if case == "admission-queued":
                self.assertEqual(128, receipt["queuePairsPerSecond"])
                self.assertEqual("queued-follower", receipt["latencyKind"])

    def test_admission_compression_rejects_fake_queue_or_compressed_frame(self):
        for case, change in (
            ("admission-queued", lambda r: r["activation"].update(queuedFollowers=0)),
            ("admission-queued", lambda r: r["activation"].update(nativeWaiters=0)),
            ("admission-queued", lambda r: r["samples"][1].update(logicalCompleted=16)),
            ("admission-queued", lambda r: r["samples"][1].update(queuedFollowers=0)),
            ("admission-immediate", lambda r: r["activation"].update(admissionPermits=0)),
            ("admission-immediate", lambda r: r["samples"][1].update(sameSessionDrained=False)),
            ("zstd-compressed", lambda r: r["activation"].update(serverDecoded=0)),
            ("zstd-compressed", lambda r: r["activation"].update(clientDecoded=1)),
            ("zstd-below-threshold", lambda r: r["activation"].update(provider=None)),
            ("zstd-below-threshold", lambda r: r["activation"].update(requestThreshold=256)),
            ("zstd-below-threshold", lambda r: r["activation"].update(clientCompressAttempts=1)),
        ):
            entry, raw = self.admission_compression_raw(case)
            change(raw)
            with self.subTest(case=case), self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, raw)

    @staticmethod
    def typed_raw(entry):
        session = "00000000-0000-0000-0000-000000000007"
        raw = dict(entry, schemaVersion=1, configuration="Release", runtimePatch="10.0.15", jit=True,
                   runtimeProfile="Balanced", clientPid=12, serverPid=13, physicalSession=session,
                   serverPhysicalSession=session, sameSessionDrainedAndReused=True, windows=[])
        for index, (kind, count) in enumerate(entry["windows"]):
            held = count > 0 and entry["outcome"] != "success"
            delta = 536 if kind == "injected-tail" else 12 if kind == "control" else 4 * count
            side = dict(startAllocatedBytes=0, logicalAllocatedBytes=0, drainedAllocatedBytes=delta)
            raw["windows"].append(dict(
                id=index, kind=kind, calls=count, pending=count, attempts=count,
                clientHits=count if entry["clientTyped"] and not held else 0,
                serverHits=count if entry["serverTyped"] and not held else 0,
                heldThroughTerminal=held, physicalConsumptions=int(held), server=side.copy(), client=side.copy()))
        return raw

    def test_typed_caller_source_cost_is_per_window_and_absent_from_legacy_receipts(self):
        names = ["tcp-typed-cancellable-success", "tcp-typed-cancel", "tcp-typed-timeout", "tcp-typed-success-000"]
        for entry in feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))["profiles"]:
            token = entry["callerToken"]
            raw = self.typed_raw(entry)
            legacy = feature_matrix.validate_raw(entry, raw)
            self.assertTrue(all("callerSource" not in row for row in legacy["windows"]))
            if entry["featureProfile"] == "tcp-typed-success-000":
                self.assertEqual(legacy, feature_matrix.validate_raw(entry, raw, fresh=True))
                raw["schemaVersion"] = 2
                with self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, raw)
                continue
            with self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, raw, fresh=True)
            for i, row in enumerate(raw["windows"]):
                row["callerSource"] = dict(count=int(token), allocatedBytes=48 + i * 8 if token else 0)
            with self.assertRaises(ValueError):
                feature_matrix.validate_raw(entry, raw)  # v1 must not accept partial backports
            raw["schemaVersion"] = 2
            result = feature_matrix.validate_raw(entry, raw, fresh=True)
            self.assertEqual(result, feature_matrix.validate_raw(entry, raw))
            for row, observed in zip(raw["windows"], result["windows"]):
                self.assertEqual(row["callerSource"], observed.pop("callerSource"))
            self.assertEqual(legacy, result)  # no subtraction or per-call amortization
            for i, row in enumerate(raw["windows"]):
                for change in (lambda r: r.pop("callerSource"),
                               lambda r: r.update(callerSource=None),
                               lambda r: r["callerSource"].pop("allocatedBytes"),
                               lambda r: r["callerSource"].pop("count"),
                               lambda r: r["callerSource"].update(count=int(not token)),
                               lambda r: r["callerSource"].update(count=2),
                               lambda r: r["callerSource"].update(count=token),
                               lambda r: r["callerSource"].update(allocatedBytes=0 if token else 48),
                               lambda r: r["callerSource"].update(allocatedBytes=-1),
                               lambda r: r["callerSource"].update(allocatedBytes=token)):
                    bad = deepcopy(raw)
                    change(bad["windows"][i])
                    with self.subTest(profile=entry["featureProfile"], window=row["kind"]), self.assertRaises(ValueError):
                        feature_matrix.validate_raw(entry, bad)

    def test_split_typed_allocation_plan_and_windows(self):
        names = ["tcp-typed-success-" + bits for bits in ("000", "110", "001", "111", "101", "011")]
        names.extend(["tcp-typed-timeout", "tcp-typed-cancellable-success", "tcp-typed-cancel"])
        entries = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))["profiles"]
        timed = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=names))["profiles"]
        self.assertEqual(names, [entry["featureProfile"] for entry in entries])
        self.assertTrue(all(entry["state"] == "not-run" for entry in timed))
        for entry in entries:
            name = entry["featureProfile"]
            self.assertEqual("planned", entry["state"])
            self.assertEqual(entry, feature_matrix.make_plan(
                Namespace(mode="allocation", feature_profile=[name]))["profiles"][0])
            if name.startswith("tcp-typed-success-"):
                self.assertEqual(tuple(v == "1" for v in name[-3:]), (
                    entry["clientTyped"], entry["serverTyped"], entry["deadlineMs"] > 0))
            self.assertEqual("cancel" in name, entry["callerToken"])
            raw = self.typed_raw(entry)
            if name == "tcp-typed-success-001":
                with self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, raw)
                raw["deadlineCanary"] = "DeadlineExceeded"
            receipt = feature_matrix.validate_raw(entry, raw)
            self.assertEqual(8, receipt["combinedBytesPerOperation"])
            self.assertEqual(1280 if entry["outcome"] == "success" else 2, receipt["completed"])
            for change in (lambda r: r.update(serverPid=r["clientPid"]),
                           lambda r: r.update(sameSessionDrainedAndReused=False),
                           lambda r: r.update(callerToken=not r["callerToken"]),
                           lambda r: r["windows"].pop(),
                           lambda r: r["windows"][2].update(attempts=0),
                           lambda r: r["windows"][2].update(pending=0),
                           lambda r: r["windows"][2].update(clientHits=9999),
                           lambda r: r["windows"][2].update(serverHits=9999),
                           lambda r: r["windows"][2].update(physicalConsumptions=2),
                           lambda r: r["windows"][2].update(heldThroughTerminal=entry["outcome"] == "success"),
                           lambda r: r["windows"][-1]["server"].update(drainedAllocatedBytes=0)):
                bad = deepcopy(raw)
                change(bad)
                with self.subTest(profile=name), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, bad)

    def test_local_unary_transport_is_observed_at_both_peers(self):
        names = [f"{kind}-unary-{mode}" for kind in ("sharedmemory", "namedpipe", "uds")
                 for mode in ("plain", "meter")]
        plan = feature_matrix.make_plan(Namespace(mode="allocation", feature_profile=names))
        self.assertEqual(names, [cell["featureProfile"] for cell in plan["profiles"]])
        timed = feature_matrix.make_plan(Namespace(mode="performance", feature_profile=names))
        self.assertTrue(all(cell["state"] == "not-run" for cell in timed["profiles"]))
        for name, entry in zip(names, plan["profiles"]):
            transport = name.split("-")[0]
            if transport == "uds" and sys.platform not in ("linux", "darwin"):
                self.assertEqual("not-run", entry["state"])
                continue
            self.assertEqual(transport, entry["localTransport"])
            self.assertEqual("planned", entry["state"])
            self.assertEqual("on" if name.endswith("-meter") else "off", entry["meter"])
            raw = dict(schemaVersion=2, physicalSession="00000000-0000-0000-0000-000000000777",
                       shape=entry["shape"], transport=transport + "-same-process", runtimeProfile="Balanced",
                       clientTransport=transport, serverTransport=transport, meterMode=entry["meter"],
                       concurrency=1, configuration="Release", runtimePatch="10.0.15", jit=True,
                       meterInstrumentCount=1, receipt="PASS", error=None, traceOnly=False,
                       profile="sync-untimed", samples=[])
            boundary = dict(sameConnection=True, clientSendIdle=True, serverSendIdle=True, logicalCalls=0,
                            pendingCalls=0, clientReservations=0, clientSendBytes=0, globalServerCalls=0,
                            pendingServerAdmissions=0, serverConnectionCalls=0, serverCancellations=0, serverSendBytes=0)
            for n in (128, 512, 128, 512):
                for kind in ("harness", "rpc", "injected-tail"):
                    calls = n if kind == "rpc" else 0
                    hits = calls if entry["meter"] == "on" else 0
                    side = dict(started=hits, completed=hits, activeAdded=hits, activeRemoved=hits, duration=hits)
                    raw["samples"].append(dict(
                        kind=kind, requested=n, completed=n, valid=True, meterValid=True,
                        handlerCounts=dict(calls=calls, registered=0, published=0, consumed=0),
                        initial=boundary.copy(), final=boundary.copy(), startAllocatedBytes=0,
                        logicalAllocatedBytes=0, drainedAllocatedBytes=536 * n if kind == "injected-tail" else 0,
                        meterReceipt=dict(client=side.copy(), server=side.copy(), attempts=hits, unexpected=0)))
            feature_matrix.validate_raw(entry, raw)
            for change in (lambda r: r.update(clientTransport="tcp"),
                           lambda r: r.update(serverTransport="tcp"),
                           lambda r: r["samples"][1]["final"].update(serverConnectionCalls=1),
                           lambda r: r["samples"][1]["initial"].update(sameConnection=False),
                           lambda r: r["samples"][1]["handlerCounts"].update(calls=0),
                           lambda r: r["samples"][2].update(drainedAllocatedBytes=0),
                           lambda r: r["samples"][1]["meterReceipt"]["server"].update(duration=1)):
                bad = deepcopy(raw)
                change(bad)
                with self.subTest(profile=name), self.assertRaises(ValueError):
                    feature_matrix.validate_raw(entry, bad)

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
