"""Offline, side-effect-free controls for rehearsal, selection and partial publication."""

from io import BytesIO
import json
from pathlib import Path
import re
import runpy
import subprocess
import sys
import textwrap
import tempfile
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[2]
gate = runpy.run_path(str(ROOT / "eng/release_promotion.py"))
with patch.object(sys, "path", [str(ROOT / "eng"), *sys.path]):
    rehearsal = runpy.run_path(str(ROOT / "eng/rehearse-package-batch.py"))
SHA = "a" * 40


def memory_fixture(length=3600):
    """Small synthetic full GC series for the offline evidence validator."""
    samples = [dict(ElapsedSeconds=i, FullGcIndex=2 + i, RetainedBytes=1000,
                    GcHeapSizeBytes=1200, GcFragmentedBytes=200, TotalMemoryEstimateBytes=-24)
               for i in range(0, length + 1, 600)]
    return dict(CheckpointIntervalSeconds=600, MemorySamples=samples, RetainedMemoryStart=1000,
                RetainedMemoryEnd=1000, RetainedMemoryGrowthPercent=0,
                LastSixHoursRetainedMemoryGrowthPercent=None if length < 21600 else 0)


class ChaosMemoryTests(unittest.TestCase):
    verify = staticmethod(runpy.run_path(str(ROOT / "eng/check_chaos_memory.py"))["check"])

    def test_live_estimate_is_not_a_post_gc_measurement(self):
        report = dict(ActualElapsedSeconds=3600, **memory_fixture())
        self.verify(report)
        for field, change in (("RetainedBytes", -24), ("RetainedBytes", 1001), ("GcFragmentedBytes", -1),
                              ("GcHeapSizeBytes", 0), ("FullGcIndex", 2), ("ElapsedSeconds", float("nan"))):
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "chaos memory"):
                other = dict(ActualElapsedSeconds=3600, **memory_fixture())
                other["MemorySamples"][1][field] = change
                self.verify(other)
        for change in (dict(ActualElapsedSeconds=3601), dict(MemorySamples=report["MemorySamples"][::6]),
                       dict(RetainedMemoryGrowthPercent=10), dict(LastSixHoursRetainedMemoryGrowthPercent=0)):
            with self.assertRaisesRegex(ValueError, "chaos memory"):
                self.verify(report | change)

    def test_six_hour_threshold_still_applies(self):
        report = dict(ActualElapsedSeconds=21600, **memory_fixture(21600))
        for growth in (5, 6):
            size = 1000 + growth * 10
            report["MemorySamples"][-1].update(GcHeapSizeBytes=size+200, RetainedBytes=size)
            report.update(RetainedMemoryEnd=size, RetainedMemoryGrowthPercent=growth,
                          LastSixHoursRetainedMemoryGrowthPercent=growth)
            if growth == 5:
                self.verify(report)
            else:
                with self.assertRaisesRegex(ValueError, "six-hour growth"):
                    self.verify(report)


