"""Negative controls for backend coverage, tail samples and unload evidence."""

import json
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

    @staticmethod
    def replay():
        def slots():
            return dict(left=dict(Items=2, Ends=1, Cancellations=0, Disposals=1),
                        right=dict(Items=1, Ends=0, Cancellations=1, Disposals=1),
                        output=dict(Items=2, Ends=0, Cancellations=1, Disposals=1))

        def row():
            before = slots()
            before["right"]["Cancellations"] = 0
            return dict(traces=list(MATRIX["TRACES"]), ReservedStreamBytes=0, remoteBytes=0, Active=0, Queued=0,
                        counts=dict(Products=2, Rows=4, Posts=1, ValidPosts=1, Sums=1, Joins=8, JoinExits=8),
                        creditRace=dict(inputBytes=65536, outputBytes=65536, pausedCancellations=0,
                                        server=slots(), **slots()),
                        cancelBeforeCredit=dict(inputBytes=0, outputBytes=65536, pausedCancellations=1,
                                                server=slots(), **before))

        results = {backend: row() for backend in MATRIX["BACKENDS"]}
        unload = dict(generations=8, cycles=1, types=0, assemblies=0, contexts=0)
        return dict(results=results, disconnects=list(results), unload=unload)

    def test_replay_requires_three_matching_backends_and_physical_release(self):
        result = self.replay()
        results, unload = result["results"], result["unload"]
        check = MATRIX["validate_matrix"]
        check(result)
        for target, change in ((result, dict(disconnects=["static"])), (unload, dict(types=1)),
                               (unload, dict(generations=0)), (results["interpreted"], dict(remoteBytes=1)),
                               (results["static"], dict(traces=[])), (results["emit"]["counts"], dict(Joins=7)),
                               (results["static"], dict(Queued=1)), (results["emit"], dict(Active=False)),
                               (unload, dict(cycles=21)), (unload, dict(cycles=1.0)),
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

    def test_both_credit_orders_require_every_slot_at_both_ends(self):
        result = self.replay()
        check = MATRIX["validate_matrix"]
        for backend, row in result["results"].items():
            before = row["cancelBeforeCredit"]
            for change in (dict(inputBytes=65536), dict(outputBytes=0), dict(pausedCancellations=0),
                           dict(pausedCancellations=True), dict(server={})):
                with self.subTest(backend=backend, change=change), patch.dict(before, change), self.assertRaises(ValueError):
                    check(result)
            for order in ("creditRace", "cancelBeforeCredit"):
                for end in (row[order], row[order]["server"]):
                    for slot in ("left", "right", "output"):
                        for key, value in end[slot].items():
                            with (self.subTest(backend=backend, order=order, slot=slot, key=key),
                                  patch.dict(end[slot], {key: value + 1}), self.assertRaises(ValueError)):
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
            (service, dict(Calls=33)), (service, dict(Calls=32.0)), (client, dict(layouts=layouts[:-1])), (client, dict(rows={})),
            (rows["Utc/empty"], dict(emit=rows["Utc/default"]["emit"])),
            (rows["Local/items"], dict(interpreted=utc)),
            (rows["Unspecified/items"], dict(static=utc)),
            (rows["Utc/items"], dict.fromkeys(MATRIX["BACKENDS"], utc[:-2])),
        ):
            with self.subTest(change=change), patch.dict(target, change), self.assertRaises(ValueError):
                check(service, client)

    @staticmethod
    def profile(backend):
        cold, hot = {}, {}
        for name, outputs in MATRIX["METHODS"].items():
            cold[name] = dict(Us=10, Bytes=100, firstUs=5 if outputs else None)
            hot[name] = dict(latenciesUs=list(range(100, 0, -1)), firstUs=[1] * 100 if outputs else None,
                             Outputs=outputs, batchUs=10000, Bytes=32000, cpuMs=1, rssBytes=1024)
        setup = ("proxy", "prepare") if backend == "static" else ("discover", "prepare", "plan", "bindMethods")
        return dict(backend=backend, setup={name: dict(Us=1, Bytes=1024) for name in setup},
                    samples=dict(cold=cold, hot=hot))

    def test_latency_nearest_rank_counts_and_per_output_denominator(self):
        result = self.profile("emit")
        cold, hot = result["samples"].values()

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

    def test_saved_rotations_require_matching_processes_and_recomputed_summary(self):
        def process(pipe, result):
            return dict(pipe=f"{pipe:032x}", serverGC=False, runtime=".NET 11.0.1", result=result)

        corpus = dict(rows=dict(MATRIX["type_vectors"]()),
                      layouts=[258, 264, 266, 277, 278, 279, 280, 282, 282, 283, 283, 284, 285, 286])
        types = dict(host=process(1, dict(Calls=32)), client=process(1, corpus))
        raw = []
        for number, order in enumerate(("sie", "ies", "esi", "sie", "ies"), 1):
            for key in order:
                client = self.profile(dict(s="static", i="interpreted", e="emit")[key])
                client["samples"]["hot"]["JoinAsync"]["Bytes"] *= number
                host = dict.fromkeys(("Products", "Rows", "Sums", "Posts", "ValidPosts", "Joins", "JoinExits"), 102)
                pipe = len(raw) + 2
                raw.append(dict(round=number, host=process(pipe, host), client=process(pipe, client)))

        args = ("net11.0", 100, 1, 5)
        data = dict(framework="net11.0", calls=100, warmup=1, rounds=5, raw=raw, types=types,
                    matrix=process(0, self.replay()))
        data["summary"] = MATRIX["summarize_results"](data, *args)
        validate = MATRIX["validate_results"]
        validate(json.loads(json.dumps(data)), *args)
        bounds = data["summary"]["emit"]["JoinAsync"]["bytesPerOutput"]
        self.assertEqual(bounds, dict(min=20, median=60, max=100))
        for target, change in (
            (data, dict(rounds=5.0)), (data, dict(warmup=True)), (data, dict(calls=101)),
            (data, dict(raw=raw[:-1])), (data, dict(raw=[raw[1], raw[0], *raw[2:]])),
            (data, dict(raw=[*raw[:9], dict(raw[0], round=4), *raw[10:]])),
            (data, dict(summary={})), (bounds, dict(median=61)), (bounds, dict(max=99)),
            (types["host"], dict(pipe=raw[0]["host"]["pipe"])), (types["client"], dict(runtime=".NET 10.0.1")),
            (data["matrix"]["result"]["unload"], dict(assemblies=1)), (corpus, dict(rows={})),
            (raw[0], dict(round=True)), (raw[10], dict(host=raw[11]["host"])),
            (raw[-1]["client"], dict(runtime=".NET 11.0.2")), (raw[-1]["host"], dict(serverGC=0)),
            (raw[-1]["host"]["result"], dict(JoinExits=102.0)), (raw[-1]["host"]["result"], dict(ValidPosts=101)),
            (raw[-1]["client"]["result"]["samples"]["hot"]["JoinAsync"], dict(latenciesUs=[10] * 99)),
            (raw[-1]["client"]["result"]["samples"]["cold"]["RowsAsync"], dict(firstUs=11)),
            (raw[-1]["client"]["result"]["setup"]["proxy"], dict(Us=2)),
        ):
            with self.subTest(fields=list(change)), patch.dict(target, change), self.assertRaises(ValueError):
                validate(data, *args)

        with patch.dict(data, rounds=4, raw=raw[:12]), self.assertRaises(ValueError):
            validate(data, "net11.0", 100, 1, 4)
        del raw[-1]["host"]["result"]["Products"]
        with self.assertRaises(ValueError):
            validate(data, *args)


if __name__ == "__main__":
    unittest.main()
