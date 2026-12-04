#!/usr/bin/env python3
"""Apply the real diagnostic overlay to both frozen source trees before CI builds."""
from pathlib import Path
import subprocess
import tempfile

import run_diagnostics as diagnostic

paired = diagnostic.paired
EXPECTED = set((*diagnostic.FILES, diagnostic.NEW))


def main():
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    # Read exact git blobs, not copies of the checkout or mocked source strings.
    originals = {}
    for ref in (diagnostic.BASELINE, diagnostic.PRODUCT):
        originals[ref] = {
            p: subprocess.check_output(["git", "show", f"{ref}:{p.as_posix()}"], cwd=root)
            for p in diagnostic.FILES
        }
    if originals[diagnostic.BASELINE] != originals[diagnostic.PRODUCT]:
        raise RuntimeError("frozen diagnostic inputs differ before overlay")

    for mode in ("retry", "idempotent-off", "plain"):
        paired.MODE = mode
        hashes = {}
        with tempfile.TemporaryDirectory(prefix="r01-overlay-preflight-") as temp:
            for label, ref in (("A", diagnostic.BASELINE), ("B", diagnostic.PRODUCT)):
                arm = Path(temp) / label
                for path, content in originals[ref].items():
                    target = arm / path
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes(content)
                diagnostic.overlay(arm)
                actual = {p.relative_to(arm) for p in arm.rglob("*") if p.is_file()}
                if actual != EXPECTED:
                    raise RuntimeError(f"{mode}/{label}: unexpected overlay files {actual ^ EXPECTED}")
                program = (arm / diagnostic.PROGRAM).read_text()
                if (program.count('args[0] == "--r01-diagnostics"') != 1 or
                        program.count("await R01DiagnosticsRunner.RunAsync(args[1..]);") != 1 or
                        program.count('"--allocation-gate"') != 1):
                    raise RuntimeError(f"{mode}/{label}: incorrect command insertion")
                fixture = (arm / paired.FIXTURE).read_text()
                if ('[Idempotent]\n    [NonCancellable]' in fixture) != (mode != "plain"):
                    raise RuntimeError(f"{mode}/{label}: incorrect contract overlay")
                if ("clientBuilder.UseRetry();" in fixture) != (mode == "retry"):
                    raise RuntimeError(f"{mode}/{label}: incorrect retry policy overlay")
                hashes[label] = {p: paired.digest(arm / p) for p in EXPECTED}
            if hashes["A"] != hashes["B"]:
                raise RuntimeError(f"{mode}: nonidentical diagnostic overlay")
        print(f"OVERLAY_PREFLIGHT_PASS {mode}: frozen A/B inputs and {len(EXPECTED)} overlay files", flush=True)

    # Nearest-rank, fixed tick-frequency conversion; no benchmark is run.
    expected = {"count": 4, "p50Us": 2.0, "p95Us": 4.0, "p99Us": 4.0,
                "p999Us": 4.0, "maxUs": 4.0}
    if diagnostic.quantiles([4, 1, 3, 2], 1_000_000) != expected:
        raise RuntimeError("latency quantile self-test failed")
    print("OVERLAY_PREFLIGHT_PASS all three modes; quantile self-test passed", flush=True)


if __name__ == "__main__":
    main()
