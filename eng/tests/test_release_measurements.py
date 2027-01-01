"""Offline synthetic controls for validation artifacts. No build, measurement or network access."""

import hashlib
import json
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

ENG = Path(__file__).resolve().parents[1]
gate = runpy.run_path(str(ENG / "release_promotion.py"))
measure = runpy.run_path(str(ENG / "release_measurements.py"))
synthetic = runpy.run_path(str(ENG / "tests/test_v5_compression.py"))["synthetic"]
SHA = "a" * 40
FRAMEWORKS = ("net10.0", "net11.0")
GRAPH = {"SharpLink.Core": ("SharpLink.Abstractions", "SharpLink.Runtime", "SharpLink.Sdk"),
         "SharpLink.Runtime": ("SharpLink.Abstractions",), "SharpLink.Sdk": ("SharpLink.Abstractions",),
         "SharpLink.Abstractions": ()}
DLLS = ("SharpLink.Server", "SharpLink.Client", "SharpLink.Abstractions", "SharpLink.Runtime", "SharpLink.Sdk")


def digest(value):
    return hashlib.sha256(value).hexdigest()


def footprint(packages, framework):
    graph = {f"{name}/5.0.0": dict.fromkeys(deps, "5.0.0") for name, deps in GRAPH.items()}
    record = dict(commit=SHA, version="5.0.0", framework=framework, rid="linux-x64", sdk="11.0.101",
                  run="75", attempt="2", startedMs=3000, completedMs=41000, packages=packages)
    for mode in ("aot", "untrimmed"):
        roles = {}
        deps = graph if mode == "untrimmed" else graph | {f"Microsoft.DotNet.ILCompiler/{framework[3:]}.1": {}}
        for index, role in enumerate(("outbound", "inbound", "bidirectional")):
            files = {"Consumer": 100 + index}
            managed = {}
            if mode == "untrimmed":
                files["Consumer.dll"] = 25
                managed["Consumer.dll"] = digest(role.encode())
                for name in DLLS:
                    binary = (framework + name).encode()
                    files[name + ".dll"] = len(binary)
                    managed[name + ".dll"] = digest(binary)
            roles[role] = dict(files=files, deployedBytesExcludingSymbols=sum(files.values()), dependencies=deps,
                               managedSha256=managed, executableSha256=digest(role.encode() if mode == "aot" else b"host"))
        call = dict(firstRoundTripUs=42.5, dialerWorkingSetBytes=123, listenerWorkingSetBytes=456)
        record[mode] = dict(applications=roles, forwardUnary=call, withCallback=call)
    return record


class MeasurementTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.feed = self.root / "nuget"
        self.feed.mkdir()
        self.batch = dict(run=75, attempt=2, version="5.0.0", commit=SHA, files=[])
        self.jobs = []
        packages, libraries = {}, {}
        for package in (*GRAPH, "SharpLink.Compression.Zstd"):
            assembly = "SharpLink.Server" if package == "SharpLink.Core" else package
            path = self.feed / f"{package}.5.0.0.nupkg"
            with ZipFile(path, "w") as z:
                for framework in FRAMEWORKS:
                    z.writestr(f"lib/{framework}/{assembly}.dll", (framework + assembly).encode())
                    if package == "SharpLink.Core":
                        z.writestr(f"lib/{framework}/SharpLink.Client.dll", (framework + "SharpLink.Client").encode())
            packages[path.name] = digest(path.read_bytes())
            self.batch["files"].append(dict(kind="library", file=path.name, sha256=packages[path.name]))
            if package in GRAPH:
                libraries[path.name] = dict(bytes=path.stat().st_size, sha256=packages[path.name])
        for framework in FRAMEWORKS:
            folder = self.root / "measurements" / framework
            folder.mkdir(parents=True)
            raw = synthetic()
            raw.update(run="75", attempt="2", startedMs=1000, completedMs=2500, runtime=framework[3:] + ".1",
                       serverCommit=SHA, providerCommit=SHA, serverSha256=digest((framework + "SharpLink.Server").encode()),
                       providerSha256=digest((framework + "SharpLink.Compression.Zstd").encode()))
            (folder / "compression.json").write_text(json.dumps(raw))
            (folder / "footprint.json").write_text(json.dumps(footprint(libraries, framework)))
            receipt = measure["replay"](folder, self.feed, packages, framework, "5.0.0", SHA, 75, 2)
            (folder / "replay.json").write_text(json.dumps(receipt))
            step = dict(name="Measure packaged compression and Node footprint", conclusion="success",
                        started_at="1970-01-01T00:00:01Z", completed_at="1970-01-01T00:00:41Z")
            self.jobs.append(dict(name=f"v5-package-measurements ({framework})", conclusion="success", steps=[step]))
        self.folder = self.root / "measurements/net10.0"

    def verify(self):
        measure["verify_release"](self.root, self.batch, self.jobs)

    def reject(self, filename, change, error):
        path = self.folder / filename
        original = path.read_bytes()
        data = json.loads(original)
        change(data)
        path.write_text(json.dumps(data))
        with self.assertRaisesRegex(ValueError, error):
            self.verify()
        path.write_bytes(original)

    def test_both_frameworks_and_raw_replay(self):
        self.verify()
        result = json.loads((self.folder / "replay.json").read_bytes())
        self.assertEqual(result["compression"]["validated"], 15360)
        size = sum(len("net10.0" + name) for name in DLLS)
        self.assertEqual(result["footprint"]["untrimmed"]["deployedBytesExcludingSymbols"],
                         dict(outbound=size+125, inbound=size+126, bidirectional=size+127))
        self.reject("replay.json", lambda d: d["compression"]["medians"][2].update(p99Us=1), "archived replay")
        self.reject("replay.json", lambda d: d["footprint"]["aot"]["forwardUnary"].update(firstRoundTripUs=42),
                    "archived replay")
        self.reject("compression.json", lambda d: d["rows"][5].update(validated=127), "validated")
        self.reject("footprint.json", lambda d: d["aot"]["withCallback"].update(firstRoundTripUs=45), "archived replay")
        (self.folder / "footprint.json").unlink()
        with self.assertRaisesRegex(ValueError, "file list"):
            self.verify()

    def test_exact_step_run_attempt_and_times(self):
        step = self.jobs[0]["steps"][0]
        for change in (dict(conclusion="skipped"), dict(name="another step"),
                       dict(started_at="1970-01-01T00:00:02Z"), dict(completed_at="1970-01-01T00:00:40Z")):
            with self.subTest(change=change), patch.dict(step, change), self.assertRaises(ValueError):
                self.verify()
        for change in (dict(steps=[step, step]), dict(conclusion="failure"), dict(name="v5-package-measurements")):
            with self.subTest(change=change), patch.dict(self.jobs[0], change), self.assertRaises(ValueError):
                self.verify()
        for filename in ("footprint.json", "compression.json"):
            for fields in (dict(run="76"), dict(attempt="1"), dict(run=None, attempt=None)):
                self.reject(filename, lambda d: d.update(fields), "run or attempt")
        self.reject("footprint.json", lambda d: d.update(startedMs=1000), "measurement windows")
        self.reject("compression.json", lambda d: [d.pop(k) for k in measure["COMPRESSION"]["PROVENANCE"]],
                    "missing compression provenance")

    def test_wrong_build_packages_or_framework(self):
        for key, value, error in (("providerCommit", "b" * 40, "assembly revisions"),
                                  ("runtime", "11.0.1", "runtime"), ("providerSha256", "b" * 64, "packaged DLL"),
                                  ("serverSha256", digest(b"net11.0SharpLink.Server"), "packaged DLL")):
            self.reject("compression.json", lambda d: d.update({key: value}), error)
        for fields in (dict(commit="b" * 40), dict(version="5.0.1"), dict(framework="net11.0"), dict(rid="win-x64")):
            self.reject("footprint.json", lambda d: d.update(fields), "header")
        self.reject("footprint.json", lambda d: d["packages"].pop("SharpLink.Core.5.0.0.nupkg"), "packages")
        with patch.dict(self.batch["files"][0], sha256="b" * 64), self.assertRaisesRegex(ValueError, "size or digest"):
            self.verify()
        with patch.dict(self.batch["files"][-1], sha256="b" * 64), self.assertRaisesRegex(ValueError, "archived replay"):
            self.verify()

    def test_deployment_and_dependency_totals_are_recomputed(self):
        def app(d):
            return d["aot"]["applications"]["outbound"]
        self.reject("footprint.json", lambda d: d["untrimmed"]["applications"].pop("inbound"), "roles")
        self.reject("footprint.json", lambda d: app(d)["files"].update(Consumer=101), "deployment")
        self.reject("footprint.json", lambda d: app(d)["files"].update({"Consumer.dll": 12}), "layout")
        self.reject("footprint.json", lambda d: app(d)["dependencies"].pop("SharpLink.Runtime/5.0.0"), "closure")
        self.reject("footprint.json", lambda d: app(d)["dependencies"]["SharpLink.Core/5.0.0"].clear(), "edges")
        self.reject("footprint.json", lambda d: app(d)["dependencies"]["SharpLink.Core/5.0.0"].update(
            {"SharpLink.Runtime": "5.0.1"}), "edges")
        self.reject("footprint.json", lambda d: app(d)["dependencies"].update({"ZstdSharp.Port/1": {}}), "optional")
        for fields in (dict(firstRoundTripUs=float("nan")), dict(dialerWorkingSetBytes=True), dict(listenerWorkingSetBytes=0)):
            self.reject("footprint.json", lambda d: d["untrimmed"]["forwardUnary"].update(fields), "call")
        path = self.folder / "footprint.json"
        path.write_bytes(b'{"attempt":"2",' + path.read_bytes()[1:])
        with self.assertRaisesRegex(ValueError, "duplicate"):
            self.verify()

    def test_real_programs_and_target_assemblies_are_required(self):
        def jit(d):
            return d["untrimmed"]["applications"]["outbound"]

        def native(d):
            return d["aot"]["applications"]["outbound"]

        for name in DLLS:
            self.reject("footprint.json", lambda d: jit(d)["managedSha256"].update(
                {name + ".dll": digest(("net11.0" + name).encode())}), "packaged assemblies")
        self.reject("footprint.json", lambda d: jit(d)["files"].pop("SharpLink.Client.dll"), "packaged assemblies")
        self.reject("footprint.json", lambda d: jit(d)["files"].update({"SharpLink.DynamicClient.Emit.dll": 1}),
                    "packaged assemblies")
        self.reject("footprint.json", lambda d: native(d)["files"].update({"SharpLink.Server.dll": 2}), "native layout")
        self.reject("footprint.json", lambda d: jit(d)["managedSha256"].update({"Consumer.dll": digest(b"inbound")}),
                    "duplicate role")
        self.reject("footprint.json", lambda d: native(d).update(executableSha256=digest(b"inbound")), "duplicate role")
        self.reject("footprint.json", lambda d: native(d)["dependencies"]["SharpLink.Core/5.0.0"].update(
            {"ZstdSharp.Port": "1.0.0"}), "dangling")
        self.reject("footprint.json", lambda d: native(d)["dependencies"].update(
            {"Microsoft.DotNet.ILCompiler/11.0.1": native(d)["dependencies"].pop("Microsoft.DotNet.ILCompiler/10.0.1")}),
                    "compiler target")

    def test_pr_rehearses_measurements_with_the_original_libraries_and_symbols(self):
        workflow = (ENG.parent / ".github/workflows/v5-packages.yml").read_text()
        producer = workflow.split("\n  packages:\n")[1].split("\n  packaged-quic-windows:")[0]
        for field in ("id: nuget", "nuget_id: ${{ steps.nuget.outputs.artifact-id }}",
                      "artifacts/nuget/*.nupkg", "artifacts/nuget/*.snupkg"):
            self.assertIn(field, producer)
        job = workflow.split("\n  packaged-node-footprint:\n")[1]
        self.assertIn("NUGET_ID: ${{ needs.packages.outputs.nuget_id }}", job)
        self.assertLess(job.index('[[ "$NUGET_ID" =~ ^[1-9][0-9]*$ ]]'), job.index("actions/download-artifact@"))
        for field in ("needs: packages", "artifact-ids: ${{ needs.packages.outputs.nuget_id }}",
                      "framework: [net10.0, net11.0]", "- name: " + measure["STEP"],
                      "eng/release_measurements.py artifacts/nuget", "path: artifacts/measurements/*.json"):
            self.assertIn(field, job)
        self.assertNotIn("continue-on-error", job)

    def test_release_gate_uses_original_artifact_and_blocks_missing_cells(self):
        workflow = (ENG.parent / ".github/workflows/release-gate.yml").read_text()
        job = workflow.split("\n  v5-package-measurements:\n")[1].split("\n  v5-consumers:")[0]
        for field in ("needs: pack", "artifact-ids: ${{ needs.pack.outputs.nuget_id }}",
                      "framework: [net10.0, net11.0]", "- name: " + measure["STEP"],
                      "eng/release_measurements.py artifacts/nuget",
                      "name: measurements-${{ matrix.framework }}-${{ github.run_id }}-${{ github.run_attempt }}"):
            self.assertIn(field, job)
        for term in ("dotnet pack", "continue-on-error"):
            self.assertNotIn(term, job)
        self.assertIn("v5-package-measurements", workflow.split("\n  release-summary:\n")[1].split("steps:")[0])
        self.assertIn('-n "measurements-$framework-$id-$attempt" -D "artifacts/measurements/$framework"', workflow)
        audit = (ENG / "release_promotion.py").read_text().split("def verify_evidence(", 1)[1].split("return observed", 1)[0]
        self.assertLess(audit.index("require(original == observed"),
                        audit.index('"release_measurements.py"))["verify_release"](root, observed, validation_jobs)'))
        for jobs, expected in (([], "Missing"), (self.jobs * 2, "Duplicate"), (self.jobs, "Passed")):
            rows = [r for r in gate["matrix"]("validation", jobs) if r["name"] == measure["JOB"]]
            self.assertEqual([(r["axis"], r["status"]) for r in rows], [(tfm, expected) for tfm in FRAMEWORKS])
