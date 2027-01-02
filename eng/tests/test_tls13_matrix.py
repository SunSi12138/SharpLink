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

    def test_plaintext_covers_v3_header_and_request_route(self):
        def sample(calls, size):
            return dict(calls=calls, bytes=size, atMost256Bytes=calls)

        def measure(sent, received):
            return matrix["write_metrics"](dict(pumpBatches=sample(2, sent + received),
                                                clientSslStreamWriteAsync=sample(1, sent),
                                                serverSslStreamWriteAsync=sample(1, received)),
                                           1, 1, "low-latency")

        self.assertEqual(measure(24, 16)["plaintextBytesPerRpc"], 40)
        for sent, received in ((23, 16), (24, 15)):
            with self.subTest(sent=sent, received=received), self.assertRaises(ValueError):
                measure(sent, received)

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
                                     "--baseline-commit", matrix["BASELINE"], "--commit", "b" * 40]

    def invoke(self, args, change=None, at_call=2):
        self.calls = []

        def synthesize(command, *, env, **kwargs):
            _, dll, _, auth, workers, operations, mode, profile, path, *payload = command
            size = args[args.index("--payload-kib") + 1] if "--payload-kib" in args else "0"
            self.assertEqual(payload, [] if size == "0" else [size])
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
            if payload:
                report["shape"] = f"prepared-generated-unary-memory-byte-{size}kib-to-int32"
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
                client = dict(calls=calls, bytes=(int(size) * 1024 + 32) * count,
                              atMost256Bytes=0 if payload else calls)
                server = dict(calls=calls, bytes=32 * count, atMost256Bytes=calls)
                report["writes"] = dict(pumpBatches={k: client[k] + server[k] for k in client},
                                        clientSslStreamWriteAsync=client, serverSslStreamWriteAsync=server)
            if change and len(self.calls) == at_call:
                change(report, raw)
            matrix["write_json"](raw, report)

        self.output = self.root / f"out-{len(list(self.root.iterdir()))}"
        with patch.object(sys, "argv", ["matrix", "--output", str(self.output)] + args), \
                patch("platform.platform", return_value="synthetic"), \
                patch("subprocess.Popen", side_effect=AssertionError("Unexpected external command")), \
                patch("subprocess.check_output", return_value="b" * 40), \
                patch("subprocess.run", side_effect=synthesize), patch("builtins.print"):
            return matrix["main"]()

    def test_single_keeps_existing_defaults_and_layout(self):
        self.assertEqual(self.invoke(self.single), 0)
        manifest = matrix["read_json"](self.output / "manifest.json")
        self.assertEqual(manifest["concurrency"], [1, 8, 32])
        self.assertEqual(manifest["repeat"], 1)
        self.assertEqual(len(matrix["read_json"](self.output / "summary.json")["runs"]), 24)

    def test_zero_payload_preserves_add_command_and_evidence(self):
        self.assertEqual(self.invoke(self.paired + ["--payload-kib", "0", "--concurrency", "1"]), 0)
        for directory in (self.output, self.output / "baseline", self.output / "candidate"):
            for name in ("manifest.json", "summary.json"):
                data = matrix["read_json"](directory / name)
                self.assertNotIn("payloadKiB", data)
                self.assertNotIn("shape", data)
                self.assertEqual(data["schemaVersion"], 1 if directory == self.output else 2)

    def test_one_payload_per_single_or_paired_matrix(self):
        for size in (4, 16, 64):
            with self.subTest(size=size):
                paired = size == 16
                args = self.paired if paired else self.single
                self.assertEqual(self.invoke(args + ["--payload-kib", str(size), "--concurrency", "8"]), 0)
                directories = [self.output]
                if paired:
                    directories.extend([self.output / "baseline", self.output / "candidate"])
                for directory in directories:
                    for name in ("manifest.json", "summary.json"):
                        data = matrix["read_json"](directory / name)
                        self.assertEqual(data["payloadKiB"], size)
                        self.assertEqual(data["shape"], f"prepared-generated-unary-memory-byte-{size}kib-to-int32")
                    self.assertIn(f"{size} KiB", (directory / "summary.md").read_text(encoding="utf-8"))
                self.assertEqual(len(self.calls), 32 if paired else 8)
                if paired:
                    self.assertEqual([v for _, v in self.calls], ["baseline", "candidate"] * 8 +
                                     ["candidate", "baseline"] * 8)

    def test_mismatched_shape_or_reversed_commit_rejected(self):
        args = self.paired + ["--concurrency", "1", "--payload-kib", "16"]
        for at_call, field, value in (
            (2, "shape", "prepared-generated-unary-int32-int32-to-int32"),
            (10, "shape", "prepared-generated-unary-memory-byte-4kib-to-int32"),
            (17, "commit", matrix["BASELINE"]),  # Even repetition must start with the candidate.
            (18, "commit", "b" * 40),
        ):
            with self.subTest(at_call=at_call):
                self.assertEqual(self.invoke(args, lambda report, raw: report.update({field: value}), at_call), 1)
                summary = matrix["read_json"](self.output / "summary.json")
                self.assertIn(f"Expected {field}", summary["error"])
                self.assertFalse(summary["passed"])

    def test_pair_requires_exact_directional_totals_in_both_orders(self):
        def change(report, raw):
            report["writes"]["clientSslStreamWriteAsync"]["bytes"] += 1
            report["writes"]["serverSslStreamWriteAsync"]["bytes"] -= 1

        for at_call in (10, 26):
            with self.subTest(at_call=at_call):
                args = self.paired + ["--concurrency", "1", "--payload-kib", "4"]
                self.assertEqual(self.invoke(args, change, at_call), 1)
                summary = matrix["read_json"](self.output / "summary.json")
                self.assertIn("plaintext byte totals in pair", summary["error"])
                self.assertFalse(summary["passed"])

    def test_reject_wrong_request_or_reply_bytes_with_consistent_pump_total(self):
        def change(report, raw):
            writes = report["writes"]
            for key, size in (("clientSslStreamWriteAsync", request), ("serverSslStreamWriteAsync", reply)):
                writes[key]["bytes"] = size * report["operations"]
                writes[key]["atMost256Bytes"] = writes[key]["calls"] if size <= 256 else 0
            writes["pumpBatches"]["bytes"] = (request + reply) * report["operations"]
            writes["pumpBatches"]["atMost256Bytes"] = sum(
                writes[k]["atMost256Bytes"] for k in ("clientSslStreamWriteAsync", "serverSslStreamWriteAsync"))

        for request, reply, side in ((32, 32, "client"), (4096, 32, "client"), (16416, 32, "client"),
                                     (4128, 4, "server"), (4128, 4128, "server"), (32, 4128, "client")):
            with self.subTest(request=request, reply=reply):
                args = self.single + ["--concurrency", "1", "--payload-kib", "4"]
                self.assertEqual(self.invoke(args, change, at_call=5), 1)
                summary = matrix["read_json"](self.output / "summary.json")
                self.assertIn(f"Unexpected {side} plaintext bytes", summary["error"])
                self.assertFalse(summary["passed"])

    def test_invalid_payload_fails_before_execution(self):
        for values in ([], ["-1"], ["1"], ["8"], ["4.0"], ["04"], ["4", "16"], ["4", "--payload-kib", "16"]):
            with self.subTest(values=values), patch("sys.stderr"), self.assertRaises(SystemExit):
                self.invoke(self.single + ["--payload-kib"] + values)
            self.assertFalse(self.calls)
            self.assertFalse(self.output.exists())

    def test_adjacent_order_and_candidate_minus_baseline(self):
        self.assertEqual(self.invoke(self.paired), 0)
        plan = matrix["read_json"](self.output / "manifest.json")
        summary = matrix["read_json"](self.output / "summary.json")
        self.assertTrue(summary["passed"])
        self.assertEqual(summary["commits"], dict(baseline=matrix["BASELINE"], candidate="b" * 40))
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
            ("commit", lambda report, raw: report.update(commit=matrix["BASELINE"])),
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
        for args in (self.paired[:-2], self.paired[:-4], self.single + ["--baseline-commit", matrix["BASELINE"]],
                     self.paired + ["--repeat", "1"], self.paired + ["--baseline-commit", "abc"],
                     self.paired + ["--baseline-commit", "a" * 40],
                     self.paired + ["--baseline-dll", self.inputs["candidate"]],
                     self.paired + ["--commit", matrix["BASELINE"]]):
            with self.subTest(args=args), patch("sys.stderr"), self.assertRaises(SystemExit):
                self.invoke(args)
            self.assertFalse(self.calls)
