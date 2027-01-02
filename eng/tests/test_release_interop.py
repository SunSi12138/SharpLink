"""Offline negative controls for frozen package interoperability evidence."""

from copy import deepcopy
from itertools import product
import hashlib
import json
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import patch

from eng.tests.test_verify_v5_dynamic import dynamic_fixture

ENG = Path(__file__).resolve().parents[1]
with patch.object(sys, "path", [str(ENG), *sys.path]):
    gate = runpy.run_path(str(ENG / "release_interop.py"))
    promotion = runpy.run_path(str(ENG / "release_promotion.py"))
codecs = gate["CODECS"]
targets = ("net10.0", "net11.0")
modes = ("jit", "nativeaot")


def codec_fixture(rid):
    def tag(target):
        return f"TFM=.NETCoreApp,Version=v{target[3:]} OS=fixture arch={rid.split('-')[1]} schema=1"

    results = [dict(status="passed", peerFramework=a, childFramework=b, staticRuntime=mode,
                    peer=tag(a), child=tag(b),
                    vectors={key: dict(layout=256 + kind, wire=codecs["WIRE"][key]) for key, kind in codecs["KINDS"].items()})
               for a, b, mode in product(targets, targets, modes)]
    names = ("DoubleAsync", "SumAsync", "FollowAsync", "SplitAsync", "IdentifyAsync", "MergeAsync", "NotifyAsync")
    signature = "1\n" + "".join(f"{name} {i} 123\n" for i, name in enumerate(names))
    control = {"jit": "0 1 1 1 3 Created", "nativeaot": "0 1 1 1 0 PlatformNotSupported"}
    return dict(rid=rid, status="passed", peerBackends=["interpreted", "emit"], results=results,
                projections=dict.fromkeys(targets, signature),
                singleService=[codecs["single_service"](control[m], t, m) for t, m in product(targets, modes)])


