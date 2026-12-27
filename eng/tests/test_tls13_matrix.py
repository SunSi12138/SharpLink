"""Exercise the TLS matrix arithmetic without launching the benchmark."""
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import patch
from uuid import UUID


matrix = runpy.run_path(str(Path(__file__).resolve().parents[1] / "run-tls13-matrix.py"))


class Tls13MatrixTests(unittest.TestCase):
    def test_process_bytes_per_completed_rpc(self):
        timing = dict(frequency=1000, elapsedTicks=64, processCpuTimeSpanTicks=100,
                      operationsPerSecond=2000, latencyTicks=[2] * 128,
                      p50Ticks=2, p95Ticks=2, p99Ticks=2,
                      allocationCounter="GC.GetTotalAllocatedBytes(precise: true)",
                      allocationWindow="worker-launch-through-logical-completion",
                      processAllocatedBytesStart=10000, processAllocatedBytesEnd=11280,
                      processAllocatedBytes=1280, processAllocatedBytesPerRpc=10.0)
        metrics = matrix["timing_metrics"](timing, 128, 16)
        self.assertEqual(metrics["processAllocatedBytes"], 1280)
        self.assertEqual(metrics["processAllocatedBytesPerRpc"], 10.0)
        for change in (dict(processAllocatedBytesEnd=9999), dict(processAllocatedBytes=11280),
                       dict(processAllocatedBytesPerRpc=80), dict(processAllocatedBytesStart=True),
                       dict(allocationWindow="through-drain"), dict(allocationCounter="thread")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                matrix["timing_metrics"]({**timing, **change}, 128, 16)

    def test_independent_modes_at_selected_concurrencies(self):
        for workers in (matrix["DEFAULT_CONCURRENCY"], (16, 64), (1, 8, 16, 32, 64)):
            rows = list(matrix["plan"](2, workers))
            self.assertEqual(len({row["name"] for row in rows}), 16 * len(workers))
            for row in rows:
                key = "processAllocatedBytesPerRpc" if row["mode"] == "timing" else "sslWritesPerRpc"
                row["metrics"] = {key: row["repetition"]}
            groups = matrix["summarize"](rows, 2, workers)
            self.assertEqual(len(groups), 4 * len(workers))
            for group in groups:
                self.assertEqual(group["timing"], {"processAllocatedBytesPerRpc": 1.5})
                self.assertEqual(group["writes"], {"sslWritesPerRpc": 1.5})
            for invalid in (rows[:-1], rows[:-1] + [rows[0]]):
                with self.assertRaises(ValueError):
                    matrix["summarize"](invalid, 2, workers)


class Tls13PairedTests(unittest.TestCase):
    """Drive the CLI against synthetic reports. No benchmark processes are started."""

    def setUp(self):
        tmp = tempfile.TemporaryDirectory(dir=Path(__file__).parent)
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.inputs = {}
        for version in ("baseline", "candidate"):
            dll = self.root / version / "SharpLink.Benchmarks.dll"
            dll.parent.mkdir()
            dll.write_text(version)
            self.inputs[version] = str(dll)
        self.single = ["--dll", self.inputs["candidate"], "--smoke"]
        self.paired = self.single + ["--baseline-dll", self.inputs["baseline"],
                                     "--baseline-commit", "a" * 40, "--commit", "b" * 40]

    def invoke(self, args, change=None):
        self.calls = []

        def synthesize(command, *, env, **kwargs):
            _, dll, _, auth, workers, operations, mode, profile, path = command
            raw = Path(path)
            version = raw.parent.parent.name if "--baseline-dll" in args else "candidate"
            self.assertEqual(self.inputs[version], dll)
            self.calls.append((raw.stem, version))
            count = int(operations)
            candidate = version == "candidate"
            report = dict(schemaVersion=2, commit=env["SHARPLINK_BENCHMARK_SHA"], configuration="Release",
                          transport="tcp-loopback-same-process", shape="prepared-generated-unary-int32-int32-to-int32",
                          tlsProtocol="Tls13", mutualAuthentication=auth == "mtls", sameSessionDrained=True,
                          mode=mode, runtimeProfile=matrix["PROFILES"][profile], concurrency=int(workers),
                          warmupOperations=4096, operations=count, cipher="TLS_AES_128_GCM_SHA256",
                          physicalSession=str(UUID(int=len(self.calls))), framework=".NET synthetic",
                          operatingSystem="synthetic", architecture="synthetic", processors=2,
                          timing=None, writes=None)
            if mode == "timing":
                ticks = 1 if candidate else 2
                allocated = 10 if candidate else 12
                report["timing"] = dict(
                    frequency=1000, elapsedTicks=ticks * count, processCpuTimeSpanTicks=10 * count if candidate else 0,
                    operationsPerSecond=1000 / ticks, latencyTicks=[ticks] * count,
                    p50Ticks=ticks, p95Ticks=ticks, p99Ticks=ticks,
                    allocationCounter="GC.GetTotalAllocatedBytes(precise: true)",
                    allocationWindow="worker-launch-through-logical-completion",
                    processAllocatedBytesStart=10000, processAllocatedBytesEnd=10000 + allocated * count,
                    processAllocatedBytes=allocated * count, processAllocatedBytesPerRpc=allocated)
            else:
                calls = count // 2 if candidate and profile == "balanced" and int(workers) > 1 else count
                side = dict(calls=calls, bytes=32 * count, atMost256Bytes=calls)
                report["writes"] = dict(pumpBatches={k: 2 * v for k, v in side.items()},
                                        clientSslStreamWriteAsync=side, serverSslStreamWriteAsync=side)
            if change and len(self.calls) == 2:
                change(report, raw)
            matrix["write_json"](raw, report)

        self.output = self.root / f"out-{len(list(self.root.iterdir()))}"
        with patch.object(sys, "argv", ["matrix", "--output", str(self.output)] + args), \
                patch("subprocess.check_output", return_value="b" * 40), \
                patch("subprocess.run", side_effect=synthesize), patch("builtins.print"):
            return matrix["main"]()

    def test_single_keeps_existing_defaults_and_layout(self):
        self.assertEqual(self.invoke(self.single), 0)
        manifest = matrix["read_json"](self.output / "manifest.json")
        self.assertEqual(manifest["concurrency"], [1, 8, 32])
        self.assertEqual(manifest["repeat"], 1)
        self.assertEqual(len(matrix["read_json"](self.output / "summary.json")["runs"]), 24)

    def test_adjacent_order_and_candidate_minus_baseline(self):
        self.assertEqual(self.invoke(self.paired), 0)
        plan = matrix["read_json"](self.output / "manifest.json")
        summary = matrix["read_json"](self.output / "summary.json")
        self.assertTrue(summary["passed"])
        self.assertEqual(summary["commits"], dict(baseline="a" * 40, candidate="b" * 40))
        self.assertEqual(len(summary["pairs"]), 80)
        self.assertEqual(len(summary["medianDeltas"]), 20)
        self.assertEqual(summary["performanceDecision"], "not-assessed")
        for group in summary["medianDeltas"]:
            self.assertEqual(group["timing"]["processAllocatedBytesPerRpc"], -2)
        self.assertEqual(len(self.calls), 160)
        for version, digest in plan["manifestSha256"].items():
            self.assertEqual(digest, matrix["sha256"](self.output / version / "manifest.json"))
            self.assertEqual(len(matrix["read_json"](self.output / version / "summary.json")["runs"]), 80)
        for i, pair in enumerate(summary["pairs"]):
            order = ["baseline", "candidate"] if i < 40 else ["candidate", "baseline"]
            self.assertEqual(self.calls[2 * i:2 * i + 2], [(pair["name"], v) for v in order])
            self.assertEqual(plan["plan"][i], dict(name=pair["name"], order=order))
            self.assertEqual(pair["order"], order)
            for version in order:
                raw = self.output / pair[version]["raw"]
                self.assertEqual(matrix["sha256"](raw), pair[version]["sha256"])
                self.assertEqual(matrix["read_json"](raw)["commit"], summary["commits"][version])
            if pair["mode"] == "timing":
                self.assertEqual(pair["delta"]["rpcPerSecond"], 500)
                self.assertEqual(pair["delta"]["cpuUsPerRpc"], 1)
                self.assertEqual(pair["delta"]["p99Us"], -1000)
                self.assertEqual(pair["delta"]["processAllocatedBytesPerRpc"], -2)
                self.assertIsNone(pair["changePercent"]["cpuUsPerRpc"])
                self.assertEqual(pair["changePercent"]["rpcPerSecond"], 100)
            else:
                batched = pair["profile"] == "balanced" and pair["concurrency"] > 1
                self.assertEqual(pair["delta"]["sslWritesPerRpc"], -1 if batched else 0)

    def test_incomplete_or_mismatched_evidence_fails(self):
        def earlier(raw):
            return self.output / "baseline" / "raw" / raw.name

        for message, change in [
            ("physical session", lambda report, raw: report.update(physicalSession=str(UUID(int=1)))),
            ("commit", lambda report, raw: report.update(commit="a" * 40)),
            ("runtime", lambda report, raw: report.update(processors=3)),
            ("ciphers", lambda report, raw: report.update(cipher="TLS_AES_256_GCM_SHA384")),
            ("concurrency", lambda report, raw: report.update(concurrency=32)),
            ("timing", lambda report, raw: report.update(writes={})),
            ("raw file set", lambda report, raw: earlier(raw).unlink()),
            ("changed during run", lambda report, raw: earlier(raw).write_text("{}")),
            ("Benchmark DLL changed", lambda report, raw: Path(self.inputs["baseline"]).write_text("changed")),
            ("Manifest changed", lambda report, raw: (self.output / "manifest.json").write_text("{}")),
        ]:
            with self.subTest(message=message):
                self.assertEqual(self.invoke(self.paired + ["--concurrency", "1"], change), 1)
                summary = matrix["read_json"](self.output / "summary.json")
                self.assertFalse(summary["passed"])
                self.assertIn(message, summary["error"])
                self.assertFalse(summary["medianDeltas"])

    def test_invalid_paired_options_fail_before_execution(self):
        for args in (self.paired[:-2], self.paired[:-4], self.single + ["--baseline-commit", "a" * 40],
                     self.paired + ["--repeat", "1"], self.paired + ["--baseline-commit", "abc"],
                     self.paired + ["--baseline-dll", self.inputs["candidate"]],
                     self.paired + ["--commit", "a" * 40]):
            with self.subTest(args=args), patch("sys.stderr"), self.assertRaises(SystemExit):
                self.invoke(args)
            self.assertFalse(self.calls)
