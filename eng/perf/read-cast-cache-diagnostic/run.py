"""Cold same-runner verification of the separate-vs-shared reader test backedges."""
import json
import os
from pathlib import Path
import re
import subprocess


BASELINE = "50a4c0232159de87d54e7b0b37739c6d4ef45d6f"
BASELINE_TREE = "26c0c1bb4c4549e7e6cbe7819afc5571e79ad853"
CANDIDATE = "8ff655e7635ccd96967b960e5d88ef51bf0262ae"
CANDIDATE_TREE = "d10091723f134c6999553568bbf03ac3f3e96c35"
TEST_FILE = "test/SharpLink.UnitTests/Runtime/ReadOwnershipPipeReaderLifetimeTests.cs"
CASE = "SuccessfulSuspensionsShouldNotAllocateAfterWarmup"
FILTER = f"/*/*/ReadOwnershipPipeReaderLifetimeTests/{CASE}"
PROJECT = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
ASSEMBLY = "test/SharpLink.UnitTests/bin/Release/net10.0/SharpLink.UnitTests.dll"


def same_cold(row):
    return (
        row["collectibleGone"] and row["full"] == 24582
        and row["afterGc"] == row["afterRegion"] == row["afterWarmup"] == row["entry"] == row["start"] == 18
        and row["sameResetAsEntry"] and row["thread"] == row["endThread"] and row["existingPositive"] == 152
        and row["warm"] == 0 and not row["warmChanged"] and row["casts"] == 0
    )


