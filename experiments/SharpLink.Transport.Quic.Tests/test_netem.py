"""Offline checks for the paired probe. These tests never create a network namespace."""

from contextlib import redirect_stderr
from copy import deepcopy
from io import StringIO
import json
from pathlib import Path
import runpy
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch


runner = runpy.run_path(str(Path(__file__).with_name("run-netem.py")))


class EvidenceTests(unittest.TestCase):
    def test_udp_segmentation_must_be_explicitly_off(self):
        verify = runner["verify_offloads"]
        flags = ("tcp-segmentation-offload: off\ngeneric-segmentation-offload: off\n"
                 "generic-receive-offload: off\n")
        for extra in ("", "\ttx-udp-segmentation: on", "\ttx-udp_tnl-segmentation: off"):
            with self.assertRaises(RuntimeError):
                verify(flags + extra, "test")
        verify(flags + "\ttx-udp-segmentation: off [fixed]\n", "test")

    def test_enablement_requires_all_four_features(self):
        flags = ("tcp-segmentation-offload: on\ngeneric-segmentation-offload: on\n"
                 "generic-receive-offload: on\n\ttx-udp-segmentation: on\n")
        runner["verify_offloads"](flags, "test", True)
        with self.assertRaises(RuntimeError):
            runner["verify_offloads"](flags.replace("on", "off", 1), "test", True)

    def test_shared_and_separate_parents(self):
        check = runner["validate_streams"]
        shared = ["a" * 32 + f"/{i}" for i in (8, 0, 4)]
        split = [c * 32 + "/0" for c in "abc"]
        check(shared, [v.replace("a", "b") for v in shared], "quic", 3)
        check(split, [v.replace("a", "d") for v in split], "quic-split", 3)
        for mode, ids in (("quic", split), ("quic", shared[:2] + ["a" * 32 + "/16"]),
                          ("quic-split", shared), ("quic-split", split[:2] + [split[0]])):
            with self.subTest(mode=mode, ids=ids), self.assertRaises(RuntimeError):
                check(ids, ids, mode, 3)

    def test_shard_workload_and_single_dll(self):
        def parse(*extra):
            argv = ["probe", "--scenario", "shards", "--mode", "p99", "--dll", __file__, "--output", "unused"]
            with patch("sys.argv", argv + list(extra)), redirect_stderr(StringIO()):
                return runner["options"]()

        default = parse()
        self.assertEqual((default.rounds, default.count, default.warmup, default.sessions, default.concurrency),
                         (4, 3000, 0, 3, 16))
        for args in (default, parse("--rounds", "8", "--concurrency", "64")):
            for mode, parents in (("split", 3), ("shared", 1), ("three", 3), ("eight", 8)):
                arm = runner["shard_options"](args, "quic:" + mode)
                self.assertEqual((arm.dll, arm.concurrency, arm.parents), (args.dll, args.concurrency, parents))
                self.assertEqual(arm.sessions, 3 if mode == "split" else args.concurrency)
                self.assertEqual(args.sessions, 3)
        for change in (("--mode", "smoke"), ("--rounds", "6"), ("--sessions", "8"), ("--concurrency", "32"),
                       ("--count", "3003"), ("--warmup", "1"), ("--baseline-dll", __file__),
                       ("--clean-link",), ("--measure-pressure",)):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                parse(*change)

    def test_shard_settings_only_reach_the_balanced_client(self):
        settings = runner["probe_settings"]
        counters = ("SHARPLINK_QUIC_COUNTERS=1",)
        self.assertEqual(settings(SimpleNamespace(scenario="paired"), "client", "quic", None), counters)
        for n in (1, 3, 8):
            args = SimpleNamespace(scenario="shards", parents=n)
            self.assertEqual(settings(args, "server", "quic", None), counters)
            self.assertEqual(settings(args, "client", "quic", None), counters + (f"SHARPLINK_QUIC_PARENTS={n}",))
        for n, transport, window in ((2, "quic", None), (3, "quic-split", None), (3, "quic", "baseline")):
            with self.assertRaises(RuntimeError):
                settings(SimpleNamespace(scenario="shards", parents=n), "client", transport, window)

    def test_shard_topology_checks_each_parent_on_each_side(self):
        def ids(start, sizes):
            return [f"{p:032x}/{4 * i}" for p, size in enumerate(sizes, start) for i in range(size)]

        validate = runner["validate_streams"]
        for sizes in ([1] * 3, [16], [5, 6, 5], [21, 21, 22], [2] * 8, [8] * 8):
            validate(ids(1, sizes), ids(20, sizes[::-1])[::-1], "quic", sum(sizes), len(sizes))
        good = ids(1, [6, 5, 5])
        # Swap stream numbers without changing the flattened multiset or parent sizes.
        swapped = good[:]
        swapped[5] = f"{1:032x}/16"
        swapped[10] = f"{2:032x}/20"
        for bad in (swapped, ids(1, [6, 6, 4]), ids(1, [8, 8]), good[:-1], good[:-1] + [f"{3:032x}/24"],
                    good[:-1] + ["broken/16"], good[:-1] + [f"{3:032x}/016"]):
            for pair in ((bad, good), (good, bad)):
                with self.assertRaises(RuntimeError):
                    validate(*pair, "quic", 16, 3)

        args = SimpleNamespace(scenario="shards", parents=3, sessions=16, concurrency=16, count=3000, warmup=0)
        hits = dict.fromkeys(ids(10, [5, 5, 6]), 187)
        hits[next(iter(hits))] += 8
        sample = dict(transport="quic", sessions=16, concurrency=16, count=3000, warmup=0, workload="mixed",
                      topologyValid=True, authenticated=True, errors=0, workers=None, physicalConnections=3,
                      dialAttempts=16, streamsOpened=16, sessionIds=good, callsPerServerSession=hits)
        runner["validate_topology"](sample, args, "quic")
        for change in (dict(dialAttempts=17), dict(streamsOpened=17), dict(physicalConnections=1),
                       dict(transport="quic-split"), dict(workers=[0]), dict(sessionIds=good[:-1]),
                       dict(callsPerServerSession=hits | {next(iter(hits)): 0})):
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                runner["validate_topology"](sample | change, args, "quic")

    def test_shard_order_and_paired_ratios(self):
        scales = {"quic:split": 1, "quic:shared": 2, "quic:three": 4, "quic:eight": 8}
        order = runner["run_order"]("shards", 4)
        self.assertEqual(runner["run_order"]("shards", 8), order * 2)
        for column in zip(*order, strict=True):
            self.assertCountEqual(column, scales.keys())
        self.assertCountEqual([(a, b) for row in order for a, b in zip(row, row[1:])],
                              [(a, b) for a in scales for b in scales if a != b])
        rows = []
        for n, arms in enumerate(order, 1):
            for arm in arms:
                scale = scales[arm] * n
                rows.append(dict(arm=arm, round=n, cipherSuite="AES", probeSha256="same", throughput=scale,
                                 prepareUs=100 * scale, cpu=dict(totalUsPerRpc=4 / scale, allocatedBytesPerRpc=scale),
                                 metrics={k: dict(p99Us=16 / scale) for k in runner["KINDS"]}))
        controls = runner["controls"]
        result = controls(rows, order, "shards")
        expected = {"quic:three/quic:split": 4, "quic:three/quic:shared": 2,
                    "quic:eight/quic:three": 2, "quic:eight/quic:split": 8}
        self.assertEqual(set(result), set(expected))
        for pair, r in expected.items():
            ratios = dict(throughput=r, preparation=r, cpu=1 / r, allocated=r,
                          unaryP99=1 / r, namedP99=1 / r, duplexP99=1 / r)
            self.assertEqual(result[pair], dict(ratios=[ratios] * 4, median=ratios))
        for change in (dict(probeSha256="other"), dict(cipherSuite="other"), dict(prepareUs=0),
                       dict(throughput=float("nan")), dict(cpu=rows[0]["cpu"] | dict(totalUsPerRpc=-1)),
                       dict(cpu=rows[0]["cpu"] | dict(allocatedBytesPerRpc=0)),
                       dict(metrics=rows[0]["metrics"] | dict(duplex=dict(p99Us=float("inf"))))):
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                controls([rows[0] | change] + rows[1:], order, "shards")
        for invalid in (rows[:-1], rows[::-1]):
            with self.assertRaises(RuntimeError):
                controls(invalid, order, "shards")

    def test_density_parameters_and_client_settings(self):
        def parse(*extra):
            argv = ["probe", "--scenario", "density", "--mode", "p99", "--dll", __file__, "--output", "unused"]
            with patch("sys.argv", argv + list(extra)), redirect_stderr(StringIO()):
                return runner["options"]()

        settings = runner["probe_settings"]
        counters = ("SHARPLINK_QUIC_COUNTERS=1",)
        for args, sizes in ((parse(), [8, 12, 16]), (parse("--concurrency", "64"), [8, 16, 64])):
            self.assertEqual((args.rounds, args.count, args.warmup, args.sessions), (8, 3000, 0, 8))
            self.assertEqual(runner["density_arms"](args.concurrency),
                             {"tcp:8": 8, **{f"quic:{n}": n for n in sizes}})
            args.parents = 8
            for role in ("client", "server"):
                self.assertEqual(settings(args, role, "tcp", None), ())
            for sessions in sizes:
                args.sessions = sessions
                self.assertEqual(settings(args, "server", "quic", None), counters)
                self.assertEqual(settings(args, "client", "quic", None), counters + ("SHARPLINK_QUIC_PARENTS=8",))
            for transport, sessions, parents, window in (("tcp", 16, 8, None), ("quic-split", 8, 8, None),
                                                         ("quic", 8, 1, None), ("quic", 8, 8, "stream"),
                                                         ("quic", 64 if args.concurrency == 16 else 12, 8, None)):
                args.sessions, args.parents = sessions, parents
                with self.assertRaises(RuntimeError):
                    settings(args, "client", transport, window)
        for change in (("--mode", "smoke"), ("--rounds", "4"), ("--sessions", "3"), ("--concurrency", "32"),
                       ("--count", "3003"), ("--warmup", "1"), ("--baseline-dll", __file__),
                       ("--clean-link",), ("--measure-pressure",)):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                parse(*change)

    def test_density_and_initial_tcp_require_tls_receipts_and_measured_coverage(self):
        args = SimpleNamespace(scenario="density", mode="p99", concurrency=16, sessions=8, parents=8, count=3000, warmup=0)
        ids = [f"{i:032x}" for i in range(1, 9)]
        remote = [f"{i:032x}" for i in range(11, 19)]
        hits = dict.fromkeys(remote, 375)
        suites = ["TLS_AES_256_GCM_SHA384"] * 8
        cpu = dict(userMs=12, systemMs=6, elapsedMs=1000, allocatedBytes=500, quic=None)
        data = dict(runtime="test", transport="tcp", workload="mixed", count=3000, concurrency=16, warmup=0,
                    sessions=8, physicalConnections=8, dialAttempts=8, streamsOpened=None, workers=None, mapping=None,
                    authenticated=True, errors=0, topologyValid=True, sessionIds=ids, callsPerServerSession=hits,
                    serverSessionIds=remote * 375, operations=list(runner["KINDS"]) * 1000, window=None, cpu=cpu,
                    cipherSuites=suites, elapsedSeconds=1, throughput=3000, connectUs=1000000, firstCallUs=3,
                    prepareUs=50000, latencyUs=[10] * 3000, p50Us=10, p95Us=10, p99Us=10)
        report = dict(started=3001, duplicates=0, late=0, activeAtStop=0, active=0, incomplete=0, forced=0,
                      drained=True, cpu=cpu, window=None, calls=[
                          dict(id=i, sessionId=remote[i % 8], method="unary" if i < 0 else data["operations"][i],
                               leftItems=8 if i >= 0 and i % 3 else 0, rightItems=8 if i % 3 == 1 else 0,
                               outputItems=8 if i >= 0 and i % 3 == 2 else 0) for i in range(-1, 3000)])

        def validate(sample):
            return runner["validate"](sample, args, "tcp", Path("unused"), None)

        with patch.object(Path, "read_text", return_value=json.dumps(report)), patch.object(Path, "write_text"):
            result = validate(data)
            self.assertEqual(result["throughput"], 3000)
            self.assertEqual(result["server"]["measuredPerSession"], hits)
            for change in (dict(dialAttempts=9), dict(streamsOpened=0), dict(physicalConnections=7),
                           dict(workers=[0]), dict(mapping={"policy": "striped"}), dict(authenticated=False),
                           dict(sessionIds=ids[1:] + [ids[1]]), dict(sessionIds=ids[1:] + [ids[0] + "/0"]),
                           dict(callsPerServerSession=hits | {remote[0]: 0, remote[1]: 750}),
                           dict(callsPerServerSession=hits | {remote[0]: 376}),
                           dict(callsPerServerSession={k + "/0": v for k, v in hits.items()}),
                           dict(cipherSuites=suites[:-1]), dict(cipherSuites=["TLS_RSA_WITH_AES_128_CBC_SHA"] * 8),
                           dict(cipherSuites=suites[:-1] + ["TLS_AES_128_GCM_SHA256"]),
                           dict(throughput=1500, elapsedSeconds=2), dict(serverSessionIds=remote[::-1] * 375)):
                with self.subTest(field=next(iter(change))), self.assertRaises(RuntimeError):
                    validate(data | change)

        args.scenario, args.concurrency, args.initial = "initial", 64, 8
        report["clockHz"] = 10**6
        report["calls"][0]["started"] = 1050012
        startup = dict(maxConcurrentInitialConnections=8, readyBeforeDial=[0] * 8,
                       connectStarted=10, connectedAt=1000010, preparedAt=1050010, firstCallFinished=1050013,
                       measuredStarted=1100000, measuredFinished=2100000)
        data.update(concurrency=64, initial=startup, started=[1100000] * 3000,
                    finished=[1100010] * 3000, clockHz=10**6)
        with patch.object(Path, "read_text", return_value=json.dumps(report)), patch.object(Path, "write_text"):
            self.assertEqual(validate(data)["peakInitialConnections"], 8)
            for change in (dict(initial=None), dict(streamsOpened=8), dict(physicalConnections=1),
                           dict(cipherSuites=suites[:-1]), dict(serverSessionIds=remote[::-1] * 375)):
                with self.subTest(field=next(iter(change))), self.assertRaises(RuntimeError):
                    validate(data | change)

    def test_density_quic_verifies_both_sides_of_every_parent(self):
        def ids(start, sizes):
            return [f"{p:032x}/{4 * i}" for p, size in enumerate(sizes, start) for i in range(size)]

        for c, sizes in ((16, [1] * 8), (16, [1, 2] * 4), (64, [2] * 8), (64, [8] * 8)):
            n = sum(sizes)
            args = SimpleNamespace(scenario="density", parents=8, sessions=n, concurrency=c, count=3000, warmup=0)
            local, remote = ids(1, sizes), ids(11, sizes[::-1])
            hits = dict.fromkeys(remote, 3000 // n)
            hits[remote[0]] += 3000 % n
            sample = dict(transport="quic", sessions=n, concurrency=c, count=3000, warmup=0, workload="mixed",
                          topologyValid=True, authenticated=True, errors=0, workers=None, mapping=None,
                          physicalConnections=8, dialAttempts=n, streamsOpened=n, sessionIds=local,
                          callsPerServerSession=hits)
            validate = runner["validate_topology"]
            validate(sample, args, "quic")
            if n == 64:
                args.scenario, args.initial = "initial", 8
                validate(sample, args, "quic")
                args.parents = 1
                with self.assertRaises(RuntimeError):
                    validate(sample | dict(physicalConnections=1), args, "quic")
                validate(sample | dict(physicalConnections=1, sessionIds=ids(1, [64]),
                                       callsPerServerSession=dict(zip(ids(11, [64]), hits.values()))), args, "quic")
                args.scenario, args.parents = "density", 8
            wrong = hits.copy()
            wrong[f"{11:032x}/32"] = wrong.pop(remote[0])
            for change in (dict(dialAttempts=n + 1), dict(streamsOpened=n - 1), dict(physicalConnections=7),
                           dict(sessionIds=local[:-1] + [f"{8:032x}/32"]), dict(callsPerServerSession=wrong),
                           dict(sessionIds=ids(1, sizes[:-2] + [sizes[-2] - 1, sizes[-1] + 1]))):
                with self.assertRaises(RuntimeError):
                    validate(sample | change, args, "quic")

    def test_density_balanced_blocks_and_separate_startup_ratios(self):
        controls = runner["controls"]
        for c, middle in ((16, 12), (64, 16)):
            scales = {"tcp:8": 1, "quic:8": 2, f"quic:{middle}": 4, f"quic:{c}": 8}
            order = runner["run_order"]("density", 8, c)
            self.assertEqual(len(order), 8)
            for block in (order[:4], order[4:]):
                for column in zip(*block, strict=True):
                    self.assertCountEqual(column, scales)
                self.assertCountEqual([(a, b) for row in block for a, b in zip(row, row[1:])],
                                      [(a, b) for a in scales for b in scales if a != b])
            rows = []
            for n, arms in enumerate(order, 1):
                for arm in arms:
                    transport, sessions = arm.split(":")
                    scale = scales[arm] * n
                    rows.append(dict(arm=arm, round=n, transport=transport, pool=dict(sessions=int(sessions)),
                                     concurrency=c, physicalConnections=8, cipherSuite="AES", probeSha256="same",
                                     throughput=scale, connectUs=scale ** 2, prepareUs=1 / scale, firstCallUs=n,
                                     cpu=dict(totalUsPerRpc=4 / scale, allocatedBytesPerRpc=scale),
                                     metrics={k: dict(p99Us=16 / scale) for k in runner["KINDS"]}))
            result = controls(rows, order, "density")
            expected = {"quic:8/tcp:8": 2, f"quic:{middle}/quic:8": 2,
                        f"quic:{c}/quic:8": 4, f"quic:{c}/quic:{middle}": 2}
            self.assertEqual(set(result), set(expected))
            for pair, r in expected.items():
                ratios = dict(throughput=r, connect=r ** 2, preparation=1 / r, firstCall=1, cpu=1 / r,
                              allocated=r, unaryP99=1 / r, namedP99=1 / r, duplexP99=1 / r)
                self.assertEqual(result[pair], dict(ratios=[ratios] * 8, median=ratios))
            for change in (dict(cipherSuite="changed"), dict(probeSha256="other"), dict(connectUs=0),
                           dict(firstCallUs=float("nan")), dict(prepareUs=-1), dict(pool=dict(sessions=16)),
                           dict(physicalConnections=9), dict(transport="quic"), dict(concurrency=32)):
                with self.subTest(change=change), self.assertRaises(RuntimeError):
                    controls([rows[0] | change] + rows[1:], order, "density")
            for wrong, plan in ((rows[:-1], order), (rows[16:], order[:4]), (rows[::-1], order)):
                with self.assertRaises(RuntimeError):
                    controls(wrong, plan, "density")

    def test_initial_cli_and_client_only_settings(self):
        def parse(*extra):
            argv = ["probe", "--scenario", "initial", "--mode", "p99", "--dll", __file__, "--output", "unused"]
            with patch("sys.argv", argv + list(extra)), redirect_stderr(StringIO()):
                return runner["options"]()

        args = parse()
        self.assertEqual((args.rounds, args.concurrency, args.sessions, args.count, args.warmup,
                          args.delay_ms, args.loss_pct), (8, 64, 8, 3000, 0, 20, 0.1))
        for change in (("--mode", "smoke"), ("--rounds", "4"), ("--concurrency", "16"), ("--sessions", "64"),
                       ("--count", "300"), ("--warmup", "1"), ("--delay-ms", "10"), ("--loss-pct", "0.2"),
                       ("--baseline-dll", __file__), ("--clean-link",), ("--measure-pressure",)):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                parse(*change)
        settings = runner["probe_settings"]
        options = runner["initial_options"]
        for transport, sessions, parents in (("quic", 64, 8), ("quic", 64, 1), ("quic", 8, 8), ("tcp", 8, 8)):
            for limit in (1, 8):
                arm = options(args, f"{transport}:{sessions}:{parents}:{limit}")
                self.assertEqual((arm.dll, arm.sessions, arm.parents, arm.initial), (args.dll, sessions, parents, limit))
                server = ("SHARPLINK_QUIC_COUNTERS=1",) if transport == "quic" else ()
                client = server + (f"SHARPLINK_QUIC_INITIAL={limit}",)
                if transport == "quic":
                    client += (f"SHARPLINK_QUIC_PARENTS={parents}",)
                self.assertEqual(settings(arm, "server", transport, None), server)
                self.assertEqual(settings(arm, "client", transport, None), client)
                with self.assertRaises(RuntimeError):
                    settings(arm, "client", transport, "baseline")
        for bad in ("quic:8:1:8", "quic:16:8:8", "quic:64:3:8", "quic:64:8:4", "tcp:8:1:8",
                    "tcp:64:8:1", "quic-split:8:8:8"):
            with self.subTest(arm=bad), self.assertRaises(RuntimeError):
                options(args, bad)

    def test_initial_authenticated_batches_and_disjoint_clocks(self):
        check = runner["validate_initial"]
        args = SimpleNamespace(initial=8, sessions=64)
        ready = [i // 8 * 8 for i in range(64)]
        startup = dict(maxConcurrentInitialConnections=8, readyBeforeDial=ready, connectStarted=10,
                       connectedAt=90, preparedAt=110, firstCallFinished=120, measuredStarted=130,
                       measuredFinished=1130)
        data = dict(initial=startup, clockHz=10**6, connectUs=80, prepareUs=20, firstCallUs=10,
                    elapsedSeconds=0.001, started=[130, 140], finished=[1000, 1130])
        server = dict(clockHz=10**6, calls=[dict(id=-1, started=115)])
        self.assertEqual(check(data, server, args), dict(maxConcurrentInitialConnections=8, peakInitialConnections=8))
        partial = [i // 8 * 8 + (i % 8) // 2 for i in range(64)]
        result = check(data | dict(initial=startup | dict(readyBeforeDial=partial)), server, args)
        self.assertEqual(result["peakInitialConnections"], 5)
        serial = startup | dict(maxConcurrentInitialConnections=1, readyBeforeDial=list(range(64)))
        self.assertEqual(check(data | dict(initial=serial), server, SimpleNamespace(initial=1, sessions=64)),
                         dict(maxConcurrentInitialConnections=1, peakInitialConnections=1))
        for invalid in (ready[:-1], list(range(64)), [0] * 64, [1] + ready[1:], [False] + ready[1:],
                        ready[:8] + [7] + ready[9:], [0, 1] + ready[2:]):
            with self.assertRaises(RuntimeError):
                check(data | dict(initial=startup | dict(readyBeforeDial=invalid)), server, args)
        for change in (dict(initial=None), dict(initial=serial), dict(connectUs=100), dict(prepareUs=30),
                       dict(firstCallUs=float("nan")), dict(elapsedSeconds=0.0011), dict(started=[120]),
                       dict(finished=[1131]), dict(initial=startup | dict(measuredStarted=119))):
            with self.assertRaises(RuntimeError):
                check(data | change, server, args)
        with self.assertRaises(RuntimeError):
            check(data, server | dict(calls=[dict(id=-1, started=105)]), args)

    def test_initial_pairs_stay_adjacent_and_do_not_mix_topologies_or_timings(self):
        order = runner["run_order"]("initial", 8, 64)
        topologies = ("quic:64:8", "quic:64:1", "quic:8:8", "tcp:8:8")
        for column in zip(*order, strict=True):
            self.assertCountEqual(column, [f"{t}:{n}" for t in topologies for n in (1, 8)])
        rows = []
        for n, arms in enumerate(order, 1):
            self.assertCountEqual([a.rsplit(":", 1)[0] for a in arms[::2]], topologies)
            for a, b in zip(arms[::2], arms[1::2], strict=True):
                self.assertEqual(a.rsplit(":", 1)[0], b.rsplit(":", 1)[0])
            for arm in arms:
                transport, sessions, parents, limit = arm.split(":")
                scale = int(limit)
                rows.append(dict(arm=arm, round=n, transport=transport, pool=dict(sessions=int(sessions)),
                                 concurrency=64, physicalConnections=int(parents), cipherSuite="AES", probeSha256="same",
                                 maxConcurrentInitialConnections=scale, peakInitialConnections=scale,
                                 throughput=n, connectUs=80 * n / scale, prepareUs=scale * n, firstCallUs=2 * n,
                                 cpu=dict(totalUsPerRpc=5, allocatedBytesPerRpc=128),
                                 metrics={k: dict(p99Us=16) for k in runner["KINDS"]}))
        controls = runner["controls"]
        result = controls(rows, order, "initial")
        self.assertEqual(set(result), {f"{t}:8/{t}:1" for t in topologies})
        ratios = dict(connect=0.125, preparation=8, firstCall=1, throughput=1, cpu=1, allocated=1,
                      unaryP99=1, namedP99=1, duplexP99=1)
        for pair in result.values():
            self.assertEqual(pair, dict(ratios=[ratios] * 8, median=ratios))
        for change in (dict(cipherSuite="other"), dict(probeSha256="other"), dict(connectUs=0),
                       dict(firstCallUs=float("inf")), dict(prepareUs=-1), dict(pool=dict(sessions=8)),
                       dict(physicalConnections=1), dict(transport="tcp"), dict(concurrency=16),
                       dict(maxConcurrentInitialConnections=8), dict(peakInitialConnections=2)):
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                controls([rows[0] | change] + rows[1:], order, "initial")
        for invalid, plan in ((rows[:-1], order), (rows[:32], order[:4]), (rows[::-1], order),
                              (rows[:32] * 2, order[:4] * 2)):
            with self.assertRaises(RuntimeError):
                controls(invalid, plan, "initial")

    def test_cpu_and_protocol_counters(self):
        sample = dict(userMs=6, systemMs=4, elapsedMs=15)
        cost = runner["cpu_cost"](sample, sample, 1000)
        self.assertEqual((cost["totalUsPerRpc"], cost["systemUsPerRpc"]), (20, 8))
        for invalid in (None, -1, float("inf"), True):
            with self.assertRaises(RuntimeError):
                runner["cpu_cost"](sample, sample | {"userMs": invalid}, 1000)
        proto = runner["protocol_counters"](
            "Tcp: MaxConn OutSegs RetransSegs\nTcp: -1 500 5\n"
            "Udp: InErrors SndbufErrors RcvbufErrors OutDatagrams\nUdp: 3 1 2 300\n")
        self.assertEqual(proto["TcpRetransSegs"], 5)
        self.assertEqual(proto["UdpOutDatagrams"], 300)
        self.assertNotIn("UdpRetransSegs", proto)

    def test_balanced_orders_and_ratios(self):
        plan = runner["run_order"]("connections", 6)
        self.assertEqual(len(set(map(tuple, plan))), 6)
        for i in range(0, 6, 2):
            self.assertEqual(plan[i], plan[i + 1][::-1])
        for scenario in ("connections", "offloads"):
            order = runner["run_order"](scenario, 6)
            rows = []
            for n, arms in enumerate(order, 1):
                if scenario == "offloads":
                    for a, b in zip(arms[::2], arms[1::2], strict=True):
                        self.assertEqual(a.split(":")[0], b.split(":")[0])
                        self.assertEqual(a.endswith(":on"), n % 2 == 0)
                        self.assertNotEqual(a, b)
                for arm in arms:
                    scale = 2 if (arm == "quic-split" or arm.endswith(":on")) else 1
                    rows.append(dict(arm=arm, round=n, cipherSuite="AES", throughput=3 * scale,
                                     cpu={"totalUsPerRpc": 4 / scale},
                                     metrics={k: {"p99Us": 10 / scale} for k in runner["KINDS"]}))
            result = runner["controls"](rows, order, scenario)
            key = "quic-split/quic" if scenario == "connections" else "quic:on/quic:off"
            self.assertEqual(result[key]["median"], dict(throughput=2, cpu=0.5, unaryP99=0.5,
                                                        namedP99=0.5, duplexP99=0.5))
            with self.assertRaises(RuntimeError):
                runner["controls"](rows[:-1], order, scenario)
            with self.assertRaises(RuntimeError):
                runner["controls"](rows[::-1], order, scenario)
            rows[1]["cipherSuite"] = "changed"
            with self.assertRaises(RuntimeError):
                runner["controls"](rows, order, scenario)

    def test_worker_mapping_requires_nonoverlap_and_checks_every_route(self):
        order = runner["run_order"]("workers", 6)
        self.assertEqual(len(set(map(tuple, order))), 6)
        validate = runner["validate_mapping"]
        for policy in ("cyclic", "owned"):
            args = SimpleNamespace(scenario="workers", policy=policy, sessions=2, count=4)
            sample = dict(mapping=dict(policy=policy, rotation=0), workers=[0, 1, 1, 0],
                          serverSessionIds=["a/0", "a/4"] + (["a/4", "a/0"] if policy == "owned" else ["a/0", "a/4"]),
                          started=[1, 2, 3, 5], finished=[4, 3, 6, 8])
            validate(sample, args)
            for bad in (dict(workers=[0] * 4), dict(started=[1, 2, 2, 5]), dict(serverSessionIds=["a/0"] * 4)):
                with self.assertRaises(RuntimeError):
                    validate(sample | bad, args)

    def test_fanout_order_and_client_intervals(self):
        order = runner["run_order"]("fanout", 6)
        self.assertEqual(len(set(map(tuple, order))), 6)
        for i in range(0, 6, 2):
            self.assertEqual(order[i], order[i + 1][::-1])
            self.assertEqual(set(order[i]), {"quic:single", "quic:pool", "quic:wide"})
        load = runner["pool_load"]
        raw = dict(serverSessionIds=["a", "b", "a", "a"], started=[5, 1, 3, 7], finished=[7, 2, 6, 8],
                   sessions=2, concurrency=2)
        self.assertEqual(load(raw), dict(sessions=2, peakCallsPerSession=2, overlappingStarts=1))
        for change in (dict(sessions=3), dict(concurrency=1), dict(finished=[7, 2, 6, 7])):
            with self.assertRaises(RuntimeError):
                load(raw | change)

    def test_stream_io_validates_session_and_time(self):
        check = runner["validate_io"]
        interval = dict(started=10, finished=12, bytes=50, beforeBytes=0)
        bucket = dict(count=3, ticks=6, longest=[interval, interval, interval])
        stream = dict(sessionId="a", opened=5, lastAdvance=15, lastFlush=18,
                      consumedBytes=50, flushedBytes=80, readWait=bucket,
                      readHeld=bucket, readGap=bucket, flushWait=bucket, flushGap=bucket)
        check([stream], ["a"])
        with self.assertRaises(RuntimeError):
            check([stream], ["b"])
        for change in (dict(flushGap=bucket | {"ticks": 3}), dict(opened=11),
                       dict(readHeld=bucket | {"longest": [interval]}),
                       dict(readGap=bucket | {"count": 2, "longest": [interval] * 2})):
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                check([stream | change], ["a"])

    def test_class_isolation_and_striping_rotate_streams(self):
        validate = runner["validate_mapping"]
        orders = runner["run_order"]("mapping", 6)
        self.assertEqual(orders[1], orders[0][::-1])
        self.assertEqual(len(set(map(tuple, orders))), 6)
        for rotation in range(3):
            for policy, slots in [("striped", [0, 1, 2, 1, 2, 0, 2, 0, 1]),
                                  ("isolated", [0, 1, 2] * 3)]:
                args = SimpleNamespace(scenario="mapping", policy=policy, rotation=rotation)
                ids = [f"p/{4 * ((s + rotation) % 3)}" for s in slots]
                sample = dict(mapping=dict(policy=policy, rotation=rotation),
                              transport="quic", serverSessionIds=ids)
                validate(sample, args)
                with self.assertRaises(RuntimeError):
                    validate(sample | dict(serverSessionIds=ids[1:] + ids[:1]), args)
                order = ["a/0", "b/0", "c/0"]
                split = sample | dict(transport="quic-split",
                                      serverSessionIds=[order[(s + rotation) % 3] for s in slots])
                validate(split, args, order)
                with self.assertRaises(RuntimeError):
                    validate(split, args, order[1:] + order[:1])
                with self.assertRaises(RuntimeError):
                    validate(sample | dict(transport="quic-split", serverSessionIds=["p/0"] * 9), args)

    def test_paired_builds_preserve_topology_and_reverse_order(self):
        order = runner["run_order"]("builds", 4)
        rows = []
        for n, arms in enumerate(order, 1):
            if n % 2 == 0:
                self.assertEqual(arms, order[n - 2][::-1])
            for arm in arms:
                scale = 2 if arm.endswith(":head") else 1
                rows.append(dict(arm=arm, round=n, cipherSuite="AES", throughput=3 * scale,
                                 cpu={"totalUsPerRpc": 4 / scale, "allocatedBytesPerRpc": 128 / scale},
                                 metrics={k: {"p99Us": 10 / scale} for k in runner["KINDS"]}))
        result = runner["controls"](rows, order, "builds")
        self.assertEqual(set(result), {"quic:head/quic:base", "quic-split:head/quic-split:base"})
        for item in result.values():
            self.assertEqual(item["median"]["allocated"], 0.5)
            self.assertEqual(item["median"]["throughput"], 2)
        rows[1]["cipherSuite"] = "changed"
        with self.assertRaises(RuntimeError):
            runner["controls"](rows, order, "builds")

    def test_pool_build_comparisons_preserve_topology_and_separate_prepare(self):
        order = runner["run_order"]("cohort", 4)
        self.assertEqual(order, [["quic:base", "quic:head"], ["quic:head", "quic:base"]] * 2)
        rows = []
        for n, arms in enumerate(order, 1):
            for arm in arms:
                rows.append(dict(arm=arm, round=n, cipherSuite="AES", throughput=400,
                                 prepareUs=300 if arm.endswith(":head") else 1200,
                                 cpu={"totalUsPerRpc": 4, "allocatedBytesPerRpc": 1024},
                                 metrics={k: {"p99Us": 15} for k in runner["KINDS"]}))
        result = runner["controls"](rows, order, "cohort")
        self.assertEqual(set(result), {"quic:head/quic:base"})
        self.assertEqual(result["quic:head/quic:base"]["median"]["preparation"], 0.25)
        self.assertEqual(result["quic:head/quic:base"]["median"]["throughput"], 1)
        dedicated = [r | dict(arm=r["arm"].replace("quic:", "quic-split:"), probeSha256=r["arm"]) for r in rows]
        plan = runner["run_order"]("dedicated", 4)
        compare = runner["controls"]
        self.assertEqual(compare(dedicated, plan, "dedicated")["quic-split:head/quic-split:base"],
                         result["quic:head/quic:base"])
        with self.assertRaises(RuntimeError):
            compare(dedicated, plan[::-1], "dedicated")
        dedicated[-1]["probeSha256"] = "changed"
        with self.assertRaises(RuntimeError):
            compare(dedicated, plan, "dedicated")
        rows[-1]["prepareUs"] = 0
        with self.assertRaises(RuntimeError):
            runner["controls"](rows, order, "cohort")

    def test_dedicated_requires_independent_builds_and_eight_split_connections(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        base = Path(tmp.name) / Path(__file__).name
        base.touch()
        argv = ["probe", "--scenario", "dedicated", "--mode", "p99", "--dll", __file__, "--output", "unused"]

        def parse(*extra):
            with patch("sys.argv", argv + list(extra)), redirect_stderr(StringIO()):
                return runner["options"]()

        with self.assertRaises(SystemExit):
            parse()
        argv += ["--baseline-dll", str(base)]
        for change in (("--baseline-dll", __file__), ("--mode", "smoke"), ("--rounds", "3"), ("--rounds", "10"),
                       ("--sessions", "7"), ("--concurrency", "32"), ("--count", "3003"), ("--warmup", "0"),
                       ("--delay-ms", "1"), ("--loss-pct", "0.2"), ("--clean-link",), ("--measure-pressure",)):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                parse(*change)
        for n in (2, 4, 6, 8):
            args = parse("--rounds", str(n), "--concurrency", "64")
            self.assertEqual(runner["run_order"]("dedicated", args.rounds),
                             [["quic-split:base", "quic-split:head"], ["quic-split:head", "quic-split:base"]] * (n // 2))
        args = parse()
        ids = [f"{i:032x}/0" for i in range(16)]
        data = dict(transport="quic-split", count=3000, sessions=8, concurrency=16, warmup=30, workload="mixed",
                    errors=0, topologyValid=True, authenticated=True, physicalConnections=8, dialAttempts=8,
                    streamsOpened=8, workers=None, mapping=None, initial=None, sessionIds=ids[:8],
                    callsPerServerSession=dict.fromkeys(ids[8:], 375))
        check = runner["validate_topology"]
        check(data, args, "quic-split")
        for bad in (dict(sessionIds=ids[:7] + ["0" * 32 + "/4"]), dict(physicalConnections=1),
                    dict(dialAttempts=9), dict(streamsOpened=7), dict(workers=[0]), dict(initial={})):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError):
                check(data | bad, args, "quic-split")

    def test_netem_loss_cannot_explain_local_udp_errors(self):
        check = runner["check_udp_errors"]
        data = dict(UdpInErrors=3, UdpRcvbufErrors=3, UdpSndbufErrors=0)
        self.assertEqual(check(data), 3)
        for field in data:
            with self.subTest(field=field), self.assertRaises(RuntimeError):
                check(data | {field: data[field] + 1})

    def test_receive_pressure_is_not_a_clean_link(self):
        check = runner["check_offload_link"]
        data = dict(UdpInErrors=1, UdpRcvbufErrors=1, UdpSndbufErrors=0)
        self.assertEqual(check(0, data, True), 1)
        with self.assertRaises(RuntimeError):
            check(0, data, False)
        for drops, protocol in [(1, data), (0, data | {"UdpInErrors": 2}), (0, data | {"UdpSndbufErrors": 1})]:
            with self.assertRaises(RuntimeError):
                check(drops, protocol, True)

    def test_window_choices_and_telemetry(self):
        limits = runner["WINDOWS"]
        self.assertEqual(limits["baseline"], (16 << 20, 64 << 10))
        self.assertEqual(limits["stream"], (16 << 20, 1 << 20))
        self.assertEqual(limits["connection"], (64 << 20, 64 << 10))
        plan = runner["run_order"]("windows", 6)
        self.assertEqual(len({tuple(v) for v in plan}), 6)
        for group in plan:
            self.assertEqual(set(group), {"quic:" + name for name in limits})
        counters = dict(sentDatagrams=42, receivedDatagrams=43, sendCalls=4, receiveEvents=8,
                        applicationSentBytes=8192, applicationReceivedBytes=4096, suspectedLostPackets=0)
        sample = dict(allocatedBytes=192, quic=counters)
        cpu = dict(client=sample, server=sample)
        runner["validate_counters"](cpu, "quic", 6)
        self.assertEqual(cpu["allocatedBytesPerRpc"], 64)
        with self.assertRaises(RuntimeError):
            runner["validate_counters"](cpu, "tcp", 6)
        for bad in (None, counters | {"sendCalls": 0}, counters | {"receivedDatagrams": -1}):
            with self.assertRaises(RuntimeError):
                runner["validate_counters"](dict(client=sample, server=sample | {"quic": bad}), "quic", 6)

    def test_call_timeline_keeps_failures_out_of_latency(self):
        check = runner["validate_timeline"]
        client = dict(clockHz=10**9, started=[1, 3], finished=[1100, 2000], failures=[None, "callerDeadline"],
                      latencyUs=[1.0, None], errors=1)
        server = dict(clockHz=10**9, calls=[dict(id=0, started=5, finished=1200),
                                          dict(id=1, started=2100, finished=2200)])
        check(client, server, 2)
        for broken in (dict(started=[1]), dict(finished=[0, 100]), dict(clockHz=1),
                       dict(failures=[None, None]), dict(errors=0), dict(latencyUs=[1.0, 2.0]),
                       dict(latencyUs=[5.5, None])):
            with self.assertRaises(RuntimeError):
                check(client | broken, server, 2)
        with self.assertRaises(RuntimeError):
            check(client, server | dict(calls=[dict(id=0, started=100, finished=99)]), 2)
        with self.assertRaises(RuntimeError):
            check(client | dict(started=[11, 3], finished=[1110, 2000]), server, 2)

    def test_independent_receipts(self):
        validate = runner["validate_server"]
        args = SimpleNamespace(count=3, warmup=2)
        data = dict(serverSessionIds=["a", "b", "a"], callsPerServerSession={"a": 2, "b": 1})

        def receipt(index, method, session, left=0, right=0, output=0):
            return dict(id=index, method=method, sessionId=session, leftItems=left,
                        rightItems=right, outputItems=output)

        report = dict(started=6, duplicates=0, late=0, activeAtStop=0, active=0, incomplete=0,
                      forced=0, drained=True, calls=[
                          receipt(-1, "unary", "a"), receipt(-2, "unary", "a"),
                          receipt(-3, "named", "a", 8, 8), receipt(2, "duplex", "a", 8, 0, 8),
                          receipt(0, "unary", "a"), receipt(1, "named", "b", 8, 8)])
        self.assertEqual(validate(report, data, args)["measuredPerSession"], data["callsPerServerSession"])
        self.assertEqual(validate(report, data, args)["warmupPerSession"], {"a": 2})
        for field in ("duplicates", "late", "activeAtStop", "active", "incomplete", "forced"):
            with self.subTest(field=field), self.assertRaises(RuntimeError):
                validate(report | {field: 1}, data, args)
        for index, field, value in ((0, "id", -2), (2, "rightItems", 7), (3, "outputItems", 7),
                                    (4, "id", 3), (5, "method", "unary"), (5, "sessionId", "a")):
            bad = deepcopy(report)
            bad["calls"][index][field] = value
            with self.subTest(index=index, field=field), self.assertRaises(RuntimeError):
                validate(bad, data, args)


class PriorityTests(unittest.TestCase):
    priority = runner["priority"]

    def parse(self, *extra):
        argv = ["probe", "--scenario", "priority", "--mode", "p99", "--dll", __file__, "--output", "unused"]
        with patch("sys.argv", argv + list(extra)), redirect_stderr(StringIO()):
            return runner["options"]()

    def test_fixed_workload_and_symmetric_settings(self):
        args = self.parse()
        self.assertEqual((args.rounds, args.concurrency, args.sessions, args.count, args.warmup,
                          args.delay_ms, args.loss_pct, args.seed), (8, 16, 3, 3000, 30, 20, 0.1, 7331))
        for change in (("--mode", "smoke"), ("--rounds", "4"), ("--concurrency", "32"), ("--sessions", "8"),
                       ("--count", "3003"), ("--warmup", "0"), ("--delay-ms", "1"), ("--loss-pct", "0"),
                       ("--loss-pct", "0.2"), ("--baseline-dll", __file__), ("--clean-link",), ("--measure-pressure",)):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                self.parse(*change)
        settings = runner["probe_settings"]
        for arm, quantum in zip(self.priority.ARMS, (65536, 65536, 65536, 0), strict=True):
            opt = self.priority.arm_options(self.parse("--concurrency", "64"), arm)
            transport = arm.split(":")[0]
            for role in ("server", "client"):
                self.assertEqual(settings(opt, role, transport, None), ("SHARPLINK_QUIC_COUNTERS=1",
                                 "SHARPLINK_QUIC_IO=1", f"SHARPLINK_QUIC_QUANTUM={quantum}",
                                 f"SHARPLINK_QUIC_STRATEGY={arm.split(':')[1]}"))
            self.assertEqual(runner["probe_arguments"](opt, "client", transport, 1, "ca"),
                             ("client", transport, runner["SERVER"], "1", "ca", "3", "64", "3000", "mixed", "30"))
            with self.assertRaises(RuntimeError):
                settings(opt, "client", "tcp", None)
        with self.assertRaises(RuntimeError):
            self.priority.arm_options(args, "quic-split:q64")
        self.assertEqual(settings(SimpleNamespace(scenario="mapping", policy="balanced"), "client", "quic", None),
                         ("SHARPLINK_QUIC_COUNTERS=1", "SHARPLINK_QUIC_IO=1"))

    def test_priority_receipts_and_other_stream_starts_during_wait(self):
        idle = dict(slot=-1, waiting=0, lastWrite=0, byteDelta=0)
        stream = dict(quantum=65536, priorityUpdates=1, flushedBytes=65537, flushWait=dict(count=2),
                      priorityChecks=[dict(at=21, flushed=65536, peer=idle, updated=True)], priorityFailures=0,
                      strategy="q64", opened=1, lastFlush=60)
        data = dict(count=6, transport="quic", runtime="11.0.0", clockHz=10**6, io=[stream],
                    started=[10, 9, 12, 20, 26, 29], finished=[31, 14, 52, 32, 35, 32], latencyUs=[21, 5, 40, 12, 9, 3])
        calls = [dict(id=i, sessionId="abacbc"[i], method=runner["KINDS"][i % 3], started=t)
                 for i, t in enumerate([30, 10, 14, 25, 29, 30])]
        report = dict(clockHz=10**6, runtime="11.0.0", io=[stream],
                      calls=calls[::-1] + [dict(id=-1, sessionId="b", started=15)])
        args = self.priority.arm_options(self.parse(), "quic:q64")
        check = self.priority.observations
        result = check(data, report, args, runner["quantiles"])
        waits = result["admission"]
        self.assertEqual((waits["p50Us"], waits["maxUs"], waits["worstId"], waits["maxOtherStreamStarts"],
                          waits["otherStreamStartsAtWorst"]), (2, 20, 0, 3, 3))
        self.assertEqual(result["endToEnd"]["worstId"], 2)
        self.assertEqual(result["priorityUpdates"], dict(client=1, server=1))
        self.assertEqual(result["measuredPriorityUpdates"], dict(client=1, server=1))
        for change in (dict(quantum=0), dict(priorityUpdates=0), dict(priorityUpdates=True), dict(priorityUpdates=2),
                       dict(priorityUpdates=3, flushedBytes=10**6), dict(priorityUpdates=-1),
                       dict(flushWait=dict(count=1)), dict(priorityFailures=1), dict(priorityChecks=[]),
                       dict(priorityChecks=[dict(at=t, flushed=65536, peer=idle, updated=True) for t in (22, 14)],
                            priorityUpdates=2, flushedBytes=140000, flushWait=dict(count=3)),
                       *(dict(priorityChecks=[dict(at=t, flushed=65536, peer=idle, updated=True)]) for t in (8, 53, 12.0))):
            for side in ("client", "server"):
                bad = dict(io=[stream | change])
                with self.subTest(change=change, side=side), self.assertRaises(RuntimeError):
                    check(data | bad if side == "client" else data, report | bad if side == "server" else report,
                          args, runner["quantiles"])
        for change in (dict(runtime="10.0.1"), dict(calls=calls[1:]), dict(calls=[calls[0] | dict(started=32)] + calls[1:])):
            with self.assertRaises(RuntimeError):
                check(data, report | change, args, runner["quantiles"])
        with self.assertRaises(RuntimeError):
            self.priority.check_updates([stream | dict(quantum=0)], 0, "default", 9, 52, 1000)

    def test_progress_requires_both_a_delayed_read_and_sustained_writes(self):
        peer = dict(slot=1, waiting=100, lastWrite=98, byteDelta=512 * 1024)
        event = dict(at=180, flushed=600000, peer=peer, updated=True)
        stream = dict(quantum=65536, priorityUpdates=1, flushedBytes=600001, flushWait=dict(count=2),
                      priorityChecks=[event], priorityFailures=0, strategy="lag", opened=1, lastFlush=190)
        other = stream | dict(priorityChecks=[], priorityUpdates=0)
        check = self.priority.check_updates
        self.assertEqual(check([stream, other], 65536, "lag", 100, 185, 1000), (1, 1, 1))
        for mistake in (dict(slot=0), dict(slot=2), dict(lastWrite=19), dict(lastWrite=181),
                        dict(waiting=101), dict(byteDelta=512 * 1024 - 1), dict(byteDelta=600001)):
            bad = stream | dict(priorityChecks=[event | dict(peer=peer | mistake)])
            with self.assertRaises(RuntimeError):
                check([bad, other], 65536, "lag", 100, 185, 1000)
        silent = stream | dict(priorityChecks=[event | dict(updated=False)], priorityUpdates=0, strategy="default")
        self.assertEqual(check([silent, other | dict(strategy="default")], 65536, "default", 100, 185, 1000), (0, 0, 1))

    def test_balanced_priority_comparisons_separate_pressure(self):
        plan = runner["run_order"]("priority", 8, 16)
        for block in (plan[:4], plan[4:]):
            for column in zip(*block, strict=True):
                self.assertCountEqual(column, self.priority.ARMS)
            self.assertCountEqual([(a, b) for row in block for a, b in zip(row, row[1:])],
                                  [(a, b) for a in self.priority.ARMS for b in self.priority.ARMS if a != b])
        rows = []
        for n, order in enumerate(plan, 1):
            for arm in order:
                quantum = self.priority.QUANTA[arm]
                value = (2 if quantum else 1) * n
                timing = dict(p50Us=value, p95Us=value, p99Us=value, maxUs=value)
                methods = dict.fromkeys(runner["KINDS"], timing)
                updates = int(self.priority.STRATEGY[arm] != "default")
                overflow, dropped = int(n == 1 and updates > 0), int(n == 3 and arm == "quic-split:default")
                net = dict(dropped=4, linkTx=dict(bytes=1000, packets=100, dropped=dropped, errors=0),
                           protocol=dict(UdpOutDatagrams=80, UdpInErrors=overflow,
                                         UdpRcvbufErrors=overflow, UdpSndbufErrors=0))
                rows.append(dict(arm=arm, round=n, runtime="11.0.0", cipherSuite="AES", probeSha256="same",
                                 transport=arm.split(":")[0], physicalConnections=3 if arm.startswith("quic-split") else 1,
                                 pool=dict(sessions=3), dialAttempts=3, streamsOpened=3, concurrency=16, throughput=n,
                                 cpu=dict(totalUsPerRpc=7, allocatedBytesPerRpc=128), metrics=methods,
                                 admission=timing | dict(byMethod=methods, maxOtherStreamStarts=value),
                                 endToEnd=timing, quantum=quantum,
                                 priorityUpdates=dict(client=updates, server=updates),
                                 strategy=self.priority.STRATEGY[arm],
                                 measuredPriorityUpdates=dict(client=updates, server=updates),
                                 measuredPriorityChecks=dict.fromkeys(("client", "server"), int(bool(quantum))),
                                 receiveBufferOverflows=2 * overflow,
                                 deviceDrops=2 * dropped, network=dict(serverToClient=net, clientToServer=net)))
        controls = runner["controls"]
        comparisons = controls(rows, plan, "priority")
        self.assertEqual(len(comparisons), 5)
        pair = comparisons["quic:q64/quic-split:default"]
        self.assertEqual(pair["pressurePairs"]["rounds"], [1, 3])
        self.assertEqual(pair["zeroPressurePairs"]["rounds"], [2, 4, 5, 6, 7, 8])
        for key in ("admissionMax", "endToEndMax", "unaryAdmissionP95", "namedP50", "duplexP99", "maxOtherStreamStarts"):
            self.assertEqual(pair["median"][key], 2)
        self.assertEqual(len(self.priority.pressure_arms(rows)), 3)
        rows[0]["admission"]["maxOtherStreamStarts"] = 0
        self.assertIsNone(controls(rows, plan, "priority")["quic:q64/quic:default"]["median"]["maxOtherStreamStarts"])
        for change in (dict(probeSha256="other"), dict(deviceDrops=1), dict(quantum=1), dict(physicalConnections=3)):
            with self.assertRaises(RuntimeError):
                controls([rows[0] | change] + rows[1:], plan, "priority")
        for bad in (rows[:-1], rows[::-1]):
            with self.assertRaises(RuntimeError):
                controls(bad, plan, "priority")

    def test_continue_only_after_cleanup(self):
        check = self.priority.can_continue
        with TemporaryDirectory() as tmp:
            folder = Path(tmp)
            for name in ("qdisc-before.json", "qdisc-after.json"):
                (folder / name).touch()
            self.assertFalse(check(folder, KeyError("calls")))
            runner["save"](folder / "cleanup.json", dict(errors=[]))
            self.assertTrue(check(folder, KeyError("calls")))
            self.assertFalse(check(folder, InterruptedError()))
            runner["save"](folder / "cleanup.json", dict(errors=["namespace"]))
            self.assertFalse(check(folder, RuntimeError("failed")))


class BatchingTests(unittest.TestCase):
    batch = runner["batching"]

    def parse(self, *extra):
        argv = ["probe", "--scenario", "batching", "--mode", "p99", "--dll", __file__, "--output", "unused"]
        with patch("sys.argv", argv + list(extra)), redirect_stderr(StringIO()):
            return runner["options"]()

    def test_workload_and_client_only_arguments(self):
        args = self.parse()
        self.assertEqual((args.rounds, args.count, args.warmup, args.sessions, args.concurrency,
                          args.delay_ms, args.loss_pct, args.seed), (8, 3000, 30, 8, 64, 20, 0, None))
        for change in (("--mode", "smoke"), ("--rounds", "4"), ("--count", "3003"), ("--warmup", "0"),
                       ("--sessions", "16"), ("--concurrency", "16"), ("--delay-ms", "1"), ("--loss-pct", "0.1"),
                       ("--seed", "7331"), ("--clean-link",), ("--measure-pressure",), ("--baseline-dll", __file__),
                       ("--scenario", "initial", "--loss-pct", "0"), ("--scenario", "paired", "--loss-pct", "0")):
            with self.subTest(change=change), self.assertRaises(SystemExit):
                self.parse(*change)
        settings, command = runner["probe_settings"], runner["probe_arguments"]
        base = self.parse("--scenario", "density", "--concurrency", "64")
        self.assertEqual((base.loss_pct, base.seed, base.warmup), (0.1, 7331, 0))
        self.assertEqual(command(base, "client", "quic", 1, "ca"),
                         ("client", "quic", runner["SERVER"], "1", "ca", "8", "64", "3000", "mixed", "0"))
        counters = ("SHARPLINK_QUIC_COUNTERS=1",)
        for arm in self.batch.ARMS:
            opt = self.batch.arm_options(args, arm)
            self.assertEqual(settings(opt, "server", "quic", None), counters)
            self.assertEqual(settings(opt, "client", "quic", None),
                             counters + ("SHARPLINK_QUIC_INITIAL=1", "SHARPLINK_QUIC_PARENTS=8"))
            self.assertEqual(command(opt, "server", "quic", 0, "ca"), command(base, "server", "quic", 0, "ca"))
            self.assertEqual(command(opt, "client", "quic", 1, "ca"),
                             ("client-batching", "quic", runner["SERVER"], "1", "ca", "8", "64", "3000",
                              "mixed", "30", arm.split(":")[1]))
            for transport, window in (("tcp", None), ("quic-split", None), ("quic", "stream")):
                with self.assertRaises(RuntimeError):
                    settings(opt, "client", transport, window)
        for arm in ("quic:lowlatency:off", "quic:balanced", "quic:throughput:1"):
            with self.assertRaises(RuntimeError):
                self.batch.arm_options(args, arm)

    def test_delay_only_and_verified_offloads(self):
        configure = runner["configure"]
        with patch.dict(configure.__globals__, ns_command=lambda *args: args, run=lambda *args: "",
                        save=lambda *args: None):
            settings = configure(["c", "s"], self.parse(), 3, Path("."))
        self.assertEqual(settings, dict.fromkeys(("c", "s"), ["limit", "10000", "delay", "20ms"]))
        line = "qdisc netem 8001: root refcnt 2 limit 10000 delay 20ms"
        self.batch.check_delay(line + " \n Sent 1234 bytes 10 pkt (dropped 0, overlimits 0 requeues 0)")
        self.batch.check_delay(line.replace("20ms", "20.0ms"))
        for bad in (line.replace("20ms", "2ms"), line + " loss 0.1%", line + " 1ms", line.replace("10000", "100")):
            with self.assertRaises(RuntimeError):
                self.batch.check_delay(bad)
        flags = ("tcp-segmentation-offload: on\ngeneric-segmentation-offload: on\n"
                 "generic-receive-offload: on\ntx-udp-segmentation: on\ntx-udp-segmentation: off")
        with self.assertRaises(RuntimeError):
            runner["verify_offloads"](flags, "rpc0", True)

    @staticmethod
    def row(n, arm):
        _, profile, mode = arm.split(":")
        scale = (2 if profile == "throughput" else 1) * (4 if mode == "on" else 1)
        overflow = int((n == 1 and arm == "quic:balanced:off") or arm == "quic:throughput:on")
        config = dict(maxSendQueueBytes=8 << 20, minConnectionsPerEndpoint=8, maxConnectionsPerEndpoint=8,
                      authenticationConfigured=True, requestTimeout=dict(timeout="00:00:15"))
        flush = dict(generation=0, flushSizeThreshold=(16 if profile == "balanced" else 64) << 10,
                     maxLatency="00:00:00")
        policy = dict(profile=profile.title(), configuration=config, flush=flush)
        side = dict(userMs=100 * scale, systemMs=20 * scale,
                    quic=dict(sendCalls=40 * scale, sentDatagrams=50, receivedDatagrams=10, receiveEvents=5))
        net = dict(packets=100 * scale, dropped=0, linkTx=dict(packets=20, errors=0, dropped=0),
                   protocol=dict(UdpOutDatagrams=10 * scale, UdpInErrors=overflow,
                                 UdpRcvbufErrors=overflow, UdpSndbufErrors=0))
        return dict(arm=arm, round=n, transport="quic", pool=dict(sessions=8), concurrency=64, physicalConnections=8,
                    streamsOpened=8, dialAttempts=8, cipherSuite="AES", probeSha256="same", runtime="10",
                    maxConcurrentInitialConnections=1, peakInitialConnections=1, batching=policy, offloads=mode,
                    throughput=n * scale, connectUs=8, prepareUs=4, firstCallUs=2, receiveBufferOverflows=2 * overflow,
                    cpu=dict(totalUsPerRpc=80 * scale, allocatedBytesPerRpc=128, client=side, server=side),
                    network=dict(clientToServer=net, serverToClient=net),
                    metrics={k: dict(p99Us=16 / scale) for k in runner["KINDS"]})

    def test_balanced_order_paired_costs_and_overflow_subset(self):
        order = runner["run_order"]("batching", 8, 64)
        for block in (order[:4], order[4:]):
            for column in zip(*block, strict=True):
                self.assertCountEqual(column, self.batch.ARMS)
            self.assertCountEqual([(a, b) for row in block for a, b in zip(row, row[1:])],
                                  [(a, b) for a in self.batch.ARMS for b in self.batch.ARMS if a != b])
        rows = [self.row(n, arm) for n, arms in enumerate(order, 1) for arm in arms]
        controls = runner["controls"]
        results = controls(rows, order, "batching")
        self.assertEqual(len(results), 4)
        for pair, result in results.items():
            scale = 2 if pair.startswith("quic:throughput") and "/quic:balanced" in pair else 4
            self.assertEqual(len(result["ratios"]), 8)
            for key in ("cpu", "clientCpuUsPerRpc", "serverSendCalls", "clientQdiscPackets", "serverUdpOutDatagrams"):
                self.assertEqual(result["median"][key], scale)
            self.assertEqual(result["median"]["duplexP99"], 1 / scale)
            clean = result["zeroOverflowPairs"]
            if "quic:throughput:on" in pair:
                self.assertEqual(clean, dict(rounds=[], ratios=[], median=None))
            else:
                self.assertEqual(clean["rounds"], list(range(2, 9)))
                self.assertEqual(clean["ratios"], result["ratios"][1:])
        for change in (dict(runtime="11"), dict(cipherSuite="other"), dict(probeSha256="other"),
                       dict(physicalConnections=1), dict(peakInitialConnections=8), dict(receiveBufferOverflows=0),
                       dict(offloads="on"), dict(transport="tcp"), dict(concurrency=16), dict(batching=None)):
            with self.subTest(change=change), self.assertRaises(RuntimeError):
                controls([rows[0] | change] + rows[1:], order, "batching")
        for section, key, value in (("flush", "generation", 1), ("flush", "maxLatency", "00:00:00.001"),
                                    ("flush", "flushSizeThreshold", 65536), ("configuration", "maxSendQueueBytes", 32 << 20),
                                    ("configuration", "minConnectionsPerEndpoint", 1), ("configuration", "retry", {})):
            invalid = deepcopy(rows[0])
            invalid["batching"][section][key] = value
            with self.subTest(key=key), self.assertRaises(RuntimeError):
                controls([invalid] + rows[1:], order, "batching")
        for subset, plan in ((rows[:-1], order), (rows[::-1], order), (rows[:16], order[:4])):
            with self.assertRaises(RuntimeError):
                controls(subset, plan, "batching")


if __name__ == "__main__":
    unittest.main()
