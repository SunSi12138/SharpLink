"""Offline controls for Release Gate discovery, native case traces and replay."""

import json
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
gate = runpy.run_path(str(ROOT / "eng/release_tests.py"))
SHA = "a" * 40
SUITE = "SharpLink.LoadTest.Tests"


def write(path, data):
    path.write_text(json.dumps(data), encoding="utf-8")


def fixture(suite, generation, system):
    counts = dict(total=2, passed=2, failed=0, skipped=0, cancelled=0, timedOut=0, flaky=0)
    group = dict(namespace=suite, className="Cases", tests=[], summary=counts.copy())
    report = dict(schemaVersion=1, assemblyName=suite, publicationGeneration=f"{generation:032x}",
                  groups=[group], summary=counts, spans=[], operatingSystem=system, commitSha=SHA,
                  runtimeVersion=".NET 10.0.16")
    listing = dict(schemaVersion=1, tests=[])
    for index in (1, 2):
        uid = f"{suite}.Cases.1.1.Read(System.Int32).{index}.1.0"
        display = f"Read({index})"
        listing["tests"].append(dict(uid=uid, displayName=display, type=dict(assemblyFullName=suite + ", Version=5.0")))
        key = dict(traceId=f"{index:032x}", spanId=f"{index:016x}")
        group["tests"].append(dict(id=uid, displayName=display, status="passed", methodName="Read",
                                   className="Cases", **key))
        tags = {"tunit.session.id": "session", "tunit.test.node_uid": uid, "test.case.result.status": "pass",
                "tunit.test.class": suite + ".Cases", "tunit.test.method": "Read", "tunit.assembly.name": suite}
        span = dict(source="TUnit", status="Unset", durationMs=0.5, startTimeMs=1800000000000)
        report["spans"].extend([dict(span, spanType="test case", **key,
                                     tags=[dict(key=k, value=v) for k, v in tags.items()]),
                                dict(span, spanType="test body", traceId=key["traceId"], parentSpanId=key["spanId"])])
    return listing, report


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.jobs = []
        inventory = {}
        for generation, (os, (axis, systems)) in enumerate(gate["PLATFORMS"].items()):
            directory = self.root / os
            directory.mkdir()
            self.jobs.append(dict(name=f"matrix-build-test ({axis})", conclusion="success",
                                  started_at="2027-01-15T07:59:00Z", completed_at="2027-01-15T08:10:00Z",
                                  steps=[dict(name=s, conclusion="success") for s in (*gate["SUITES"].values(), gate["TIMER_STEP"])]))
            for number, suite in enumerate(gate["SUITES"]):
                listing, report = fixture(suite, generation * 10 + number + 1, systems[0] + "15")
                if suite == "SharpLink.IntegrationTests":
                    # These two synthetic rows stand in only for this miniature offline fixture.
                    change_inventory = gate["fingerprint"]({t["uid"]: t["displayName"] for t in listing["tests"]})
                    for row in report["groups"][0]["tests"]:
                        data = dict(TestId=row["id"], DisplayName=row["displayName"])
                        events = [("case", data), ("before", {"Revision": 0}), ("interrupt", "writer"),
                                  ("settled", {"Revision": 1}), ("after", {"Revision": 1})]
                        row["output"] = "RPC_CHANGE_V1 " + json.dumps([
                            dict(Order=i, Step=step, Data=data) for i, (step, data) in enumerate(events, 1)])
                        row["output"] += "\nRPC_TIMER_V1 Controlled"
                    _, control = fixture(suite, generation * 10 + 9, systems[0] + "15")
                    for row in control["groups"][0]["tests"]:
                        row["output"] = "RPC_TIMER_V1 System"
                    (directory / "timer-control").mkdir()
                    write(directory / "timer-control" / f"{suite}-net10.0.tunit-report.json", control)
                for key in gate["EXPLICIT"].get(suite, {}):
                    listing["tests"].append(dict(uid=f"{suite}.{key}", displayName="Probe",
                                                 type=dict(assemblyFullName=suite)))
                path = directory / f"{suite}.json"
                write(path, listing)
                write(directory / f"{suite}-net10.0.tunit-report.json", report)
                inventory[suite] = gate["fingerprint"](gate["discovered"](path, suite))
        baseline = self.root / "inventory.json"
        write(baseline, inventory)
        patched = patch.dict(gate["receipt"].__globals__, INVENTORY=baseline,
                             CHANGE_MATRIX=change_inventory, CHANGE_STEPS={"Read": "settled"},
                             TIMER_METHODS=("Read",), TIMER_ROWS=change_inventory, TIMER_MARKS=change_inventory)
        patched.start()
        self.addCleanup(patched.stop)
        for os in gate["PLATFORMS"]:
            write(self.root / os / "receipt.json", self.receipt(os))
        self.report = self.root / "Linux" / f"{SUITE}-net10.0.tunit-report.json"
        self.listing = self.root / "Linux" / f"{SUITE}.json"

    def receipt(self, os="Linux"):
        return gate["receipt"](self.root / os, os, SHA, 28, 1, set())

    def replay(self, attempt=1):
        gate["replay"](self.root, SHA, 28, attempt, self.jobs)

    def test_discovery_must_start_with_a_fresh_directory(self):
        discover = gate["discover"]
        with patch("subprocess.run") as run:
            fresh = self.root / "new"
            discover(fresh)
            self.assertEqual([c.args[0] for c in run.call_args_list],
                             [["dotnet", str(Path("test") / s / "bin/Release/net10.0" / f"{s}.dll"),
                               "--list-tests", "json"] for s in gate["SUITES"]])
            self.assertTrue(all(c.kwargs["check"] for c in run.call_args_list))
            with self.assertRaises(FileExistsError):
                discover(fresh)

    def test_system_control_needs_its_own_execution_and_real_timer_markers(self):
        path = self.root / "Linux/timer-control/SharpLink.IntegrationTests-net10.0.tunit-report.json"
        row = self.receipt()["systemTimers"]
        self.assertEqual(row["summary"]["passed"], 2)
        original = path.read_bytes()
        for change in (
                lambda r, t: t.pop(),
                lambda r, t: t[0].update(output="RPC_TIMER_V1 Controlled"),
                lambda r, t: t[0].update(output="RPC_TIMER_V1 System\nRPC_TIMER_V1 System"),
                lambda r, t: t[1].update(displayName="Read(3)"),
                lambda r, t: r.update(publicationGeneration=f"{1:032x}"),
                lambda r, t: r.update(unobservedTaskExceptions=[{"message": "failure"}]),
                lambda r, t: r.update(commitSha="f" * 40),
                lambda r, t: r["spans"].clear()):
            with self.subTest(line=change.__code__.co_firstlineno), self.assertRaises(ValueError):
                report = json.loads(original)
                change(report, report["groups"][0]["tests"])
                write(path, report)
                self.receipt()
        path.unlink()
        with self.assertRaisesRegex(ValueError, "system timer report"):
            self.replay()
        path.write_bytes(original)
        self.jobs[0]["steps"][-1]["conclusion"] = "skipped"
        with self.assertRaisesRegex(ValueError, "system timers"):
            self.replay()

    def test_each_serial_job_replays_the_original_timers(self):
        for name in ("pr-quick", "pr-extended", "v5-packages", "nightly", "release-gate"):
            workflow = (ROOT / ".github/workflows" / f"{name}.yml").read_text(encoding="utf-8")
            with self.subTest(name=name):
                self.assertEqual(workflow.count("eng/release_tests.py timers artifacts/test-results/timer-control"), 1)
                self.assertLess(workflow.index("--timeout 360s"), workflow.index(gate["TIMER_STEP"]))
                self.assertNotIn("continue-on-error", workflow.split(gate["TIMER_STEP"])[1].split("      - ")[0])

    def test_explicit_probes_are_listed_separately_and_never_accepted_as_skips(self):
        suite = "SharpLink.IntegrationTests"
        row = self.receipt()["suites"][suite]
        self.assertEqual(row["total"], row["summary"]["passed"] + len(row["explicitNotRun"]))
        path = self.root / "Linux" / f"{suite}-net10.0.tunit-report.json"
        report = gate["read"](path)
        report["groups"][0]["tests"].append(dict(id=next(iter(row["explicitNotRun"])), status="skipped"))
        write(path, report)
        with self.assertRaisesRegex(ValueError, "Unexpected"):
            self.receipt()

    def test_receipt_and_replay_reject_missing_duplicated_or_foreign_journals(self):
        path = self.root / "Linux" / "SharpLink.IntegrationTests-net10.0.tunit-report.json"
        original = gate["read"](path)
        first, second = original["groups"][0]["tests"]
        body = first["output"]
        for output in (None, "", "RPC_CHANGE_V1 []", body + "\n" + body, second["output"],
                       body.replace("Read(1)", "Read(2)"), body.replace("RPC_CHANGE_V1 ", "RPC_CHANGE_V2 "),
                       body.replace('"Order": 1', '"Order": 1, "Order": 1'),
                       body.replace('"Order": 1', '"Order": true'),
                       body.replace('"Order": 3', '"Order": 5'),
                       body.replace('"interrupt"', '"before"'),
                       body.replace('"before"', '"wrong"').replace('"interrupt"', '"before"')
                       .replace('"wrong"', '"interrupt"'), body.replace('"settled"', '"pending"')):
            with self.subTest(output=output):
                report = gate["read"](path)
                report["groups"][0]["tests"][0]["output"] = output
                write(path, report)
                with self.assertRaises(ValueError):
                    self.receipt()
                with self.assertRaises(ValueError):
                    self.replay()
        write(path, original)
        self.replay()

    def test_change_matrix_requires_the_reviewed_membership_and_two_cancelled_observers(self):
        path = self.root / "Linux" / "SharpLink.IntegrationTests-net10.0.tunit-report.json"
        report = gate["read"](path)
        first, second = report["groups"][0]["tests"]
        check = gate["check_change_matrix"]
        check(report)
        for tests in ([first], [second, second], [], [first, dict(second, methodName="Other")]):
            with self.subTest(tests=tests), self.assertRaises(ValueError):
                check(dict(groups=[dict(tests=tests)]))

        events = json.loads(first["output"].splitlines()[0].split(" ", 1)[1])
        error = dict(Type="OperationCanceledException", Cancelled=True, Code=None)
        events[-1:-1] = [dict(Step="observersStarting", Data=dict(ReferencesReleased=False)),
                         dict(Step="expectedError", Data=error),
                         dict(Step="waitCancelled", Data=dict(IsCanceled=True, GraceCompleted=False)),
                         dict(Step="expectedError", Data=error.copy()),
                         dict(Step="drainCancelled", Data=dict(IsCanceled=True, ReferencesReleased=False))]
        for i, event in enumerate(events, 1):
            event["Order"] = i
        first["output"] = "RPC_CHANGE_V1 " + json.dumps(events)
        # A row with no retirement cannot claim the observers of another row.
        with self.assertRaisesRegex(ValueError, "observer count"):
            check(report)

    def test_conditional_observers_are_determined_by_the_pinned_case_arguments(self):
        count = gate["CHANGE"]["expected_observers"]
        methods = ("FinishRolloutAtPublicationBarrier",
                   "InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection",
                   "CoordinatedPromotionAtPublicationBarrier")
        for number, args, expected in (
                (0, "False, discard, before, writer, implicit, False", 1),
                (0, "False, discard, before, writer, stamp, False", 0),
                (0, "False, discard, draining, stop, implicit, False", 1),
                (1, "False, False, stamp, before, same", 1),
                (1, "False, False, stamp, before, opposite", 0),
                (1, "False, False, implicit, before, opposite", 1),
                (2, "False, False, approval, writer", 0),
                (2, "False, False, before, writer", 1),
                (2, "False, False, published, cancel", 1),
                (2, "False, False, published, writer", 2),
                (2, "False, False, draining, stop", 2)):
            method = methods[number]
            with self.subTest(args=args):
                self.assertEqual(count(dict(methodName=method, displayName=f"{method}({args})")), expected)

    def test_promotion_joins_the_responder_before_settling(self):
        method = "CoordinatedPromotionAtPublicationBarrier"
        name = method + "(False, False, approval, stop)"
        epoch, owner, operation = (f"00000000-0000-0000-0000-{n:012d}" for n in (1, 2, 3))
        stamp = dict(PublisherEpoch=epoch, RegistrationId=owner, Revision=2)
        remote = dict(PublisherEpoch=owner, RegistrationId=epoch, Revision=2)
        rows = [("case", dict(TestId="case", DisplayName=name)),
                ("before", dict(phase="approval", interruption="stop")), ("local", stamp), ("remote", remote),
                ("approval", dict(stamp, OperationId=operation)), ("interrupt", "stop"),
                ("approved", remote), ("settled", {}), ("after", stamp)]

        def check(items):
            events = [dict(Order=i, Step=step, Data=data) for i, (step, data) in enumerate(items, 1)]
            gate["change_journal"](dict(methodName=method, displayName=name, id="case",
                                        output="RPC_CHANGE_V1 " + json.dumps(events)), "")

        check(rows)
        for events in (rows[:6] + rows[7:], rows[:6] + [rows[7], rows[6], rows[-1]],
                       rows[:6] + [("approved", stamp)] + rows[7:],
                       [rows[0], ("before", dict(phase="before", interruption="stop"))] + rows[2:4]
                       + [rows[5]] + rows[7:]):
            with self.assertRaises(ValueError):
                check(events)

    def test_changed_revision_invalid_contracts_or_impossible_retirement_fail_the_receipt(self):
        path = self.root / "Linux" / "SharpLink.IntegrationTests-net10.0.tunit-report.json"
        report = gate["read"](path)
        test = report["groups"][0]["tests"][0]
        epoch, owner, operation = (f"00000000-0000-0000-0000-{n:012d}" for n in (1, 2, 3))
        stamp = dict(PublisherEpoch=epoch, RegistrationId=owner, Revision=1)
        drain = dict(ReferencesReleased=True, Status="RanToCompletion", RemainingCalls=0, RemainingStreams=0)
        receipt = dict(OperationId=operation, RevisionStamp=stamp, AffectedContracts=[42], Retirement=drain)
        events = json.loads(test["output"].splitlines()[0].split(" ", 1)[1])
        events[3]["Data"] = receipt
        events[-1]["Data"] = receipt
        test["output"] = "RPC_CHANGE_V1 " + json.dumps(events)
        gate["check_change_matrix"](report)
        for changed in (dict(AffectedContracts=[False]), dict(AffectedContracts=[]),
                        dict(RevisionStamp=dict(stamp, Revision=2)), dict(OperationId=""),
                        dict(Retirement=dict(drain, RemainingCalls=-1)),
                        dict(Retirement=dict(drain, ReferencesReleased=1))):
            with self.subTest(changed=changed), self.assertRaises(ValueError):
                events[-1]["Data"] = dict(receipt, **changed)
                test["output"] = "RPC_CHANGE_V1 " + json.dumps(events)
                gate["check_change_matrix"](report)

    def test_service_drain_requires_ordered_observers_the_published_receipt_and_final_release(self):
        method = "SingleServiceChangeKeepsTheCommittedReceipt"
        test = dict(id="case", methodName=method, displayName=method + "(instance, True, stamp, published, cancel)")
        stamp = dict(PublisherEpoch="11111111-1111-1111-1111-111111111111",
                     RegistrationId="22222222-2222-2222-2222-222222222222", Revision=2)
        held = dict(RemainingCalls=1, RemainingStreams=1, ReferencesReleased=False, Status="WaitingForActivation")
        released = dict(RemainingCalls=0, RemainingStreams=0, ReferencesReleased=True, Status="RanToCompletion")
        receipt = dict(OperationId="33333333-3333-3333-3333-333333333333", RevisionStamp=stamp,
                       AffectedContracts=[42], Retirement=held)
        error = dict(Type="OperationCanceledException", Code=None, Cancelled=True)
        original = dict(receipt, OperationId="44444444-4444-4444-4444-444444444444",
                        RevisionStamp=dict(stamp, Revision=1), Retirement=released)
        withdrawal = dict(receipt, OperationId="55555555-5555-5555-5555-555555555555",
                          RevisionStamp=dict(stamp, Revision=3), Retirement=released)
        steps = [("case", dict(TestId=test["id"], DisplayName=test["displayName"])),
                 ("before", original["RevisionStamp"]), ("published", receipt), ("held", held), ("interrupt", "cancel"),
                 ("tryResult", receipt), ("writerA", receipt), ("observersStarting", held),
                 ("expectedError", error), ("waitCancelled", dict(IsCanceled=True, GraceCompleted=False)),
                 ("expectedError", error), ("drainCancelled", dict(IsCanceled=True, ReferencesReleased=False)),
                 ("observersCanceled", held), ("released", released), ("after", withdrawal["RevisionStamp"])]

        def check(rows):
            rows = rows[:2] + [("original", original)] + rows[2:-1] + [("finalWithdrawal", withdrawal), rows[-1]]
            events = [dict(Order=i, Step=name, Data=data) for i, (name, data) in enumerate(rows, 1)]
            gate["change_journal"](dict(test, output="RPC_CHANGE_V1 " + json.dumps(events)), "")

        check(steps)
        for change in (
            lambda s: s[:7] + s[13:],
            lambda s: s[:11] + s[12:-1] + [s[11], s[-1]],
            lambda s: s[:10] + [("expectedError", dict(error, Cancelled=False))] + s[11:],
            lambda s: s[:9] + [s[10], s[9]] + s[11:],
            lambda s: s[:3] + [("held", None)] + s[4:],
            lambda s: s[:5] + [("directResult", receipt)] + s[6:],
            lambda s: [(n, dict(d, RevisionStamp=dict(stamp, RegistrationId=stamp["PublisherEpoch"])))
                       if d is receipt else (n, d) for n, d in s],
            lambda s: s[:2] + [("published", None)] + s[3:],
            lambda s: s[:6] + [("writerA", dict(receipt, OperationId=stamp["PublisherEpoch"]))] + s[7:],
            lambda s: s[:3] + [s[13]] + s[4:13] + [s[3], s[-1]],
            lambda s: [(n, dict(d, AffectedContracts=[])) if d is receipt else (n, d) for n, d in s],
            lambda s: s[:9] + [("waitCancelled", dict(IsCanceled=True, GraceCompleted=True))] + s[10:],
            lambda s: s[:-2] + [("released", held), s[-1]],
        ):
            with self.subTest(change=change), self.assertRaises(ValueError):
                check(change(steps))

    def test_full_replay_requires_the_original_attempt_and_real_steps(self):
        self.replay()
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            self.replay(2)
        self.jobs[0]["steps"][0]["conclusion"] = "skipped"
        with self.assertRaisesRegex(ValueError, "unsuccessful"):
            self.replay()
        self.jobs[0]["steps"][0]["conclusion"] = "success"
        self.jobs[0]["started_at"] = "2027-01-16T08:00:00Z"
        with self.assertRaisesRegex(ValueError, "Stale"):
            self.replay()

    def test_replay_rechecks_raw_bytes_and_publications(self):
        body = self.report.read_bytes()
        self.report.write_bytes(body + b" ")
        with self.assertRaisesRegex(ValueError, "Mismatched"):
            self.replay()
        self.report.write_bytes(body)
        path = self.root / "Windows" / self.report.name
        write(path, dict(gate["read"](path), publicationGeneration=gate["read"](self.report)["publicationGeneration"]))
        write(path.parent / "receipt.json", self.receipt("Windows"))
        with self.assertRaisesRegex(ValueError, "reused"):
            self.replay()
        self.report.unlink()
        with self.assertRaisesRegex(ValueError, "one TUnit report"):
            self.replay()

    def test_missing_duplicate_substituted_or_changed_argument_in_discovery(self):
        original = gate["read"](self.listing)
        first, second = original["tests"]
        for rows in ([first], [first, first], [first, dict(second, uid=second["uid"] + "Replacement")],
                     [first, dict(second, displayName="Read(33)")]):
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                write(self.listing, dict(original, tests=rows))
                self.receipt()
        write(self.listing, dict(original, tests=[second, first]))
        self.receipt()

    def test_green_summary_cannot_hide_missing_extra_or_skipped_cases_and_false_traces(self):
        for change in (
            lambda r, t: t.pop(),
            lambda r, t: t.append(t[0]),
            lambda r, t: t[1].update(t[0]),
            lambda r, t: t[0].update(id="other"),
            lambda r, t: t[0].update(displayName="Read(7)"),
            lambda r, t: t[0].update(status="skipped"),
            lambda r, t: t[0].update(status="error"),
            lambda r, t: t[0].update(status="flaky"),
            lambda r, t: r["summary"].update(skipped=1),
            lambda r, t: r.update(unobservedTaskExceptions=[{"message": "lost task"}]),
            lambda r, t: r["groups"][0]["summary"].update(failed=1),
            lambda r, t: r["spans"].clear(),
            lambda r, t: r["spans"].pop(),
            lambda r, t: r["spans"][0]["tags"][2].update(value="fail"),
            lambda r, t: r["spans"][1].update(status="Error"),
            lambda r, t: r.update(commitSha="b" * 40),
            lambda r, t: r.update(runtimeVersion=".NET 11.0.0"),
            lambda r, t: r.update(operatingSystem="Microsoft Windows 11"),
        ):
            with self.subTest(line=change.__code__.co_firstlineno), self.assertRaises(ValueError):
                _, report = fixture(SUITE, 3, "Ubuntu 24.04")
                change(report, report["groups"][0]["tests"])
                write(self.report, report)
                self.receipt()

    def test_gate_discovers_checks_archives_and_retrieves_same_attempt(self):
        workflow = (ROOT / ".github/workflows/release-gate.yml").read_text(encoding="utf-8")
        job = workflow.split("\n  matrix-build-test:\n")[1].split("\n  aot-smoke:")[0]
        for name in gate["SUITES"].values():
            step = job.index(f"      - name: {name}\n")
            self.assertLess(job.index("eng/release_tests.py discover"), step)
            self.assertLess(step, job.index("eng/release_tests.py check"))
        self.assertEqual(job.count('--results-directory "${{ github.workspace }}/artifacts/test-results/'), 5)
        self.assertIn("Preserve test discovery and raw results\n        if: always()", job)
        self.assertIn("tunit-${{ runner.os }}-${{ github.run_id }}-${{ github.run_attempt }}", job)
        self.assertIn('gh run download "$id" -R "$GITHUB_REPOSITORY" -n "tunit-$platform-$id-$attempt"', workflow)
        self.assertNotIn("continue-on-error", job)