def main():
    fixture = Path(__file__).resolve().parent
    repo = fixture.parents[2]
    out = Path(os.environ["RUNNER_TEMP"]) / "read-cast-cache"
    out.mkdir()
    outcome = {
        "decision": "INCOMPLETE", "baseline": BASELINE, "baselineTree": BASELINE_TREE,
        "candidate": CANDIDATE, "candidateTree": CANDIDATE_TREE, "windows": [],
        "layout": "1000 actual warm reads, real collectible reset, then 10000 actual reads",
    }

    def log(name, command, *, cwd=repo, env=None, timeout=200):
        with (out / f"{name}.log").open("w", encoding="utf-8") as file:
            completed = subprocess.run(command, cwd=cwd, env=env, stdout=file,
                                       stderr=subprocess.STDOUT, timeout=timeout, check=False)
        return completed.returncode

    def require(name, command, **kwargs):
        if log(name, command, **kwargs) != 0:
            raise RuntimeError(f"Preparation failed: {name}")

    def git(*args):
        return subprocess.check_output(["git", *args], cwd=repo, text=True).strip()

    def build(arm, revision, shared):
        raw = out.parent / f"read-backedge-{arm}"
        raw.mkdir()
        archive = out.parent / f"read-backedge-{arm}.tar"
        require(f"{arm}-export", ["git", "archive", "--format=tar", "-o", str(archive), revision])
        require(f"{arm}-expand", ["tar", "-xf", str(archive), "-C", str(raw)])
        overlay = ["pwsh", "-NoProfile", "-File", str(fixture / "Apply-ReadCastCache.ps1"),
                   "-Checkout", str(raw), "-Companion", str(fixture / "ReadCastCacheAttribution.cs")]
        if shared:
            overlay.append("-SharedBackedge")
        require(f"{arm}-apply", overlay)
        require(f"{arm}-build",
                ["dotnet", "build", PROJECT, "-c", "Release", "-m:4",
                 "--disable-build-servers", "--nologo"], cwd=raw)
        return raw

    def run_test(label, source, inject=False):
        env = os.environ.copy()
        # Preserve the official test's isolated GC and the default JIT. Neither
        # arm has a timing, tiering, OSR, or disassembly override.
        for k in ("DOTNET_TieredCompilation", "COMPlus_TieredCompilation", "DOTNET_TieredPGO",
                  "COMPlus_TieredPGO", "DOTNET_TC_QuickJitForLoops", "COMPlus_TC_QuickJitForLoops",
                  "COMPlus_gcConcurrent", "DOTNET_TC_OnStackReplacement", "COMPlus_TC_OnStackReplacement",
                  "DOTNET_JitDisasm", "COMPlus_JitDisasm", "SHARPLINK_READ_ALLOCATION_DIAGNOSTIC",
                  "SHARPLINK_READ_SHARED_BACKEDGE_POSITIVE"):
            env.pop(k, None)
        env.update({
            "DOTNET_gcConcurrent": "0",
            "SHARPLINK_READ_OWNERSHIP_ALLOCATION_PROBE": CASE,
            "SHARPLINK_READ_CAST_CACHE_DIAGNOSTIC": "cold",
            "SHARPLINK_READ_CAST_CACHE_AFTER_WARMUP": "1",
        })
        if inject:
            env["SHARPLINK_READ_SHARED_BACKEDGE_POSITIVE"] = "1"
        code = log(label, ["dotnet", "--fx-version", "10.0.15", ASSEMBLY,
                           "--treenode-filter", FILTER, "--results-directory", str(out / (label + "-results"))],
                   cwd=source, env=env, timeout=75)
        text = re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "",
                      (out / f"{label}.log").read_text(encoding="utf-8-sig"))
        rows = [line for line in text.splitlines() if line.startswith("READ_CAST_CACHE|")]
        if len(rows) != 1 or re.search(r"^\s+total:\s+1\s*$", text, re.MULTILINE) is None:
            raise RuntimeError(f"{label} did not produce exactly one receipt from the targeted test, exit={code}")
        fields = dict(piece.split("=", 1) for piece in rows[0].split("|")[1:])
        for k in ("full", "afterGc", "afterRegion", "afterWarmup", "entry", "start",
                  "end", "raw", "warm", "casts", "thread", "endThread", "existingPositive"):
            fields[k] = int(fields[k])
        for k in ("collectibleGone", "warmChanged", "rawChanged", "sameResetAsEntry", "warmBeforeReset"):
            if fields[k] not in ("True", "False"):
                raise RuntimeError(f"Invalid boolean: {label} {k}")
            fields[k] = fields[k] == "True"
        if fields["mode"] != "cold" or fields["runtime"] != "10.0.15" or fields["arch"] != "X64" or (
            not fields["warmBeforeReset"]
        ):
            raise RuntimeError(f"Wrong effective process or diagnostic mode: {label}")
        if fields["raw"] == 0:
            if code != 0 or f"READ_OWNERSHIP_ALLOCATION_ZERO|case={CASE}" not in text:
                raise RuntimeError(f"{label}: zero counter did not satisfy the actual unchanged test")
        elif code != 2 or f"successful suspended read/release must allocate 0 bytes, got {fields['raw']}" not in text:
            raise RuntimeError(f"{label}: nonzero counter did not fail the actual unchanged test")
        row = {"label": label, "osr": "default", "injected": inject, "exit": code, **fields}
        outcome["windows"].append(row)
        print(json.dumps(row), flush=True)
        return row

    try:
        outcome["fixture"] = git("rev-parse", "HEAD")
        outcome["runner"] = {k: os.environ.get(k) for k in
                             ("RUNNER_OS", "RUNNER_ARCH", "ImageOS", "ImageVersion", "GITHUB_RUN_ID")}
        if os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted" or os.environ.get("RUNNER_OS") != "Linux":
            raise RuntimeError("The paired lane is only for GitHub-hosted Linux.")
        if (git("rev-parse", BASELINE + "^{tree}") != BASELINE_TREE
                or git("rev-parse", CANDIDATE + "^{tree}") != CANDIDATE_TREE
                or git("show", "-s", "--format=%P", CANDIDATE) != BASELINE
                or git("diff", "--name-only", BASELINE, CANDIDATE) != TEST_FILE):
            raise RuntimeError("The exact parent, trees and test-only delta must match")
        require("unchanged-fixture-product", ["git", "diff", "--exit-code", CANDIDATE, "HEAD", "--",
                                             "src", "test/SharpLink.UnitTests"])
        require("runtime-info", ["dotnet", "--info"])
        (out / "candidate.patch").write_bytes(subprocess.check_output(
            ["git", "diff", "--no-ext-diff", "--binary", BASELINE, CANDIDATE], cwd=repo))
        a = run_test("baseline-cold", build("A", BASELINE, False))
        b_src = build("B", CANDIDATE, True)
        b = run_test("candidate-cold", b_src)
        p = run_test("candidate-positive", b_src, inject=True)
        outcome["baselineMatched"] = same_cold(a) and a["end"] == 24582 and a["rawChanged"] and a["raw"] == 98352
        outcome["candidateMatched"] = same_cold(b) and b["end"] == 18 and not b["rawChanged"] and b["raw"] == 0
        outcome["positiveMatched"] = same_cold(p) and p["end"] == 18 and not p["rawChanged"] and p["raw"] == 152
        outcome["decision"] = ("SHARED_BACKEDGE_COLD_QUALIFIED" if all(
            outcome[k] for k in ("baselineMatched", "candidateMatched", "positiveMatched"))
            else "SHARED_BACKEDGE_COLD_NOT_QUALIFIED")
    except Exception as error:
        outcome["error"] = str(error)
        raise
    finally:
        (out / "result.json").write_text(json.dumps(outcome, indent=2) + "\n", encoding="utf-8")
        print(json.dumps({"decision": outcome["decision"], "windows": len(outcome["windows"])}), flush=True)


if __name__ == "__main__":
    main()
