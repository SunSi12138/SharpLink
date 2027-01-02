"""Negative controls for the packaged RFC-518 exchange."""

import json
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ENG = Path(__file__).resolve().parents[1]
with patch.object(sys, "path", [str(ENG), *sys.path]):
    CODECS = runpy.run_path(str(ENG / "verify-v5-codecs.py"))


class CodecTests(unittest.TestCase):
    def transcript(self, peer, child):
        tags = [f"TFM=.NETCoreApp,Version=v{tfm[3:]} OS=Linux arch=X64 schema=1" for tfm in (peer, child)]
        rows = [f"{name} layout={256 + kind} {CODECS['WIRE'][name]}" for name, kind in CODECS["KINDS"].items()]
        return "\n".join(tags + rows)

    def test_single_service_uses_generated_body_and_only_jit_group_control_reads_the_graph(self):
        observe = CODECS["single_service"]
        jit = "0 1 1 1 6 Created"
        aot = "0 1 1 1 0 PlatformNotSupported"
        self.assertEqual(observe(jit, "net10.0", "jit")["controlReads"], 6)
        self.assertEqual(observe(aot, "net11.0", "nativeaot")["stubExecuted"], 1)
        for mode, bad in (("jit", aot), ("jit", jit.replace("6", "0")), ("nativeaot", jit),
                          ("nativeaot", "1" + aot[1:]), ("nativeaot", aot.replace("1 1 1", "1 0 1")),
                          ("nativeaot", aot.replace("0 Platform", "1 Platform"))):
            with self.subTest(mode=mode, bad=bad), self.assertRaises(ValueError):
                observe(bad, "net11.0", mode)

    def test_rejects_wrong_framework_architecture_layout_and_incomplete_or_duplicate_rows(self):
        raw = self.transcript("net11.0", "net10.0")

        def parse(log):
            return CODECS["parse"](log, "net11.0", "net10.0", "linux-x64")

        self.assertEqual(len(parse(raw)["vectors"]), 23)
        self.assertEqual(CODECS["KINDS"].keys(), CODECS["WIRE"].keys())
        with self.assertRaisesRegex(ValueError, "Wire drift in aligned"):
            parse(raw.replace("0100000007000000", "00"))
        for bad in (raw.replace("v10.0", "v11.0"), raw.replace("v11.0", "v10.0"),
                    raw.replace("X64", "Arm64"), raw.replace("schema=1", "schema=2"),
                    raw.replace("layout=265", "layout=286"), raw[:-1], raw.rsplit("\n", 1)[0],
                    raw + "\n" + raw.splitlines()[-1], raw.replace("aligned-null ", "fixed-null ")):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                parse(bad)

    def test_parent_and_child_report_the_same_nonempty_os_description(self):
        raw = self.transcript("net11.0", "net10.0")
        for rid, description in (("linux-x64", "Debian GNU/Linux 13 (trixie)"),
                                 ("osx-arm64", "macOS 15.7.1"), ("win-x64", "Microsoft Windows 10.0.26100")):
            log = raw.replace("X64", rid.split("-")[1].upper()).replace("Linux", description)
            CODECS["parse"](log, "net11.0", "net10.0", rid)
            for bad in (log.replace(description, ""), log.replace(description, "  "),
                        log.replace(description, "different OS", 1)):
                with self.subTest(rid=rid, log=bad[:160]), self.assertRaises(ValueError):
                    CODECS["parse"](bad, "net11.0", "net10.0", rid)

    def test_all_framework_pairs_and_static_runtimes_must_agree_on_every_byte(self):
        binaries = {(tfm, role): (tfm, role) for tfm in CODECS["TARGETS"] for role in ("peer", "jit", "nativeaot")}
        expected = {(a, b, mode) for a in ("net10.0", "net11.0") for b in ("net10.0", "net11.0")
                    for mode in ("jit", "nativeaot")}
        calls = []

        def output(command, **_):
            client, peer, runtime, server, child, mode = command
            self.assertEqual((client, runtime, server), ((peer, "peer"), "jit", (child, mode)))
            calls.append((peer, child, mode))
            return subprocess.CompletedProcess(command, 0, self.transcript(peer, child), "")

        with patch("subprocess.run", side_effect=output):
            rows = CODECS["exchange"](binaries, "linux-x64")
        self.assertCountEqual(calls, expected)
        self.assertEqual(len(rows), len(expected))
        self.assertTrue(all(row["status"] == "passed" for row in rows))
        logs = [subprocess.CompletedProcess([], 0, self.transcript(peer, child), "") for peer, child, _ in calls]
        logs[-1].stdout = logs[-1].stdout[:-2] + "FF"
        with patch("subprocess.run", side_effect=logs), self.assertRaisesRegex(ValueError, "Wire drift"):
            CODECS["exchange"](binaries, "linux-x64")

    def test_failed_exchanges_keep_diagnostics_and_later_rows_without_passing(self):
        binaries = {(tfm, role): (tfm, role) for tfm in CODECS["TARGETS"] for role in ("peer", "jit", "nativeaot")}

        def collect(feed, evidence):
            CODECS["exchange"](binaries, "linux-x64", evidence["results"])

        def run(command, **_):
            _, peer, _, _, child, mode = command
            if (peer, child, mode) == ("net10.0", "net10.0", "jit"):
                raise subprocess.CalledProcessError(42, command, output="partial", stderr="codec exception")
            if (peer, child, mode) == ("net10.0", "net11.0", "nativeaot"):
                raise subprocess.TimeoutExpired(command, 70, output=b"before timeout", stderr=b"timeout log")
            if (peer, child, mode) == ("net11.0", "net10.0", "jit"):
                return subprocess.CompletedProcess(command, 0, "invalid", "bad transcript")
            return subprocess.CompletedProcess(command, 0, self.transcript(peer, child), "")

        with tempfile.TemporaryDirectory() as temporary, patch("subprocess.run", side_effect=run), \
                patch.dict(CODECS["verify"].__globals__, collect=collect):
            output = Path(temporary) / "codecs.json"
            with self.assertRaisesRegex(ValueError, "42"):
                CODECS["verify"](Path(temporary), output)
            evidence = json.loads(output.read_text())
        self.assertEqual(evidence["status"], "failed")
        rows = evidence["results"]
        self.assertEqual(len(rows), 8)
        self.assertEqual([(row["stdout"], row["stderr"]) for row in rows if row["status"] == "failed"],
                         [("partial", "codec exception"), ("before timeout", "timeout log"), ("invalid", "bad transcript")])
        self.assertEqual(rows[-1]["status"], "passed")
        self.assertEqual(len(rows[-1]["vectors"]), 23)

    def test_missing_feed_returns_nonzero_and_saves_failure(self):
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary) / "codecs.json"
            process = subprocess.run([sys.executable, "-B", ENG / "verify-v5-codecs.py",
                                      Path(temporary) / "missing", "--output", output], capture_output=True)
            self.assertNotEqual(process.returncode, 0)
            evidence = json.loads(output.read_text())
        self.assertEqual(evidence["status"], "failed")
        self.assertTrue(evidence["error"])
        self.assertEqual(evidence["results"], [])
