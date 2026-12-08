"""Narrow compiler challenge for the actual Lease Race current overlay.

Each build starts from a separate pristine worktree of a single subject, with
the same existing hook/test overlay and default build command unless the row
explicitly changes one command factor. No regression verdict or CI softening.
"""
import gzip
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys


SUBJECT = "1546aaff031c0c8def8d58bb0c2087110bac489e"
TREE = "3a28f20c99fcc0b002d4162f0f8c8839d2819577"
UNIT = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
UNIT_DIR = Path(UNIT).parent
TFM = "net10.0"
HOST = UNIT_DIR / "obj/Release/net10.0/apphost"
EXE = UNIT_DIR / "bin/Release/net10.0/SharpLink.UnitTests"
ORIGINAL = ["dotnet", "build", UNIT, "-c", "Release", "-v", "minimal"]


def main():
    tools = Path(__file__).resolve().parent
    repo = tools.parents[1]
    scratch = Path(os.environ["RUNNER_TEMP"])
    out = scratch / "lease-apphost-factor"
    out.mkdir()
    answer = {"decision": "INCOMPLETE", "subject": SUBJECT, "tree": TREE, "rows": [],
              "hostedImage": os.environ.get("ImageVersion"), "overlay": "original Lease Race apply.py"}

    def run(name, argv, *, cwd=repo, timeout=200, required=True):
        print(f"starting {name}", flush=True)
        with (out / f"{name}.log").open("w", encoding="utf-8") as log:
            result = subprocess.run(argv, cwd=cwd, stdout=log, stderr=subprocess.STDOUT,
                                    timeout=timeout, check=False)
        if required and result.returncode:
            raise RuntimeError(f"{name}: exit {result.returncode}")
        return result.returncode

    def git(*args, cwd=repo):
        return subprocess.check_output(["git", *args], cwd=cwd, text=True).strip()

    def row(label, sdk, shape):
        work = scratch / f"lease-compiler-{label}"
        run(f"{label}-worktree", ["git", "worktree", "add", "--detach", str(work), SUBJECT])
        if git("rev-parse", "HEAD", cwd=work) != SUBJECT or (work / UNIT_DIR / "obj").exists() or (
                work / UNIT_DIR / "bin").exists():
            raise RuntimeError(f"{label} did not start with independent empty outputs")
        run(f"{label}-overlay", [sys.executable, str(tools / "apply.py"), "--root", str(work),
                                  "--arm", "current", "--subject-sha", SUBJECT,
                                  "--record", str(out / f"{label}-overlay.json")])
        pin = work / "global.json"
        config = json.loads(pin.read_text(encoding="utf-8"))
        config["sdk"].update(version=sdk, rollForward="disable")
        pin.write_text(json.dumps(config, indent=2) + "\n", encoding="utf-8")
        run(f"{label}-sdk", ["dotnet", "--version"], cwd=work)
        if (out / f"{label}-sdk.log").read_text(encoding="utf-8").strip() != sdk:
            raise RuntimeError(f"{label} did not select the pinned SDK")
        # GitHub-hosted only: clear our preceding row's build servers. Nothing
        # shares a project bin/obj path and no row starts an overlapping build.
        run(f"{label}-shutdown", ["dotnet", "build-server", "shutdown"], cwd=work)
        run(f"{label}-env", ["dotnet", "--info"], cwd=work)
        args = list(ORIGINAL)
        if shape == "split-restore":
            run(f"{label}-restore", ["dotnet", "restore", UNIT], cwd=work)
            args += ["--no-restore"]
        if shape == "explicit-net10":
            args += ["--framework", TFM]
        detail = out / f"{label}-msbuild-diagnostic.log"
        traced = args + [f"-bl:{out / (label + '.binlog')};ProjectImports=None",
                         f"-flp:logfile={detail};verbosity=diagnostic"]
        code = run(f"{label}-build", traced, cwd=work, required=False)
        stdout = (out / f"{label}-build.log").read_text(encoding="utf-8")
        notes = []
        if detail.exists():
            for line in detail.open(encoding="utf-8-sig", errors="replace"):
                if re.search(r"AppHostIntermediatePath|AppHostSourcePath|Task .CreateAppHost.|"
                             r"Target .(?:_CreateAppHost|_GetAppHostPaths|ResolveAppHosts).|"
                             r"Skipping target ._CreateAppHost.|UseAppHost\s*=|NETCoreSdkVersion\s*=|"
                             r"MSB3030|TargetFrameworks\s*=|unhandled exception", line, re.I):
                    notes.append(line)
            (out / f"{label}-apphost-trace.log").write_text("".join(notes), encoding="utf-8")
            with detail.open("rb") as src, gzip.open(str(detail) + ".gz", "wb", compresslevel=5) as dst:
                shutil.copyfileobj(src, dst)
            detail.unlink()
        executed = (work / EXE).exists() and (work / HOST).exists()
        verdict = {
            "label": label, "sdk": sdk, "shape": shape, "exit": code, "commandWithoutLogs": args,
            "isolatedPath": str(work), "msb3030Apphost": code != 0 and "MSB3030" in stdout and "/apphost" in stdout,
            "expectedIntermediateApphost": (work / HOST).exists(), "testExecutable": (work / EXE).exists(),
            "ready": code == 0 and executed,
        }
        answer["rows"].append(verdict)
        print(json.dumps(verdict), flush=True)
        return verdict

    try:
        if os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted" or os.environ.get("RUNNER_OS") != "Linux":
            raise RuntimeError("This split worktree input is for one GitHub-hosted Linux job only.")
        if git("rev-parse", SUBJECT + "^{tree}") != TREE:
            raise RuntimeError("Unexpected product/test fixture tree")
        run("installed-sdks", ["dotnet", "--list-sdks"])
        run("installed-runtimes", ["dotnet", "--list-runtimes"])
        b = row("01-sdk101-direct", "11.0.101", "original-direct")
        a = row("02-sdk100-direct", "11.0.100", "original-direct")
        if b["msb3030Apphost"] and a["ready"]:
            c = row("03-sdk101-split", "11.0.101", "split-restore")
            if c["ready"]:
                answer["decision"] = "SDK_PATCH_AND_IMPLICIT_RESTORE_INTERACTION"
            else:
                d = row("04-sdk101-explicit-net10", "11.0.101", "explicit-net10")
                answer["decision"] = ("SDK_PATCH_AND_TARGET_SELECTION_INTERACTION" if d["ready"]
                                      else "SDK_PATCH_REPRODUCED_NO_PROJECT_SHAPE_BYPASS")
        elif b["ready"] and a["ready"]:
            answer["decision"] = "INDEPENDENT_CURRENT_PROJECT_DID_NOT_REPRODUCE"
        else:
            answer["decision"] = "SDK_OR_BUILD_SHAPE_NOT_SEPARATED"
    except Exception as error:
        answer["error"] = str(error)
        raise
    finally:
        (out / "result.json").write_text(json.dumps(answer, indent=2) + "\n", encoding="utf-8")
        print(json.dumps({"decision": answer["decision"], "rows": len(answer["rows"])}), flush=True)


if __name__ == "__main__":
    main()
