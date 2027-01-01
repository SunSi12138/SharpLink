"""Negative controls for the packaged RFC-518 exchange."""

from pathlib import Path
import runpy
import sys
import unittest
from unittest.mock import patch

ENG = Path(__file__).resolve().parents[1]
with patch.object(sys, "path", [str(ENG), *sys.path]):
    CODECS = runpy.run_path(str(ENG / "verify-v5-codecs.py"))


class CodecTests(unittest.TestCase):
    def transcript(self, peer, child):
        tags = [f"TFM=.NETCoreApp,Version=v{tfm[3:]} OS=Linux arch=X64 schema=1" for tfm in (peer, child)]
        rows = [f"{name} layout={256 + kind} 00" for name, kind in CODECS["KINDS"].items()]
        return "\n".join(tags + rows)

    def test_rejects_wrong_framework_architecture_layout_and_incomplete_or_duplicate_rows(self):
        raw = self.transcript("net11.0", "net10.0")

        def parse(log):
            return CODECS["parse"](log, "net11.0", "net10.0", "linux-x64")

        self.assertEqual(len(parse(raw)["vectors"]), 23)
        for bad in (raw.replace("v10.0", "v11.0"), raw.replace("v11.0", "v10.0"),
                    raw.replace("X64", "Arm64"), raw.replace("schema=1", "schema=2"),
                    raw.replace("layout=265", "layout=286"), raw[:-1], raw.rsplit("\n", 1)[0],
                    raw + "\n" + raw.splitlines()[-1], raw.replace("aligned-null ", "fixed-null ")):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                parse(bad)

    def test_all_framework_pairs_and_static_runtimes_must_agree_on_every_byte(self):
        binaries = {(tfm, role): (tfm, role) for tfm in CODECS["TARGETS"] for role in ("peer", "jit", "nativeaot")}
        expected = {(a, b, mode) for a in ("net10.0", "net11.0") for b in ("net10.0", "net11.0")
                    for mode in ("jit", "nativeaot")}
        calls = []

        def output(command, **_):
            client, peer, runtime, server, child, mode = command
            self.assertEqual((client, runtime, server), ((peer, "peer"), "jit", (child, mode)))
            calls.append((peer, child, mode))
            return self.transcript(peer, child)

        with patch("subprocess.check_output", side_effect=output):
            rows = CODECS["exchange"](binaries, "linux-x64")
        self.assertCountEqual(calls, expected)
        self.assertEqual(len(rows), len(expected))
        logs = [self.transcript(peer, child) for peer, child, _ in calls]
        logs[-1] = logs[-1][:-2] + "FF"
        with patch("subprocess.check_output", side_effect=logs), self.assertRaisesRegex(ValueError, "Wire drift"):
            CODECS["exchange"](binaries, "linux-x64")
