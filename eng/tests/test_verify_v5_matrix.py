"""Negative controls for backend coverage, tail samples and unload evidence."""

from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from zipfile import ZipFile
from unittest.mock import patch

ENG = Path(__file__).resolve().parents[1]
with patch.object(sys, "path", [str(ENG), *sys.path]):
    MATRIX = runpy.run_path(str(ENG / "verify-v5-matrix.py"))


class MatrixTests(unittest.TestCase):
    def test_build_checks_deployed_dlls_against_the_requested_framework_in_each_package(self):
        version = "5.0.0"
        with tempfile.TemporaryDirectory() as temp:
            feed = Path(temp)
            output = feed / "out"
            output.mkdir()
            for name in MATRIX["CONSUMER"]["closure"]((MATRIX["PACKAGE"],)):
                with ZipFile(feed / f"{name}.{version}.nupkg", "w") as package:
                    for assembly in MATRIX["assemblies"](name):
                        dll = f"{assembly}.dll"
                        for framework in MATRIX["TARGETS"]:
                            package.writestr(f"lib/{framework}/{dll}", f"{framework}/{dll}")
                        (output / dll).write_bytes(f"net11.0/{dll}".encode())

            def check():
                MATRIX["verify_binaries"](output, "net11.0", feed, version)

            check()
            extra = output / "SharpLink.Generator.dll"
            extra.write_bytes(b"analyzer")
            with self.assertRaises(ValueError):
                check()
            extra.unlink()
            for dll in ("SharpLink.Client.dll", "SharpLink.Server.dll", "SharpLink.DynamicClient.Emit.dll"):
                original = (output / dll).read_bytes()
                (output / dll).write_bytes(f"net10.0/{dll}".encode())
                with self.subTest(dll=dll), self.assertRaises(ValueError):
                    check()
                (output / dll).write_bytes(original)

    def test_replay_requires_three_matching_backends_and_physical_release(self):
        def row():
            return dict(traces=MATRIX["TRACES"], ReservedStreamBytes=0, remoteBytes=0,
                        counts=dict(Products=2, Rows=4, Posts=1, ValidPosts=1, Sums=1, Joins=7, JoinExits=7),
                        creditRace=dict(inputBytes=65536, outputBytes=65536,
                                        left=dict(Items=2, Ends=1, Cancellations=0, Disposals=1),
                                        right=dict(Items=1, Ends=0, Cancellations=1, Disposals=1),
                                        output=dict(Items=2, Ends=0, Cancellations=1, Disposals=1)))

        results = {backend: row() for backend in MATRIX["BACKENDS"]}
        unload = dict(generations=8, types=0, assemblies=0, contexts=0)
        result = dict(results=results, disconnects=list(results), unload=unload)
        check = MATRIX["validate_matrix"]
        check(result)
        for target, change in ((result, dict(disconnects=["static"])), (unload, dict(types=1)),
                               (unload, dict(generations=0)), (results["interpreted"], dict(remoteBytes=1)),
                               (results["static"], dict(traces=[])), (results["emit"]["counts"], dict(Joins=8)),
                               (unload, dict(contexts=False)), (results["static"], dict(ReservedStreamBytes=False)),
                               (results["interpreted"]["counts"], dict(ValidPosts=True)),
                               (results["static"], dict(creditRace={})),
                               (results["emit"]["creditRace"], dict(inputBytes=0)),
                               (results["interpreted"]["creditRace"], dict(outputBytes=0)),
                               (results["static"]["creditRace"]["left"], dict(Ends=2)),
                               (results["emit"]["creditRace"]["right"], dict(Cancellations=True)),
                               (results["emit"]["creditRace"]["right"], dict(Items=2)),
                               (results["interpreted"]["creditRace"]["output"], dict(Disposals=2)),
                               (results["interpreted"]["creditRace"]["output"], dict(Ends=1))):
            with self.subTest(change=change), patch.dict(target, change), self.assertRaises(ValueError):
                check(result)

    def test_type_corpus_requires_exact_layouts_bytes_states_and_local_rejection(self):
        rows = dict(MATRIX["type_vectors"]())
        service = dict(Calls=32)
        layouts = [258, 264, 266, 277, 278, 279, 280, 282, 282, 283, 283, 284, 285, 286]
        client = dict(rows=rows, layouts=layouts)
        check = MATRIX["validate_types"]
        check(service, client)
        self.assertEqual(len({row["static"] for row in rows.values()}), 12)
        utc = rows["Utc/items"]["static"]
        self.assertIn("33221100554477668899AABBCCDDEEFF", utc)
        self.assertIn("00112233445566778899AABBCCDDEEFF", utc)
        for target, change in (
            (service, dict(Calls=33)), (client, dict(layouts=layouts[:-1])), (client, dict(rows={})),
            (rows["Utc/empty"], dict(emit=rows["Utc/default"]["emit"])),
            (rows["Local/items"], dict(interpreted=utc)),
            (rows["Unspecified/items"], dict(static=utc)),
            (rows["Utc/items"], dict.fromkeys(MATRIX["BACKENDS"], utc[:-2])),
        ):
            with self.subTest(change=change), patch.dict(target, change), self.assertRaises(ValueError):
                check(service, client)

    def test_latency_nearest_rank_counts_and_per_output_denominator(self):
        cold, hot = {}, {}
        for name, outputs in MATRIX["METHODS"].items():
            cold[name] = dict(Us=10, Bytes=100, firstUs=5 if outputs else None)
            hot[name] = dict(latenciesUs=list(range(100, 0, -1)), firstUs=[1] * 100 if outputs else None,
                             Outputs=outputs, batchUs=10000, Bytes=32000, cpuMs=1, rssBytes=1024)
        result = dict(backend="emit", setup={name: dict(Us=1, Bytes=1024) for name in
                                            ("discover", "prepare", "plan", "bindMethods")},
                      samples=dict(cold=cold, hot=hot))

        def summary():
            return MATRIX["summarize"](result, "emit", 100)

        join = summary()["JoinAsync"]
        self.assertEqual((join["p50Us"], join["p99Us"], join["p999Us"]), (50, 99, 100))
        self.assertEqual((join["bytesPerCall"], join["bytesPerOutput"]), (320, 20))
        self.assertEqual((join["callsPerSecond"], join["outputsPerSecond"]), (10_000, 160_000))
        for change in (dict(firstUs=[1] * 99), dict(latenciesUs=[float("nan")] * 100),
                       dict(firstUs=[101] * 100), dict(Outputs=0), dict(batchUs=0),
                       dict(batchUs=5049), dict(latenciesUs=[True] * 100), dict(firstUs=[True] * 100),
                       dict(Bytes=1.5), dict(cpuMs=False), dict(rssBytes=True)):
            with self.subTest(change=change), patch.dict(hot["JoinAsync"], change), self.assertRaises(ValueError):
                summary()
        # A valid serial window may have no measurable overhead. Use decimal
        # microseconds to exercise the Stopwatch to JSON conversion boundary.
        with patch.dict(hot["JoinAsync"], latenciesUs=[1.1] * 100, batchUs=110):
            self.assertEqual(summary()["JoinAsync"]["p99Us"], 1.1)
        with patch.dict(cold["RowsAsync"], firstUs=True), self.assertRaises(ValueError):
            summary()
        with patch.dict(result["setup"]["plan"], Bytes=True), self.assertRaises(ValueError):
            summary()
        with patch.dict(result, backend="interpreted"), self.assertRaises(ValueError):
            summary()


if __name__ == "__main__":
    unittest.main()