class ReleaseWiringTests(unittest.TestCase):
    workflow = (ROOT / ".github/workflows/release-gate.yml").read_text(encoding="utf-8")

    def check_wiring(self, workflow):
        # Keep the check executable on the stock Linux runner without adding
        # a YAML dependency. Anchor every field to its own job and indentation.
        source = workflow.split("\njobs:\n", 1)
        self.assertEqual(len(source), 2)
        self.assertIn("options: [verify, rehearse, promote]\n        default: verify", source[0])
        blocks = re.findall(r"(?ms)^  ([a-z0-9-]+):\n(.*?)(?=^  [a-z0-9-]+:|\Z)", source[1])
        jobs = dict(blocks)
        self.assertEqual(len(jobs), len(blocks))

        def field(job, key):
            matches = re.findall(rf"(?m)^    {key}: ([^\n]+(?:\n      [^ \n][^\n]*)*)", jobs.get(job, ""))
            self.assertEqual(len(matches), 1, f"Missing or ambiguous {job}.{key}")
            return " ".join(matches[0].removeprefix(">-").split())

        verify = "github.event_name != 'workflow_dispatch' || inputs.operation == 'verify'"
        self.assertEqual(field("codec-mobile-evidence", "if"), verify)
        self.assertEqual(field("codec-mobile-evidence", "uses"),
                         "./.github/workflows/codec-mobile-compatibility.yml")
        self.assertNotIn("continue-on-error:", jobs["codec-mobile-evidence"])
        summary = field("release-summary", "needs").strip("[]").split(", ")
        self.assertIn("codec-mobile-evidence", summary)
        self.assertEqual(field("release-summary", "if"), "${{ always() && (" + verify + ") }}")
        self.assertIn("if job['result'] != 'success'", jobs["release-summary"])
        self.assertIn("if not results or failed:", jobs["release-summary"])
        self.assertIn("raise SystemExit", jobs["release-summary"])
        self.assertEqual(field("pack", "if"), verify)
        self.assertIn('eng/rehearse-package-batch.py --commit "$GITHUB_SHA"', jobs["pack"])
        self.assertIn('--hashes "$RUNNER_TEMP/pack-origin/packages.sha256" --cli-sha256 "$CLI_SHA256"', jobs["pack"])
        self.assertLess(jobs["pack"].index("eng/rehearse-package-batch.py"), jobs["pack"].index("release_promotion.py seal"))
        self.assertEqual(field("retrieve-evidence", "if"),
                         "github.event_name == 'workflow_dispatch' && "
                         "(inputs.operation == 'rehearse' || inputs.operation == 'promote')")
        self.assertEqual(field("promotion-review", "needs"), "retrieve-evidence")
        self.assertEqual(field("publish-nuget", "needs"), "promotion-review")
        self.assertEqual(field("publish-nuget", "environment"), "release")
        self.assertEqual(field("publish-nuget", "if"),
                         "success() && github.event_name == 'workflow_dispatch' && inputs.operation == 'promote' && "
                         "github.ref == 'refs/heads/main' && github.ref_protected && github.workflow_sha == github.sha && "
                         "github.run_attempt == 1 && github.actor == github.triggering_actor && "
                         "needs.promotion-review.outputs.missing == 'true'")
        self.assertIn("eng/release_promotion.py audit", jobs["promotion-review"])
        for name, job in jobs.items():
            if name != "publish-nuget":
                for token in ("NuGet/login", "nuget push", "id-token: write", "secrets.NUGET_USER"):
                    self.assertNotIn(token, job, name)

    def test_mobile_and_publication_barriers(self):
        self.check_wiring(self.workflow)
        self.assertIn(("codec-mobile-evidence / android", ""), gate["cells"]("validation"))
        self.assertIn(("codec-mobile-evidence / ios-coreclr", "ios-simulator-arm64"), gate["cells"]("validation"))

    def test_offline_batch_uses_original_digests_and_has_no_publication_step(self):
        workflow = (ROOT / ".github/workflows/v5-packages.yml").read_text(encoding="utf-8")
        job = workflow.split("\n  packages:\n", 1)[1].split("\n  packaged-quic-windows:\n", 1)[0]
        self.assertIn("permissions:\n  contents: read", workflow)
        self.assertIn('CLI_SHA256: ${{ steps.cli.outputs.sha256 }}', job)
        self.assertIn('--hashes artifacts/public-api/packages.sha256 --cli-sha256 "$CLI_SHA256"', job)
        self.assertIn('eng/rehearse-package-batch.py --commit "$GITHUB_SHA"', job)
        self.assertIn("path: artifacts/offline-rehearsal.json", job)
        self.assertLess(job.index("> artifacts/public-api/packages.sha256"), job.index("eng/rehearse-package-batch.py"))
        self.assertLess(job.index("uses: ./.github/actions/verify-cli"), job.index("eng/rehearse-package-batch.py"))
        for forbidden in ("nuget push", "NuGet/login", "id-token: write", "secrets.NUGET_USER",
                          "release_promotion.py seal", "release_promotion.py audit"):
            self.assertNotIn(forbidden, workflow)

    def test_offline_process_rejects_network_and_children_and_separates_job_identity(self):
        for event in ("socket.connect", "socket.getaddrinfo", "subprocess.Popen", "os.exec", "os.posix_spawn",
                      "os.system", "os.spawn"):
            with self.subTest(event=event), self.assertRaisesRegex(RuntimeError, "Offline rehearsal"):
                rehearsal["offline_only"](event, ())
        local = rehearsal["provenance"](SHA, {})
        self.assertEqual(local["kind"], "local")
        self.assertNotIn("runId", local)
        self.assertNotIn("runAttempt", local)
        env = dict(GITHUB_ACTIONS="true", GITHUB_SHA=SHA, GITHUB_RUN_ID="24", GITHUB_RUN_ATTEMPT="2",
                   GITHUB_WORKFLOW_REF="v5-packages.yml", GITHUB_JOB="packages")
        origin = rehearsal["provenance"](SHA, env)
        self.assertEqual((origin["runId"], origin["runAttempt"]), ("24", "2"))
        for changed in (dict(GITHUB_SHA="b" * 40), dict(GITHUB_RUN_ID=""), dict(GITHUB_RUN_ATTEMPT="0")):
            with self.subTest(changed=changed), self.assertRaises(ValueError):
                rehearsal["provenance"](SHA, {**env, **changed})

    def test_skip_direct_push_and_missing_approval_mutations_fail(self):
        for before, after in (
            ("codec-compatibility, codec-mobile-evidence,", "codec-compatibility,"),
            ("uses: ./.github/workflows/codec-mobile-compatibility.yml", "uses: ./another.yml"),
            ("codec-mobile-evidence:\n    if: ", "codec-mobile-evidence:\n    if: false && "),
            ("job['result'] != 'success'", "job['result'] == 'failure'"),
            ("default: verify", "default: promote"),
            ("eng/rehearse-package-batch.py", "eng/verify-package-batch.py"),
            ("needs: promotion-review", "needs: pack"),
            ("success() && github.event_name == 'workflow_dispatch'", "success() && github.event_name == 'push'"),
            ("inputs.operation == 'promote' &&\n      github.ref", "true &&\n      github.ref"),
            ("github.ref_protected &&", "true &&"),
            ("github.run_attempt == 1 &&", ""),
            ("environment: release", "environment: unprotected"),
            ("needs.promotion-review.outputs.missing == 'true'", "true"),
            ("actions: read", "actions: read\n      id-token: write"),
        ):
            self.assertIn(before, self.workflow)
            with self.subTest(mutation=before), self.assertRaises(AssertionError):
                self.check_wiring(self.workflow.replace(before, after))


class PromotionTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def test_validation_never_logs_in_and_approved_promotion_never_builds(self):
        workflow = (ROOT / ".github/workflows/release-gate.yml").read_text()
        verify, inspect = workflow.split("  retrieve-evidence:\n", 1)
        inspect, publish = inspect.split("  publish-nuget:\n", 1)
        self.assertIn("default: verify", verify)
        self.assertIn("operation == 'verify'", verify)
        self.assertIn("frozen-${{ github.run_id }}-${{ github.run_attempt }}", verify)
        self.assertIn("actions: read", inspect)
        self.assertIn("inputs.operation == 'rehearse'", inspect)
        for term in ("NuGet/login", "id-token: write", "nuget push", "secrets.NUGET_USER"):
            self.assertNotIn(term, verify + inspect)
        for term in ("dotnet pack", "dotnet build", "--skip-duplicate"):
            self.assertNotIn(term, inspect + publish)
        for term in ("environment: release", "github.ref_protected", "inputs.operation == 'promote'",
                     "github.event_name == 'workflow_dispatch'", "needs.promotion-review.outputs.missing == 'true'"):
            self.assertIn(term, publish)
        self.assertLess(publish.index("release_promotion.py audit"), publish.index("NuGet/login"))
        self.assertLess(publish.index("NuGet/login"), publish.index("nuget push"))
        self.assertGreater(publish.index("release_promotion.py confirm"), publish.index("nuget push"))
        self.assertEqual(workflow.count("id-token: write"), 1)
        self.assertIn('symbols="${archive%.nupkg}.snupkg"', publish)
        self.assertIn('if grep -Fxq "nuget/$archive" artifacts/missing.txt; then\n'
                      '              dotnet nuget push "artifacts/nuget/$archive" --no-symbols ', publish)
        self.assertIn('fi\n            if grep -Fxq "nuget/$symbols" artifacts/missing.txt; then\n'
                      '              dotnet nuget push "artifacts/nuget/$symbols" ', publish)

    def test_prerelease_wrong_version_and_wrong_commit_cannot_be_promoted(self):
        gate["stable"]("5.0.0", SHA)
        for version, commit in (("5.0.0-rc.1", SHA), ("5.0.1", SHA), ("4.1.0", SHA), ("5.0.0", SHA[:7])):
            with self.subTest(version=version, commit=commit), self.assertRaises(ValueError):
                gate["stable"](version, commit)
        with self.assertRaisesRegex(ValueError, "closure mismatch"):
            (self.root / "nuget").mkdir()
            gate["batch"](self.root, "5.0.0", SHA, 1, 1, "a" * 64)

    def test_local_inventory_cannot_replace_the_tag_run_identity(self):
        for run, attempt in (("", ""), ("local", 1), (1, 0), (1, "2a")):
            with self.subTest(run=run, attempt=attempt), self.assertRaisesRegex(ValueError, "Missing validation run"):
                gate["batch"](self.root, "5.0.0", SHA, run, attempt, "a" * 64)

    def test_promotion_reconciles_the_archived_summary_before_accepting_full_measurements(self):
        # Stub raw collection replay only. Exercise the same summary check as compare.py check.
        with patch.object(sys, "path", sys.path.copy()):
            paired = runpy.run_path(str(ROOT / "eng/perf/v5/compare.py"))
        observed = dict(candidate=SHA, profile="full", status="Measured", skipped=[])
        path = self.root / "summary.json"
        with patch.object(runpy, "run_path", return_value=paired), \
                patch.dict(paired["check"].__globals__, review=lambda _: observed):
            with self.assertRaises(FileNotFoundError):
                gate["paired_performance"](self.root, SHA)
            gate["write"](path, dict(observed, status="Review"))
            with self.assertRaisesRegex(ValueError, "summary differs"):
                gate["paired_performance"](self.root, SHA)
            gate["write"](path, observed)
            self.assertEqual(gate["paired_performance"](self.root, SHA), observed)
            for change in (dict(status="Review"), dict(profile="smoke"), dict(skipped=["idle"]),
                           dict(candidate="b" * 40)):
                with self.subTest(change=change), patch.dict(observed, change):
                    gate["write"](path, observed)
                    with self.assertRaisesRegex(ValueError, "Full v3.3.0"):
                        gate["paired_performance"](self.root, SHA)

    def test_only_the_successful_attempt_of_the_selected_tag_may_supply_evidence(self):
        repo = dict(full_name="SunSi12138/SharpLink")
        run = dict(repository=repo, head_repository=repo, id=34, run_attempt=2, status="completed",
                   conclusion="success", event="push", head_branch="v5.0.0",
                   path=".github/workflows/release-gate.yml", head_sha=SHA)
        job = dict(run_id=34, run_attempt=2, head_sha=SHA)

        def verify(meta, row, total=1):
            gate["write"](self.root / "validation.json", meta)
            gate["write"](self.root / "validation-jobs.json", [dict(total_count=total, jobs=[row])])
            gate["verify_run"](self.root, "validation", "34", SHA, "5.0.0")

        verify(run, job)
        for entry in (dict(conclusion="failure"), dict(head_sha="b" * 40), dict(id=35), dict(head_branch="dev"),
                      dict(event="pull_request"), dict(path=".github/workflows/nightly.yml"), dict(run_attempt=3)):
            with self.subTest(entry=entry), self.assertRaises(ValueError):
                verify({**run, **entry}, job)
        with self.assertRaises(ValueError):
            verify(run, job, total=2)

    def test_only_a_measured_older_xcode_version_takes_the_exception_path(self):
        workflow = (ROOT / ".github/workflows/codec-mobile-compatibility.yml").read_text(encoding="utf-8")
        step = workflow.split("- name: Inspect the installed Xcode version\n", 1)[1]
        source, following = step.split("<<'PY'\n", 1)[1].split("\n          PY\n", 1)
        self.assertTrue(following.lstrip().startswith(
            "- name: Require Xcode 27.2 for the GA iOS workload\n        if: steps.xcode.outputs.supported == 'false'\n"))
        for version, supported in (("26.6", False), ("27.1.99", False), ("27.2", True), ("27.3.1", True),
                                   ("28", True), ("27.x", None), ("", None)):
            with self.subTest(version=version):
                result = subprocess.run([sys.executable, "-", version], input=textwrap.dedent(source),
                                        text=True, capture_output=True)
                if supported is None:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertEqual(result.stdout, "")
                else:
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(result.stdout, "supported=" + str(supported).lower() + "\n")

    def test_intel_simulator_exception_needs_an_actual_xcode_prerequisite_failure(self):
        name = "codec-mobile-evidence / ios-coreclr (ios-simulator-x64, macos-26-intel, iossimulator-x64, true)"
        inspection = dict(name="Inspect the installed Xcode version", conclusion="success")
        prerequisite = dict(name="Require Xcode 27.2 for the GA iOS workload", conclusion="failure")
        test = dict(name="Validate iOS CoreCLR semantic evidence", conclusion="failure")

        def cell(jobs):
            return next(row for row in gate["matrix"]("validation", jobs) if row["axis"] == "ios-simulator-x64")

        missing = cell([])
        self.assertEqual(missing["status"], "Missing")
        for conclusion, steps, expected in (
                ("failure", [inspection, prerequisite], "Unsupported"), ("failure", [test], "Failed"),
                ("failure", [prerequisite], "Failed"), ("failure", [dict(inspection, conclusion="failure")], "Failed"),
                ("failure", [inspection, prerequisite, test], "Failed"), ("failure", [], "Failed"),
                ("success", [], "Passed"), ("skipped", [], "Skipped"), ("cancelled", [], "Failed")):
            report = cell([dict(name=name, conclusion=conclusion, steps=steps)])
            self.assertEqual(report["status"], expected)
            self.assertEqual(report["conclusion"], conclusion)
        job = dict(name=name, conclusion="failure", steps=[inspection, prerequisite])
        self.assertEqual(cell([job, job])["status"], "Duplicate")
        other = dict(job, name=name.replace("macos-26-intel", "unexpected"))
        self.assertEqual(cell([other])["status"], "Failed")

    def test_each_matrix_cell_must_be_present_once_and_successful(self):
        for label in ("validation", "soak", "performance"):
            jobs = [dict(name=f"{name} ({axis})" if axis else name, conclusion="success")
                    for name, axis in gate["cells"](label)]

            def first(rows):
                return gate["matrix"](label, rows)[0]["status"]

            self.assertTrue(all(r["status"] in ("Passed", "Unsupported") for r in gate["matrix"](label, jobs)))
            self.assertEqual(first(jobs[1:]), "Missing")
            self.assertEqual(first(jobs + [jobs[0]]), "Duplicate")
            for conclusion, expected in (("skipped", "Skipped"), ("failure", "Failed"), ("cancelled", "Failed")):
                jobs[0]["conclusion"] = conclusion
                self.assertEqual(first(jobs), expected)

    def test_required_continuous_soak_and_live_consumer_cells(self):
        self.assertIn(("node-1h", ""), gate["cells"]("soak"))
        for os in ("ubuntu-24.04", "windows-2025"):
            for tfm in ("net10.0", "net11.0"):
                self.assertIn(("v5-consumers", f"{os}, {tfm}"), gate["cells"]("validation"))
        for label, name in (("soak", "node-1h"), ("validation", "v5-consumers")):
            rows = gate["matrix"](label, [dict(name=name, conclusion="skipped")])
            required = [r for r in rows if r["name"] == name]
            self.assertTrue(required)
            self.assertTrue(all(r["status"] in ("Missing", "Skipped") and not r.get("optional") for r in required))

    def test_repeat_is_empty_and_partial_plan_only_retries_missing_packages(self):
        files = []
        for directory, name in (("nuget", "SharpLink.Core"), ("cli", "SharpLink.Cli")):
            folder = self.root / directory
            folder.mkdir()
            path = folder / f"{name}.5.0.0.nupkg"
            path.write_bytes(name.encode())
            files.append(dict(id=name, file=path.name, kind="tool" if directory == "cli" else "library",
                              sha256=gate["digest"](path)))
        manifest = dict(version="5.0.0", files=files)
        for published in range(3):
            existing = {item["id"] for item in files[:published]}
            decisions = gate["plan"](self.root, manifest, lambda item, *_: "c" * 64 if item["id"] in existing else None)
            self.assertEqual([d["action"] for d in decisions], ["present"] * published + ["missing"] * (2 - published))
        path.write_bytes(b"different bytes")
        with self.assertRaisesRegex(ValueError, "Changed archive"):
            gate["plan"](self.root, manifest, lambda *_: None)

    def test_duplicate_requires_identical_logical_files_and_a_repository_signature(self):
        original = self.root / "original"
        remote = self.root / "remote"
        with ZipFile(original, "w") as z:
            z.writestr("package.nuspec", b"trusted")
        for content, signed in ((b"trusted", True), (b"trusted", False), (b"changed", True)):
            with ZipFile(remote, "w") as z:
                z.writestr("package.nuspec", content)
                if signed:
                    z.writestr(".signature.p7s", b"fixture")
            if content == b"trusted" and signed:
                gate["same_contents"](original, remote)
            else:
                with self.assertRaises(ValueError):
                    gate["same_contents"](original, remote)

    def test_missing_only_symbols_blocks_confirmation_and_retries_only_the_symbols(self):
        folder = self.root / "nuget"
        folder.mkdir()
        files = []
        for kind, ext in (("library", "nupkg"), ("symbols", "snupkg")):
            path = folder / f"SharpLink.Core.5.0.0.{ext}"
            path.write_bytes(kind.encode())
            files.append(dict(id="SharpLink.Core", file=path.name, kind=kind, sha256=gate["digest"](path)))
        manifest = dict(version="5.0.0", files=files)
        observed = {"library": "c" * 64}
        plan = gate["plan"]

        def offline_plan(root, frozen):
            return plan(root, frozen, lambda item, *_: observed.get(item["kind"]))

        def run(command):
            main = gate["main"]
            with patch.dict(main.__globals__, verify_evidence=lambda *_: manifest, plan=offline_plan), \
                    patch("sys.argv", ["release_promotion.py", command, "--root", str(self.root)]), \
                    patch("builtins.print"):
                main()

        run("audit")
        self.assertEqual((self.root / "missing.txt").read_text(), f"nuget/{path.name}\n")
        with self.assertRaisesRegex(ValueError, "snupkg"):
            run("confirm")
        observed["symbols"] = files[1]["sha256"]
        run("confirm")
        receipts = gate["read"](self.root / "confirm.json")
        self.assertEqual(receipts[0]["signedSha256"], observed["library"])
        self.assertEqual(receipts[1]["symbolSha256"], observed["symbols"])
        self.assertNotIn("signedSha256", receipts[1])
        path.write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "Changed archive"):
            run("audit")

    def test_published_symbols_must_match_the_frozen_archive_exactly(self):
        fetch = gate["published_copy"]
        url = "https://globalcdn.nuget.org/symbol-packages/sharplink.core.5.0.0.snupkg"
        path = self.root / "SharpLink.Core.5.0.0.snupkg"
        path.write_bytes(b"pinned symbols")
        item = dict(kind="symbols", id="SharpLink.Core", sha256=gate["digest"](path))
        for content in (path.read_bytes(), b"changed", None):
            def stub(location, **kwargs):
                self.assertEqual(location, url)
                if content is None:
                    raise HTTPError(location, 404, "offline control", {}, None)
                stream = BytesIO(content)
                stream.status, stream.url = 200, location
                return stream
            with self.subTest(content=content), patch.dict(fetch.__globals__, urlopen=stub):
                if content == b"changed":
                    with self.assertRaisesRegex(ValueError, "Published symbols differ"):
                        fetch(item, "5.0.0", path)
                else:
                    self.assertEqual(fetch(item, "5.0.0", path), item["sha256"] if content else None)
        with self.assertRaisesRegex(ValueError, "identity"):
            fetch(item, "5.0.1", path)

    def test_only_the_exact_missing_url_can_return_missing(self):
        url = "https://api.nuget.org/v3-flatcontainer/sharplink.core/5.0.0/sharplink.core.5.0.0.nupkg"
        fetch = gate["published_copy"]
        for code, where in ((404, url), (403, url), (500, url), (404, url + "-other")):
            def stub(*_, **kwargs):
                raise HTTPError(where, code, "offline control", {}, None)
            with patch.dict(fetch.__globals__, urlopen=stub):
                args = ({"id": "SharpLink.Core"}, "5.0.0", Path("SharpLink.Core.5.0.0.nupkg"))
                if code == 404 and where == url:
                    self.assertIsNone(fetch(*args))
                else:
                    with self.assertRaises(HTTPError):
                        fetch(*args)

    def test_different_process_slices_cannot_count_as_one_continuous_hour(self):
        verify = gate["validate_soak"]
        memory = dict(managed=80, rss=100, handles=51, threads=4)
        idle = dict(Active=0, Queued=0, IdentityPartitions=0, DroppedNotifications=0)
        report = dict(commit=SHA, run="1", attempt="2", status="Passed", mode="single-process", pid=123,
                      seconds=3600, cycles=3, rotations=3, disconnects=3, callbacks=3, unsubscribes=3,
                      workSeconds=3600, overheadSeconds=0, serverState="Stopped", callerState="Stopped",
                      serverAdmission=idle, callerAdmission=idle,
                      callbackDrains=3, confirmedUnsubscribes=3, leaseObservations=6, completedSessions=6,
                      duplex=3, errors=0, sessions=0, leases=0, lastUnreleased=None,
                      failure=None, before=memory, after={**memory, "rss": 108})
        verify(report, 1, 2, SHA)
        for change in (dict(seconds=3599.999), dict(seconds=float("inf")), dict(mode="segmented"), dict(disconnects=0), dict(leases=1),
                       dict(workSeconds=3599.999, overheadSeconds=0.001), dict(workSeconds=None),
                       dict(seconds=5400, workSeconds=3599, overheadSeconds=1801),
                       dict(workSeconds=3601, overheadSeconds=-1), dict(overheadSeconds=1),
                       dict(serverState="Stopping"), dict(callerState=None),
                       dict(serverAdmission={**idle, "Queued": 1}), dict(callerAdmission={**idle, "Active": 1}),
                       dict(callbackDrains=2), dict(confirmedUnsubscribes=2), dict(leaseObservations=0),
                       dict(lastUnreleased="plugin"), dict(sessions=1), dict(unsubscribes=0), dict(errors=1), dict(duplex=4),
                       dict(completedSessions=5), dict(completedSessions=7), dict(failure="unexpected exception"),
                       dict(before=dict(rss=1)), dict(after={**memory, "threads": 0}),
                       dict(after={**memory, "rss": float("inf")})):
            with self.subTest(change=change), self.assertRaises(ValueError):
                verify({**report, **change}, 1, 2, SHA)

    def test_short_probe_replays_actual_work_but_never_qualifies_for_rc(self):
        identity = dict(commit=SHA, run="12", attempt="3", pid=678)
        idle, tick = gate["IDLE_ADMISSION"], gate["TICKS_PER_SECOND"]
        memory = dict(managed=80, rss=200, handles=51, threads=4)
        delta = dict.fromkeys(memory, 0)
        rows = [dict(**identity, cycles=i, callbackDrains=i, completedSessions=2 * i, sessions=0, leases=0,
                     serverAdmission=idle, callerAdmission=idle, collectibleAlive=False,
                     seconds=5 * i, callbacks=i, confirmedUnsubscribes=i, duplex=i,
                     workStartTicks=(5 * i - 4) * tick, workEndTicks=(5 * i - 1) * tick,
                     workSeconds=3 * i, overheadSeconds=2 * i, memory=memory) for i in range(1, 5)]
        report = dict(rows[-1], status="Passed", mode="single-process", rotations=4, disconnects=4, errors=0,
                      serverState="Stopped", callerState="Stopped", lastUnreleased=None, failure=None,
                      leaseObservations=8, unsubscribes=4, before=memory, after=memory,
                      firstIdle=memory, checkpointPeak=memory, afterMinusBefore=delta,
                      afterMinusFirstIdle=delta, afterMinusPeak=delta)

        def check(records, **change):
            gate["write"](self.root / "final.json", {**report, **change})
            (self.root / "checkpoints.jsonl").write_text("".join(json.dumps(r) + "\n" for r in records))
            gate["short_probe"](self.root, "12", "3", SHA)

        check(rows)
        with self.assertRaises(ValueError):
            gate["node_soak"](self.root, "12", "3", SHA)
        for change in (dict(workSeconds=9, overheadSeconds=11), dict(workSeconds=13, overheadSeconds=7),
                       dict(run="11"), dict(callerState="Starting"), dict(seconds=3600, overheadSeconds=3588)):
            with self.subTest(change=change), self.assertRaises(ValueError):
                check(rows, **change)
        for change in (dict(workStartTicks=tick + 1), dict(sessions=1), dict(pid=679), dict(overheadSeconds=1)):
            with self.subTest(change=change), self.assertRaises(ValueError):
                check([dict(rows[0], **change), *rows[1:]])

    def test_every_rotation_must_be_from_the_same_run_attempt_and_process(self):
        identity = dict(commit=SHA, run="12", attempt="3", pid=678)
        idle = dict(Active=0, Queued=0, IdentityPartitions=0, DroppedNotifications=0)
        tick = 10_000_000
        memory = dict(managed=80, rss=200, handles=51, threads=4)
        report = dict(**identity, seconds=127, cycles=2, callbacks=9, confirmedUnsubscribes=9, duplex=9,
                      workSeconds=120, overheadSeconds=7, firstIdle=memory, checkpointPeak={**memory, "managed": 90},
                      before={**memory, "rss": 120}, after={**memory, "threads": 3},
                      afterMinusBefore=dict(managed=0, rss=80, handles=0, threads=-1),
                      afterMinusFirstIdle=dict(managed=0, rss=0, handles=0, threads=-1),
                      afterMinusPeak=dict(managed=-10, rss=0, handles=0, threads=-1))
        first = dict(**identity, cycles=1, callbackDrains=1, completedSessions=2, sessions=0, leases=0,
                     serverAdmission=idle, callerAdmission=idle, collectibleAlive=False,
                     seconds=63, callbacks=4, confirmedUnsubscribes=4, duplex=4,
                     workStartTicks=tick, workEndTicks=61 * tick, workSeconds=60, overheadSeconds=3, memory=memory)
        last = dict(first, cycles=2, callbacks=9, confirmedUnsubscribes=9, duplex=9, callbackDrains=2,
                    completedSessions=4, seconds=126, workStartTicks=64 * tick, workEndTicks=124 * tick,
                    workSeconds=120, overheadSeconds=6, memory={**memory, "managed": 90, "rss": 180})

        def check(*rows):
            (self.root / "checkpoints.jsonl").write_text("".join(json.dumps(row) + "\n" for row in rows))
            gate["validate_checkpoints"](self.root, report)

        check(first, last)
        for change in (dict(workSeconds=121, overheadSeconds=6), dict(firstIdle=last["memory"]),
                       dict(checkpointPeak=last["memory"]), dict(afterMinusBefore=None),
                       dict(afterMinusFirstIdle=report["afterMinusPeak"]), dict(afterMinusPeak=memory)):
            with self.subTest(change=change), self.assertRaises(ValueError):
                gate["validate_checkpoints"](self.root, report | change)
        report["seconds"] = 3600
        with self.assertRaises(ValueError):
            check(first, {**last, "seconds": 3600})
        with self.assertRaises(ValueError):
            check(first, last)
        report["seconds"] = 127
        for rows in ((), (first,), (last,), (last, first), (first, first, last)):
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                check(*rows)
        for change in (dict(pid=679), dict(run="11"), dict(attempt="2"), dict(commit="f" * 40),
                       dict(leases=1), dict(sessions=1), dict(completedSessions=2), dict(callbackDrains=1),
                       dict(seconds=float("nan")), dict(seconds=63), dict(seconds=128),
                       dict(workStartTicks=None), dict(workEndTicks=124 * tick - 1),
                       dict(workStartTicks=62 * tick, workEndTicks=122 * tick),
                       dict(workStartTicks=67 * tick, workEndTicks=127 * tick),
                       dict(workSeconds=121), dict(overheadSeconds=5),
                       dict(collectibleAlive=True), dict(serverAdmission={**idle, "Active": 1}),
                       dict(callerAdmission={**idle, "IdentityPartitions": 1}),
                       dict(callbacks=10, duplex=10, confirmedUnsubscribes=10),
                       dict(confirmedUnsubscribes=2), dict(duplex=0), dict(memory={**last["memory"], "rss": 0})):
            with self.subTest(change=change), self.assertRaises(ValueError):
                check(first, {**last, **change})

    def test_node_hour_excludes_setup_and_drain_even_when_all_rotations_succeeded(self):
        identity = dict(commit=SHA, run="12", attempt="3", pid=678)
        idle = dict(Active=0, Queued=0, IdentityPartitions=0, DroppedNotifications=0)
        memory = dict(managed=80, rss=200, handles=51, threads=4)
        zero = dict.fromkeys(memory, 0)
        rows = []
        for i in range(1, 61):
            # Each successful rotation spends 10 s on setup, 60 s on work and 20 s on cleanup.
            row = dict(**identity, cycles=i, callbackDrains=i, completedSessions=2 * i, sessions=0, leases=0,
                       serverAdmission=idle, callerAdmission=idle, seconds=i * 90, workSeconds=i * 60,
                       overheadSeconds=i * 30, callbacks=i, confirmedUnsubscribes=i, duplex=i)
            rows.append(dict(**row, workStartTicks=(i * 90 - 80) * 10_000_000, workEndTicks=(i * 90 - 20) * 10_000_000,
                             collectibleAlive=False, memory=memory))
            if i not in (40, 60):
                continue
            report = dict(**row, status="Passed", mode="single-process", rotations=i, disconnects=i, unsubscribes=i,
                          leaseObservations=2 * i, errors=0, failure=None, lastUnreleased=None, serverState="Stopped",
                          callerState="Stopped", before=memory, after=memory, firstIdle=memory, checkpointPeak=memory,
                          afterMinusBefore=zero, afterMinusFirstIdle=zero, afterMinusPeak=zero)
            gate["write"](self.root / "final.json", report)
            (self.root / "checkpoints.jsonl").write_text("".join(json.dumps(r) + "\n" for r in rows))
            if i == 40:
                with self.assertRaisesRegex(ValueError, "continuous RC soak"):
                    gate["node_soak"](self.root, 12, 3, SHA)
                gate["write"](self.root / "final.json", dict(report, workSeconds=3600, overheadSeconds=0))
                with self.assertRaisesRegex(ValueError, "Incomplete soak checkpoints"):
                    gate["node_soak"](self.root, 12, 3, SHA)
            else:
                gate["node_soak"](self.root, 12, 3, SHA)

    def test_nightly_chaos_requires_two_hours_of_active_workers(self):
        nightly = (ROOT / ".github/workflows/nightly.yml").read_text(encoding="utf-8")
        step = nightly.split("- name: Two-hour Mixed Chaos", 1)[1].split("- name:", 1)[0]
        self.assertIn("--duration-seconds 7200", step)
        self.assertIn("--require-full-workload true", step)

    def test_three_required_hosted_soaks_cannot_be_substituted(self):
        nightly = (ROOT / ".github/workflows/nightly.yml").read_text(encoding="utf-8")
        self.assertIn("inputs.release_soak_1h && '60m' || '10m'", nightly)
        self.assertIn("inputs.release_node_soak_1h", nightly)
        self.assertIn("dotnet run -c Release --project eng/soak -- 3600 artifacts/node-1h", nightly)
        self.assertIn("release_promotion.py check-soak --root artifacts/node-1h", nightly)
        release = (ROOT / ".github/workflows/release-gate.yml").read_text(encoding="utf-8")
        self.assertIn('node-1h-$id-$attempt', release)
        self.assertNotIn("node-24h", release)
        self.assertIn("SHARPLINK_SOAK_OUTPUT: artifacts/chaos/release-"
                      "${{ env.SHARPLINK_SOAK_DURATION }}-${{ matrix.transport }}.json", nightly)
        operations = dict.fromkeys(("Unary", "ServerStreamingEarlyBreak", "ClientStreaming", "Cancellation",
                                    "OneWay", "DuplexStreaming"), 1)
        idle = dict.fromkeys(("sharplink.connections.active", "sharplink.calls.active", "sharplink.requests.pending",
                              "sharplink.streams.active", "sharplink.send.queue.bytes"), 0)
        drain = dict(Drained=True, Metrics=idle, ActiveCallBreakdown={})
        for transport in ("tcp", "sharedmemory"):
            directory = self.root / transport
            directory.mkdir()
            gate["write"](directory / f"release-60m-{transport}.json",
                          dict(Transport=transport, Status="Passed", IsFinal=True, ExitCode=0, Commit=SHA, RunId="12", RunAttempt="3",
                               Success=1, DurationSeconds=3600, ActualElapsedSeconds=3600,
                               UnexpectedFailures=0, UnobservedTaskExceptions=0, WorkingTreeDirty=False,
                               Phase="Completed", TerminalFailure=None, RestartCount=1, ExpectedFailures=1,
                               OperationAttempts=operations, Drain=drain, FinalMetrics=idle, ActiveCallBreakdown={},
                               ClientErrors=[], ServerErrors=[], **memory_fixture()))
        runpy.run_path(str(ROOT / "eng/tests/test_check_abi_churn.py"))["write_receipt"](
            self.root / "abi", SHA, 12, 3, rounds=180)
        path = self.root / "abi/summary.txt"
        gate["hosted_soaks"](self.root, SHA, 12, 3)
        for run, attempt in ((11, 3), (12, 2)):
            with self.assertRaisesRegex(ValueError, "one-hour tcp"):
                gate["hosted_soaks"](self.root, SHA, run, attempt)
        evidence = path.read_text()
        for value in ("run=12", "attempt=3"):
            path.write_text(evidence.replace(value, value + "0"))
            with self.assertRaisesRegex(ValueError, "one-hour generated"):
                gate["hosted_soaks"](self.root, SHA, 12, 3)
        path.write_text(evidence)
        raw = self.root / "abi/test.log"
        original_log = raw.read_bytes()
        raw.write_bytes(original_log.replace(b"round=180 ", b"round=179 ", 1))
        with self.assertRaisesRegex(ValueError, "one-hour generated"):
            gate["hosted_soaks"](self.root, SHA, 12, 3)
        raw.write_bytes(original_log)
        full = self.root / "tcp/release-60m-tcp.json"
        original = gate["read"](full)
        for change in (dict(WorkingTreeDirty=True), dict(Phase="Running"), dict(TerminalFailure="failed"),
                       dict(RestartCount=0), dict(ExpectedFailures=0), dict(DurationSeconds=3601),
                       dict(OperationAttempts={**operations, "DuplexStreaming": 0}),
                       dict(Drain={**drain, "Drained": False}), dict(ActiveCallBreakdown={"pending": 1}),
                       dict(FinalMetrics={**idle, "sharplink.calls.active": 1}), dict(ServerErrors=["error"])):
            gate["write"](full, {**original, **change})
            with self.subTest(change=change), self.assertRaisesRegex(ValueError, "one-hour tcp"):
                gate["hosted_soaks"](self.root, SHA, 12, 3)
        gate["write"](full, original)
        for substitute in ("release-10m-tcp.json", "release-tcp.json"):
            other = full.rename(full.with_name(substitute))
            with self.assertRaises(FileNotFoundError):
                gate["hosted_soaks"](self.root, SHA, 12, 3)
            other.rename(full)
        path.write_text(path.read_text().replace("3600", "3599"))
        with self.assertRaisesRegex(ValueError, "one-hour generated"):
            gate["hosted_soaks"](self.root, SHA, 12, 3)