class ReleaseInteropTests(unittest.TestCase):
    def test_all_axes_require_the_original_packages_and_successful_steps(self):
        workflow = (ENG.parent / ".github/workflows/release-gate.yml").read_text()
        required = workflow.split("\n  release-summary:\n")[1].split("steps:")[0]
        for kind, axes in (("codecs", ("ubuntu-24.04", "macos-15")), ("stream-matrix", targets)):
            job = "v5-" + kind
            block = workflow.split(f"\n  {job}:\n")[1].split("\n  v5-")[0]
            self.assertIn(job, required)
            for text in ("needs: pack", "artifact-ids: ${{ needs.pack.outputs.nuget_id }}",
                         gate["STEPS"][kind], ", ".join(axes), f"--output artifacts/{kind}.json",
                         "if-no-files-found: error"):
                self.assertIn(text, block)
            self.assertNotIn("continue-on-error", block)
            self.assertNotIn("dotnet pack", block)
            for axis in axes:
                self.assertIn((job, axis), promotion["cells"]("validation"))
                for name, status in ((f"{job} ({axis})", "Passed"), (f"{job} ({axis}, extra)", "Missing")):
                    rows = promotion["matrix"]("validation", [dict(name=name, conclusion="success")])
                    self.assertEqual([r["status"] for r in rows if (r["name"], r["axis"]) == (job, axis)], [status])
        self.assertIn('-n "codecs-$axis-$id-$attempt" -D "artifacts/interop/$axis"', workflow)
        self.assertIn('-n "stream-matrix-$framework-$id-$attempt" -D "artifacts/interop/$framework"', workflow)
        block = workflow.split("\n  v5-consumers:\n")[1].split("\n  packaged-trim-aot:")[0]
        self.assertIn("v5-consumers", required)
        for text in ("needs: pack", "artifact-ids: ${{ needs.pack.outputs.nuget_id }}", gate["STEPS"]["dynamic"],
                     "--output artifacts/dynamic.json", "if-no-files-found: error",
                     "release-dynamic-${{ matrix.framework }}-${{ github.run_id }}-${{ github.run_attempt }}"):
            self.assertIn(text, block)
        self.assertNotIn("continue-on-error", block)
        self.assertIn('-n "release-dynamic-$framework-$id-$attempt" -D "artifacts/interop/$framework"', workflow)
        self.assertIn('"release_interop.py"))["verify_release"](root, observed, validation_jobs)',
                      (ENG / "release_promotion.py").read_text())

    def test_equal_projections_must_fit_the_generated_identifiers_and_nonzero_signature(self):
        source = codec_fixture("linux-x64")["projections"][targets[0]]

        def check(contract, method, signature):
            lines = source.splitlines()
            lines[0] = str(contract)
            lines[1] = f"DoubleAsync {method} {signature}"
            payload = "\n".join(lines)
            return gate["check_projections"](dict.fromkeys(targets, payload))

        check(2**63 - 1, -(2**63), 2**64 - 1)
        check(-(2**63), 0, 1)
        for values in ((2**63, 0, 1), (-2**63 - 1, 0, 1), (1, -2**63 - 1, 1),
                       (1, 0, 0), (1, 0, 2**64)):
            with self.subTest(values=values), self.assertRaises(ValueError):
                check(*values)

    def test_codec_replay_requires_each_observation_and_matching_projections(self):
        data = codec_fixture("linux-x64")
        gate["check_codecs"](data, "linux-x64")
        for mutate in (lambda x: x["results"].pop(), lambda x: x["singleService"].pop(),
                       lambda x: x["results"][1].update(staticRuntime="jit"),
                       lambda x: x["results"][2]["vectors"].pop("uuid"),
                       lambda x: x["results"][4]["vectors"]["aligned"].update(wire="DD"),
                       lambda x: x["singleService"][3].update(groupReads=1),
                       lambda x: x["projections"].update({"net11.0": "9\n"}),
                       lambda x: x["projections"].clear(), lambda x: x.update(rid="osx-arm64")):
            changed = deepcopy(data)
            mutate(changed)
            with self.assertRaises(ValueError):
                gate["check_codecs"](changed, "linux-x64")

    def test_replay_rejects_wrong_attempt_stale_packages_skips_and_cross_platform_drift(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            folder = root / "interop"
            jobs, files, cells = [], {}, {}
            batch = dict(run=7, attempt=2, commit="a" * 40, version="5.0.0")
            for axis in (*gate["RIDS"], *targets):
                if axis in targets:
                    kind = "stream-matrix"
                    packages = (gate["MATRIX"]["PACKAGE"],)
                    data = dict(framework=axis, scope="5.0 JIT diagnostics only", transport="named pipe", concurrency=1)
                else:
                    kind = "codecs"
                    packages = codecs["PEER"] + codecs["STATIC"]
                    data = codec_fixture(gate["RIDS"][axis])
                job = dict(name=f"v5-{kind} ({axis})", conclusion="success",
                           steps=[dict(name=gate["STEPS"][kind], conclusion="success")])
                jobs.append(job)
                data.update(commit=batch["commit"], run="7", attempt="2", packages={})
                for package in codecs["CONSUMER"]["closure"](packages):
                    filename = f"{package}.5.0.0.nupkg"
                    files[filename] = data["packages"][filename] = "b" * 64
                (folder / axis).mkdir(parents=True)
                cells[folder / axis / f"{kind}.json"] = data
            for axis in targets:
                jobs.append(dict(name=f"v5-consumers (ubuntu-24.04, {axis})", conclusion="success",
                                 steps=[dict(name=gate["STEPS"]["dynamic"], conclusion="success")]))
                cells[folder / axis / "dynamic.json"] = dict(
                    framework=axis, rid="linux-x64", results=dynamic_fixture(axis),
                    commit=batch["commit"], run="7", attempt="2",
                    packages=cells[folder / axis / "stream-matrix.json"]["packages"].copy())
            batch["files"] = [dict(file=k, sha256=v) for k, v in files.items()]

            def check():
                for path, data in cells.items():
                    path.write_text(json.dumps(data))
                calls = []
                # The measurement math and individual traces have their own negative controls.
                with patch.dict(gate["MATRIX"], validate_results=lambda _, *args: calls.append(args)):
                    gate["verify_release"](root, batch, jobs)
                self.assertEqual(calls, [(t, 1000, 100, 5) for t in targets])

            check()
            receipt = json.loads((folder / "replay.json").read_text())
            for axis in targets:
                path = folder / axis / "dynamic.json"
                self.assertEqual(receipt["sha256"][f"dynamic-{axis}"], hashlib.sha256(path.read_bytes()).hexdigest())
                self.assertEqual(receipt["dynamicMerge"], cells[path]["results"]["merge"])
            dynamic = cells[folder / "net10.0/dynamic.json"]
            for change in (dict(run="8"), dict(attempt="1"), dict(commit="stale"), dict(packages={}),
                           dict(status="failed"), dict(error="peer failed"),
                           dict(rid="osx-arm64"), dict(framework="net11.0"), dict(results={})):
                with self.subTest(change=change), patch.dict(dynamic, change), self.assertRaises(ValueError):
                    check()
            with patch.dict(dynamic), self.assertRaises(ValueError):
                del dynamic["run"], dynamic["attempt"]
                check()
            stale = dynamic["packages"].copy()
            stale[next(iter(stale))] = "c" * 64
            with patch.dict(dynamic, packages=stale), self.assertRaises(ValueError):
                check()
            other = deepcopy(dynamic["results"])
            for row in (other, other["aot"], other["emitted"]):
                row["merge"]["signatureHash"] = "234"
            with patch.dict(dynamic, results=other), self.assertRaisesRegex(ValueError, "cross-target dynamic"):
                check()
            with patch.dict(jobs[-1]["steps"][0], conclusion="skipped"), self.assertRaises(ValueError):
                check()
            with patch.dict(jobs[-1], name="v5-consumers (windows-2025, net11.0)"), self.assertRaises(ValueError):
                check()
            first = cells[folder / "ubuntu-24.04/codecs.json"]
            for change in (dict(run="8"), dict(attempt="1"), dict(commit="stale"), dict(packages={})):
                with patch.dict(first, change), self.assertRaises(ValueError):
                    check()
            with patch.dict(jobs[0]["steps"][0], conclusion="skipped"), self.assertRaises(ValueError):
                check()
            for platform in gate["RIDS"]:
                data = cells[folder / platform / "codecs.json"]
                for row in data["results"]:
                    row["vectors"]["aligned"]["wire"] = "00"
            with self.assertRaisesRegex(ValueError, "Wire drift"):
                check()
            for platform, rid in gate["RIDS"].items():
                data = cells[folder / platform / "codecs.json"]
                data["results"] = codec_fixture(rid)["results"]
            for target in targets:
                first["projections"][target] = first["projections"][target].replace("123", "124")
            with self.assertRaisesRegex(ValueError, "cross-architecture"):
                check()
