"""Check the contract-free pipe clients' raw clock and dispatch evidence."""

import json
import os
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import AsyncMock, Mock, patch

ENG = Path(__file__).resolve().parents[1]
with patch.object(sys, "path", [str(ENG), *sys.path]):
    DYNAMIC = runpy.run_path(str(ENG / "verify-v5-dynamic.py"))


def dynamic_fixture(framework, rid="linux-x64"):
    runtime = f"{framework} {rid}"
    merge = DYNAMIC["projection"]("3540885049951612437 -1971017960402899074 2380307557068647356 73 64")
    result = dict(static="茶 29 6,7,-2,-1", merge=merge, dispatches=DYNAMIC["dispatches"]("403 3 3 6"),
                  runtimes=dict(host=runtime + " jit", emitted=runtime + " jit", aot=runtime + " nativeaot"))
    for role, backend in (("emitted", "Emit"), ("aot", "Interpreted")):
        row = DYNAMIC["measurements"](role, f"{backend} 10000000 1 2 3 4 5 6 100 110", "1 " * 100)
        result[role] = dict(result=result["static"], merge=merge.copy(), **row)
    return result


class DynamicTests(unittest.TestCase):
    def test_replay_checks_runtime_static_projection_and_raw_clocks(self):
        validate = DYNAMIC["validate_results"]
        for rid in ("linux-x64", "win-x64", "osx-arm64"):
            data = dynamic_fixture("net10.0", rid)
            self.assertEqual(validate(data, "net10.0", rid), data["merge"])
        for mutate in (lambda r: r.pop("emitted"), lambda r: r.update(static="bad"),
                       lambda r: r["runtimes"].update(aot="net10.0 linux-x64 jit"),
                       lambda r: r["runtimes"].update(host="net11.0 linux-x64 jit"),
                       lambda r: r["runtimes"].update(emitted="net10.0 win-x64 jit"),
                       lambda r: r["dispatches"].update(JoinAsync=3.0),
                       lambda r: r["merge"].update(methodId=str(2**63)),
                       lambda r: r["aot"].update(result="wrong"),
                       lambda r: r["emitted"]["merge"].update(signatureHash="1"),
                       lambda r: r["aot"]["merge"].update(contractId=int(r["merge"]["contractId"])),
                       lambda r: r["aot"].update(backend="Emit"),
                       lambda r: r["emitted"].update(meanUnaryUs=99),
                       lambda r: r["aot"].update(calls=99),
                       lambda r: r["aot"]["ticks"].update(batch=99),
                       lambda r: r["emitted"]["ticks"].update(prepare=4),
                       lambda r: r["aot"]["ticks"]["latencies"].pop(),
                       lambda r: r["aot"]["ticks"]["latencies"].__setitem__(0, True)):
            changed = dynamic_fixture("net10.0")
            mutate(changed)
            with self.subTest(line=mutate.__code__.co_firstlineno), self.assertRaises(ValueError):
                validate(changed, "net10.0", "linux-x64")

    def test_github_and_standalone_reports_keep_process_observations(self):
        verify = DYNAMIC["verify"]
        version = json.loads((ENG / "release-versions.json").read_text())["release"]
        commit = "a" * 40
        static = "茶 29 6,7,-2,-1"
        merge = "3540885049951612437 -1971017960402899074 2380307557068647356 73 64"

        def process(role):
            child = Mock(returncode=0)
            if role == "host":
                child.stdout.readline = AsyncMock(side_effect=[static.encode(), merge.encode()])
                output = "403 3 3 6\nnet10.0 linux-x64 jit\n"
            else:
                backend, mode = ("Emit", "jit") if role == "emitted" else ("Interpreted", "nativeaot")
                elapsed = f"{backend} 10000000 1 2 3 4 5 6 100 110"
                output = f"{static}\n{merge}\n{elapsed}\n{'1 ' * 100}\nnet10.0 linux-x64 {mode}\n"
            child.communicate = AsyncMock(return_value=(output.encode(), None))
            return child

        with tempfile.TemporaryDirectory() as temp:
            feed = Path(temp)
            for name in DYNAMIC["CONSUMER"]["closure"](DYNAMIC["ROLES"].values()):
                (feed / f"{name}.{version}.nupkg").write_bytes(name.encode())
            for env in ({}, {"GITHUB_RUN_ID": "17", "GITHUB_RUN_ATTEMPT": "2"}):
                output = feed / f"dynamic-{len(env)}.json"
                with patch.dict(os.environ, env, clear=True), patch("subprocess.check_output", return_value=commit), \
                        patch.dict(DYNAMIC["TRIM"], native_rid=lambda: "linux-x64"), \
                        patch.dict(verify.__globals__, publish=lambda _, role, *args: role,
                                   METADATA=lambda path, name: (name, version, commit)), \
                        patch("asyncio.create_subprocess_exec", side_effect=[process(k) for k in DYNAMIC["ROLES"]]), \
                        patch("builtins.print"):
                    verify(feed, "net10.0", output)
                data = json.loads(output.read_text())
                self.assertEqual((data["run"], data["attempt"]),
                                 (env.get("GITHUB_RUN_ID"), env.get("GITHUB_RUN_ATTEMPT")))
                self.assertEqual(data["results"], dynamic_fixture("net10.0"))

    def test_distinct_stages_and_unrounded_serial_samples(self):
        samples = list(range(100, 0, -1))
        for role, backend in (("emitted", "Emit"), ("aot", "Interpreted")):
            elapsed = f"{backend} 10000000 1 2 3 4 5 6 100 5100"
            row = DYNAMIC["measurements"](role, elapsed, " ".join(map(str, samples)))
            self.assertEqual(row["ticks"], dict(discovery=1, create=2, prepare=3, plan=4, bindMethods=5,
                                                 coldUnary=6, batch=5100, latencies=samples))
            self.assertEqual((row["backend"], row["frequencyHz"], row["warmup"], row["calls"]),
                             (backend, 10_000_000, 100, 100))
            self.assertEqual((row["discoveryUs"], row["prepareUs"], row["planUs"], row["meanUnaryUs"]),
                             (0.1, 0.3, 0.4, 5.1))

    def test_invalid_backend_clock_or_workload(self):
        elapsed = "Interpreted 10000000 1 2 3 4 5 6 100 100"
        check = DYNAMIC["measurements"]
        for index, value in ((0, "Emit"), (1, "0"), (2, "-1"), (3, "0"), (4, "nan"), (5, "0"),
                             (6, ""), (7, "0"), (8, "99"), (9, "99")):
            fields = elapsed.split()
            fields[index] = value
            with self.subTest(index=index), self.assertRaises(ValueError):
                check("aot", " ".join(fields), "1 " * 100)
        for last in ("", "0", "1 1", "1.1", "NaN"):
            with self.subTest(last=last), self.assertRaises(ValueError):
                check("aot", elapsed, "1 " * 99 + last)

    def test_host_dispatches_include_warmup_and_both_cold_calls(self):
        check = DYNAMIC["dispatches"]
        self.assertEqual(check(b"403 3 3 6\n")["ProductAsync"], 403)
        for counts in (b"402 3 3 6", b"404 3 3 6", b"403 2 3 6", b"403 3 4 6", b"403 3 3 5"):
            with self.subTest(counts=counts), self.assertRaises(ValueError):
                check(counts)


if __name__ == "__main__":
    unittest.main()
