"""Read-driver verification: fixed ordinary checks, cold contrast, then the original gate."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys


A = "50a4c0232159de87d54e7b0b37739c6d4ef45d6f"
A_TREE = "26c0c1bb4c4549e7e6cbe7819afc5571e79ad853"
B = "1546aaff031c0c8def8d58bb0c2087110bac489e"
B_TREE = "3a28f20c99fcc0b002d4162f0f8c8839d2819577"
FIXTURE = "test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs"
CASE = "SuccessfulSuspensionsShouldNotAllocateAfterWarmup"
REGISTERED = "RegisteredConsumerSuspensionsShouldNotAllocateAfterWarmup"
PROJECT = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
DLL = "test/SharpLink.UnitTests/bin/Release/net10.0/SharpLink.UnitTests.dll"
LEASE = "eng/send-credit-lease-race/run.py"
FRAMEWORK = "10.0.15"
EXACT_FULL = 2428
ORDER = [
    "A-normal-successful", "A-normal-registered", "A-normal-full",
    "B-normal-successful", "B-normal-registered", "B-normal-full",
    "B-driver-disasm", "A-cold", "B-cold", "B-cold-positive",
    "B-original-send-credit-lease-race",
]


def clean_env():
    env = os.environ.copy()
    # Local per-child environment only; no overrides in the ordinary or gate runs.
    for suffix in ("TieredCompilation", "TieredPGO", "TC_QuickJitForLoops",
                   "TC_OnStackReplacement", "JitDisasm", "JitStdOutFile", "gcConcurrent"):
        for prefix in ("DOTNET_", "COMPlus_"):
            env.pop(prefix + suffix, None)
    for key in ("SHARPLINK_READ_OWNERSHIP_ALLOCATION_PROBE", "SHARPLINK_READ_ALLOCATION_DIAGNOSTIC",
                "SHARPLINK_READ_CAST_CACHE_AFTER_WARMUP", "SHARPLINK_READ_CAST_CACHE_DIAGNOSTIC",
                "SHARPLINK_READ_DRIVER_POSITIVE", "SHARPLINK_READ_SHARED_BACKEDGE_POSITIVE"):
        env.pop(key, None)
    return env


def strip_ansi(text):
    return re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", text)


def census(text):
    rows = re.findall(r"(?m)^[ \t]*total:[ \t]*(\d+)[ \t]*\n"
                      r"[ \t]*failed:[ \t]*(\d+)[ \t]*\n"
                      r"[ \t]*succeeded:[ \t]*(\d+)[ \t]*\n"
                      r"[ \t]*skipped:[ \t]*(\d+)[ \t]*$", text)
    if not rows:
        raise RuntimeError("Missing actual TUnit summary")
    return dict(zip(("total", "failed", "succeeded", "skipped"), map(int, rows[-1])))


def same_cold(row):
    return (
        row["collectibleGone"] and row["full"] == 24582
        and row["afterGc"] == row["afterRegion"] == row["afterWarmup"] == row["entry"] == row["start"] == 18
        and row["sameResetAsEntry"] and row["thread"] == row["endThread"] and row["existingPositive"] == 152
        and row["warm"] == 0 and not row["warmChanged"] and row["casts"] == 0
    )


def main():
    tools = Path(__file__).resolve().parent
    repo = tools.parents[2]
    runner = Path(os.environ["RUNNER_TEMP"])
    out = runner / "read-cast-cache"
    out.mkdir()
    report = {"decision": "INCOMPLETE", "order": ORDER, "ordinary": [], "cold": [],
              "baseline": A, "baselineTree": A_TREE, "candidate": B, "candidateTree": B_TREE}
    default_env = clean_env()

    def log(name, command, *, cwd=repo, env=default_env, timeout=220):
        print(f"starting {name}", flush=True)
        with (out / f"{name}.log").open("w", encoding="utf-8") as f:
            p = subprocess.run(command, cwd=cwd, env=env, stdout=f, stderr=subprocess.STDOUT,
                               timeout=timeout, check=False)
        return p.returncode

    def require(name, command, **kwargs):
        if log(name, command, **kwargs):
            raise RuntimeError(f"Preparation failed: {name}")

    def git(*args, cwd=repo):
        return subprocess.check_output(["git", *args], cwd=cwd, text=True).strip()

    def checkout(label, rev):
        raw = runner / f"read-driver-{label}"
        require(f"{label}-checkout", ["git", "worktree", "add", "--detach", str(raw), rev])
        if git("rev-parse", "HEAD", cwd=raw) != rev or git("status", "--porcelain", cwd=raw):
            raise RuntimeError(f"Wrong exact checkout: {label}")
        return raw

    def build(label, work, *, no_restore=False):
        cmd = ["dotnet", "build", PROJECT, "-c", "Release", "-m:4",
               "--disable-build-servers", "--nologo"]
        if no_restore:
            cmd.append("--no-restore")
        require(label, cmd, cwd=work)

    def run_case(label, work, case, env=default_env, *, full=False):
        args = ["dotnet", "--fx-version", FRAMEWORK, DLL,
                "--results-directory", str(out / (label + "-results"))]
        if not full:
            args += ["--treenode-filter", f"/*/*/ReadOwnershipPipeReaderLifetimeTests/{case}"]
        code = log(label, args, cwd=work, env=env, timeout=185 if full else 75)
        text = strip_ansi((out / f"{label}.log").read_text(encoding="utf-8-sig"))
        counts = census(text)
        if counts["total"] != (EXACT_FULL if full else 1) or (
                counts["failed"] + counts["succeeded"] + counts["skipped"] != counts["total"]):
            raise RuntimeError(f"{label}: wrong suite or incomplete census")
        row = {"label": label, "exit": code, **counts}
        print(json.dumps(row), flush=True)
        return row, text

    def normal(arm, work):
        # The normal outer test launches the untouched isolated child and
        # verifies its runtime/zero receipt; no artificial reset or injection.
        for label, case in (("successful", CASE), ("registered", REGISTERED)):
            row, _ = run_case(f"{arm}-normal-{label}", work, case)
            report["ordinary"].append(row)
        row, _ = run_case(f"{arm}-normal-full", work, None, full=True)
        report["ordinary"].append(row)

    def driver_disasm(work):
        env = dict(default_env, DOTNET_gcConcurrent="0",
                   SHARPLINK_READ_OWNERSHIP_ALLOCATION_PROBE=CASE,
                   DOTNET_JitDisasm="*MeasureWarmSuspensionsWithoutCollection*",
                   DOTNET_JitStdOutFile=str(out / "B-driver.asm"))
        row, _ = run_case("B-driver-disasm", work, CASE, env)
        target = out / "B-driver.asm"
        asm = target.read_text(encoding="utf-8") if target.exists() else ""
        headers = [line for line in asm.splitlines() if "Assembly listing for method" in line]
        report["disassembly"] = {
            "driverHeaders": headers, "caseExit": row["exit"],
            "driverNoOsr": len(headers) == 1
            and "ReadOwnershipPipeReaderLifetimeTests:MeasureWarmSuspensionsWithoutCollection" in headers[0]
            and "OSR" not in asm and "CORINFO_HELP_PATCHPOINT" not in asm,
        }

    def cold(label, work, inject=False):
        env = dict(default_env, DOTNET_gcConcurrent="0",
                   SHARPLINK_READ_OWNERSHIP_ALLOCATION_PROBE=CASE,
                   SHARPLINK_READ_CAST_CACHE_DIAGNOSTIC="cold",
                   SHARPLINK_READ_CAST_CACHE_AFTER_WARMUP="1")
        if inject:
            env["SHARPLINK_READ_DRIVER_POSITIVE"] = "1"
        row, text = run_case(label, work, CASE, env)
        lines = [line for line in text.splitlines() if line.startswith("READ_CAST_CACHE|")]
        if len(lines) != 1:
            raise RuntimeError(f"{label}: expected one cold diagnosis receipt")
        fields = dict(piece.split("=", 1) for piece in lines[0].split("|")[1:])
        for k in ("full", "afterGc", "afterRegion", "afterWarmup", "entry", "start",
                  "end", "raw", "warm", "casts", "thread", "endThread", "existingPositive"):
            fields[k] = int(fields[k])
        for k in ("collectibleGone", "warmChanged", "rawChanged", "sameResetAsEntry", "warmBeforeReset"):
            if fields[k] not in ("True", "False"):
                raise RuntimeError(f"{label}: invalid {k}")
            fields[k] = fields[k] == "True"
        if fields["mode"] != "cold" or not fields["warmBeforeReset"] or (
                fields["runtime"] != FRAMEWORK or fields["arch"] != "X64"):
            raise RuntimeError(f"{label}: wrong runtime or effective diagnostic")
        if fields["raw"] == 0:
            if row["exit"] != 0 or row["succeeded"] != 1 or (
                    f"READ_OWNERSHIP_ALLOCATION_ZERO|case={CASE}" not in text):
                raise RuntimeError(f"{label}: raw zero did not pass the unchanged assertion")
        elif row["exit"] != 2 or row["failed"] != 1 or (
                f"successful suspended read/release must allocate 0 bytes, got {fields['raw']}" not in text):
            raise RuntimeError(f"{label}: nonzero was not rejected by the unchanged assertion")
        row.update(fields, injected=inject)
        report["cold"].append(row)
        print(json.dumps(row), flush=True)
        return row

    try:
        report["fixture"] = git("rev-parse", "HEAD")
        report["runner"] = {k: os.environ.get(k) for k in
                            ("RUNNER_OS", "RUNNER_ARCH", "ImageOS", "ImageVersion", "GITHUB_RUN_ID")}
        (out / "fixed-order.json").write_text(json.dumps(ORDER, indent=2) + "\n", encoding="utf-8")
        if os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted" or os.environ.get("RUNNER_OS") != "Linux":
            raise RuntimeError("This exact verification requires the same hosted Linux class.")
        if (git("rev-parse", A + "^{tree}") != A_TREE or git("rev-parse", B + "^{tree}") != B_TREE
                or git("show", "-s", "--format=%P", B) != A or git("diff", "--numstat", A, B) != f"1\t0\t{FIXTURE}"):
            raise RuntimeError("Wrong exact one-annotation candidate")
        require("candidate-tree-content", ["git", "diff", "--exit-code", B, "HEAD", "--", "src", "test/SharpLink.UnitTests"])
        require("runtimes", ["dotnet", "--list-runtimes"])
        require("runtime-info", ["dotnet", "--info"])
        runtimes = (out / "runtimes.log").read_text(encoding="utf-8")
        net10 = [int(v) for v in re.findall(r"^Microsoft\.NETCore\.App 10\.0\.(\d+)\s", runtimes, re.MULTILINE)]
        if not net10 or max(net10) != 15:
            raise RuntimeError("The actual original gate/child host would not naturally select .NET 10.0.15.")
        (out / "candidate.patch").write_bytes(subprocess.check_output(
            ["git", "diff", "--no-ext-diff", "--binary", A, B], cwd=repo))
        a = checkout("A", A)
        build("A-exact-build", a)
        normal("A", a)
        b = checkout("B", B)
        build("B-exact-build", b)
        normal("B", b)
        driver_disasm(b)
        for arm, work in (("A", a), ("B", b)):
            require(f"{arm}-overlay", ["pwsh", "-NoProfile", "-File", str(tools / "Apply-ReadCastCache.ps1"),
                                      "-Checkout", str(work), "-Companion", str(tools / "ReadCastCacheAttribution.cs")])
            build(f"{arm}-overlay-build", work, no_restore=True)
        original = cold("A-cold", a)
        candidate = cold("B-cold", b)
        positive = cold("B-cold-positive", b, inject=True)
        report["checks"] = {
            "baselineCold": same_cold(original) and original["raw"] == 98352 and original["end"] == 24582 and original["rawChanged"],
            "candidateCold": same_cold(candidate) and candidate["raw"] == 0 and candidate["end"] == 18 and not candidate["rawChanged"],
            "candidatePositive": same_cold(positive) and positive["raw"] == 152 and positive["end"] == 18 and not positive["rawChanged"],
            "normalCandidate": all(r["exit"] == 0 and r["succeeded"] == r["total"]
                                   for r in report["ordinary"] if r["label"].startswith("B-")),
            "driverNoOsr": report["disassembly"]["driverNoOsr"],
        }
        if not all(report["checks"].values()):
            report["decision"] = "DRIVER_CANDIDATE_NOT_QUALIFIED"
            report["originalGate"] = {"status": "not-run", "reason": "a prerequisite failed; do not rerun the full gate blindly"}
            return
        gate = checkout("B-gate", B)
        gate_out = out / "original-send-credit-lease-race"
        # Exact original workflow driver and original old/current controls, on
        # the pristine candidate graph, with no attribution overlay.
        code = log("B-original-send-credit-lease-race",
                   [sys.executable, str(gate / LEASE), "--out", str(gate_out)],
                   cwd=gate, timeout=900)
        path = gate_out / "result.json"
        value = json.loads(path.read_text(encoding="utf-8")) if path.exists() else {"status": "missing-result"}
        report["originalGate"] = {"exit": code, **value}
        qualified = (code == 0 and value.get("status") == "expected-old-red-and-current-green-passed"
                     and value.get("currentFocusedRuns") == value.get("currentFullRuns") == 4
                     and value.get("fullTestsPerRun") == 2436)
        report["decision"] = "DRIVER_AND_ORIGINAL_GATE_QUALIFIED" if qualified else "ORIGINAL_GATE_RED"
    except Exception as error:
        report["error"] = str(error)
        raise
    finally:
        (out / "result.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        print(json.dumps({"decision": report["decision"], "order": ORDER}), flush=True)


if __name__ == "__main__":
    main()
