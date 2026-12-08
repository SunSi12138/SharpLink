"""One Linux job, one reader case, the original 0 B test and a bounded causal contrast."""
import json
import os
from pathlib import Path
import re
import subprocess


PIN = "50a4c0232159de87d54e7b0b37739c6d4ef45d6f"
TREE = "26c0c1bb4c4549e7e6cbe7819afc5571e79ad853"
CASE = "SuccessfulSuspensionsShouldNotAllocateAfterWarmup"
FILTER = f"/*/*/ReadOwnershipPipeReaderLifetimeTests/{CASE}"
PROJECT = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
ASSEMBLY = "test/SharpLink.UnitTests/bin/Release/net10.0/SharpLink.UnitTests.dll"


def main():
    fixture = Path(__file__).resolve().parent
    repo = fixture.parents[2]
    out = Path(os.environ["RUNNER_TEMP"]) / "read-cast-cache"
    out.mkdir()
    raw = out.parent / "read-cast-cache-stock"
    raw.mkdir()
    archive = out.parent / "read-cast-cache-stock.tar"
    outcome = {"decision": "INCOMPLETE", "subject": PIN, "tree": TREE, "windows": []}

    def log(name, command, *, cwd=repo, env=None, timeout=180):
        with (out / f"{name}.log").open("w", encoding="utf-8") as file:
            completed = subprocess.run(command, cwd=cwd, env=env, stdout=file,
                                       stderr=subprocess.STDOUT, timeout=timeout, check=False)
        return completed.returncode

    def require(name, command, **kwargs):
        if log(name, command, **kwargs) != 0:
            raise RuntimeError(f"Preparation failed: {name}")

    def head_path():
        return subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=repo, text=True).strip()

    def run_test(label, mode, layout, *, osr_off=False, asm=False):
        env = os.environ.copy()
        for k in ("DOTNET_TieredCompilation", "COMPlus_TieredCompilation", "DOTNET_TieredPGO",
                  "COMPlus_TieredPGO", "COMPlus_gcConcurrent", "DOTNET_TC_OnStackReplacement",
                  "COMPlus_TC_OnStackReplacement", "DOTNET_JitDisasm", "COMPlus_JitDisasm",
                  "SHARPLINK_READ_ALLOCATION_DIAGNOSTIC", "SHARPLINK_READ_CAST_CACHE_AFTER_WARMUP"):
            env.pop(k, None)
        env.update({
            "DOTNET_gcConcurrent": "0",
            "SHARPLINK_READ_OWNERSHIP_ALLOCATION_PROBE": CASE,
            "SHARPLINK_READ_CAST_CACHE_DIAGNOSTIC": mode,
        })
        if layout == "after-warmup":
            env["SHARPLINK_READ_CAST_CACHE_AFTER_WARMUP"] = "1"
        if osr_off:
            env["DOTNET_TC_OnStackReplacement"] = "0"
        if asm:
            env["DOTNET_JitDisasm"] = "*MeasureWarmSuspensionsWithoutCollection*"
            env["DOTNET_JitStdOutFile"] = str(out / f"{label}.asm")
        code = log(label, ["dotnet", "--fx-version", "10.0.15", ASSEMBLY,
                           "--treenode-filter", FILTER, "--results-directory", str(out / (label + "-results"))],
                   cwd=raw, env=env, timeout=75)
        # TUnit leaves an ANSI reset at the beginning of the "total" line.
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
        if fields["mode"] != mode or fields["runtime"] != "10.0.15" or fields["arch"] != "X64" or (
            fields["warmBeforeReset"] != (layout == "after-warmup")
        ):
            raise RuntimeError(f"Wrong effective process or diagnostic mode: {label}")
        if fields["raw"] == 0:
            if code != 0 or f"READ_OWNERSHIP_ALLOCATION_ZERO|case={CASE}" not in text:
                raise RuntimeError(f"{label}: zero counter did not satisfy the actual unchanged test")
        elif code != 2 or f"successful suspended read/release must allocate 0 bytes, got {fields['raw']}" not in text:
            raise RuntimeError(f"{label}: nonzero counter did not fail the actual unchanged test")
        row = {"label": label, "layout": layout, "osr": "off" if osr_off else "default",
               "disassembly": asm, "exit": code, **fields}
        outcome["windows"].append(row)
        print(json.dumps(row), flush=True)
        return row

    def same_reset(r):
        return (r["collectibleGone"] and r["full"] == 24582 and r["afterGc"] == r["entry"] == 18
                and r["sameResetAsEntry"] and r["thread"] == r["endThread"] and r["existingPositive"] == 152)

    def cold_match(r):
        return (same_reset(r) and r["start"] == 18 and r["end"] == 24582 and r["rawChanged"]
                and r["raw"] == 98352 and r["warm"] == 0 and not r["warmChanged"] and r["casts"] == 0)

    def warm_match(r, raw):
        return (same_reset(r) and r["start"] == r["end"] == 24582 and not r["rawChanged"]
                and r["warmChanged"] and r["warm"] == 98352 and r["casts"] == 1 and r["raw"] == raw)

    try:
        outcome["fixture"] = head_path()
        outcome["runner"] = {k: os.environ.get(k) for k in
                             ("RUNNER_OS", "RUNNER_ARCH", "ImageOS", "ImageVersion", "GITHUB_RUN_ID")}
        if os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted" or os.environ.get("RUNNER_OS") != "Linux":
            raise RuntimeError("The paired lane is only for GitHub-hosted Linux.")
        real_tree = subprocess.check_output(["git", "rev-parse", PIN + "^{tree}"],
                                            cwd=repo, text=True).strip()
        if real_tree != TREE:
            raise RuntimeError("Incorrect exact product tree")
        require("unchanged-source", ["git", "diff", "--exit-code", PIN, "HEAD", "--",
                                     "src", "test/SharpLink.UnitTests"])
        require("runtime-info", ["dotnet", "--info"])
        require("export", ["git", "archive", "--format=tar", "-o", str(archive), PIN])
        require("expand", ["tar", "-xf", str(archive), "-C", str(raw)])
        require("apply", ["pwsh", "-NoProfile", "-File", str(fixture / "Apply-ReadCastCache.ps1"),
                          str(raw), str(fixture / "ReadCastCacheAttribution.cs")])
        require("build", ["dotnet", "build", PROJECT, "-c", "Release", "--disable-build-servers", "--nologo"], cwd=raw)
        # 48141001570 already measured cold-original. The original warmup
        # reconstructed the table before the window; do not repeat that case.
        outcome["originalLayoutRun"] = 48141001570
        layout = "after-warmup"
        chosen = run_test("cold-after-warmup", "cold", layout)
        warm = run_test("warm", "warm", layout)
        positive = run_test("positive", "positive", layout)
        outcome["selectedLayout"] = layout
        outcome["coldMatched"] = cold_match(chosen)
        outcome["warmMatched"] = warm_match(warm, 0)
        outcome["positiveMatched"] = warm_match(positive, 152)
        outcome["decision"] = ("CAST_CACHE_CAUSAL_CONTRAST" if all(
            outcome[k] for k in ("coldMatched", "warmMatched", "positiveMatched"))
            else "CAST_CACHE_NOT_ATTRIBUTED")
        if outcome["decision"] == "CAST_CACHE_CAUSAL_CONTRAST":
            off = run_test("cold-osr-off", "cold", layout, osr_off=True)
            outcome["osrOffColdMatched"] = cold_match(off)
            if not outcome["osrOffColdMatched"] and same_reset(off) and off["raw"] == 0:
                run_test("cold-default-disassembly", "cold", layout, asm=True)
    except Exception as error:
        outcome["error"] = str(error)
        raise
    finally:
        (out / "result.json").write_text(json.dumps(outcome, indent=2) + "\n", encoding="utf-8")
        print(json.dumps({"decision": outcome["decision"], "windows": len(outcome["windows"])}), flush=True)


if __name__ == "__main__":
    main()
