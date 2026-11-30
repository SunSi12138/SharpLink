#!/usr/bin/env python3
"""Build both exact pristine product revisions, then run one frozen hosted study."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ARMS = {
    "A": ("008489317b8e1744440845c32dc329176043d140", "5de476220a23f7a9261956c94f536eca640a3785"),
    "B": ("8ca1f553141ac22848b7d5af988dc2b9b7603743", "ddfcc2f56a11d7942b9b5a5ac678533f8965f7d4"),
}
EXPECTED_SDK = "10.0.115"
WORKFLOW = ".github/workflows/s03-paired-timing.yml"
here = Path(__file__).resolve().parent
root = here.parents[1]
out = root/"s03-results"
out.mkdir(exist_ok=False)
dotnet = Path(shutil.which("dotnet") or "missing-dotnet").resolve()
work = Path(tempfile.mkdtemp(prefix="s03-", dir=os.environ.get("RUNNER_TEMP")))
env = {**os.environ, "DOTNET_CLI_TELEMETRY_OPTOUT":"1", "MSBUILDDISABLENODEREUSE":"1",
       "DOTNET_CLI_USE_MSBUILD_SERVER":"0"}


def output(*args, cwd=root):
    return subprocess.check_output(args, env=env, cwd=cwd, text=True).strip()


def clean(cwd, head, tree):
    return (output("git", "rev-parse", "HEAD", cwd=cwd) == head
            and output("git", "rev-parse", "HEAD^{tree}", cwd=cwd) == tree
            and not output("git", "status", "--porcelain", "--untracked-files=no", cwd=cwd))


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


if not dotnet.is_file() or output(str(dotnet), "--version") != EXPECTED_SDK:
    raise RuntimeError("Expected the pinned .NET 10.0.115 SDK.")
files = output("git", "diff", "--name-only", f"{ARMS['B'][0]}..HEAD").splitlines()
if not files or any(p != WORKFLOW and not p.startswith("eng/s03-timing/") for p in files):
    raise RuntimeError(f"Wrong validation-only branch scope: {files}.")
if output("git", "status", "--porcelain", "--untracked-files=no"):
    raise RuntimeError("Validation branch has uncommitted changes.")
identity = dict(
    validation_head=output("git", "rev-parse", "HEAD"),
    validation_tree=output("git", "rev-parse", "HEAD^{tree}"),
    validation_files=files, arms=ARMS,
    runner={k:os.environ.get(k) for k in ("GITHUB_SHA", "GITHUB_REF", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT",
            "RUNNER_NAME", "RUNNER_OS", "RUNNER_ARCH", "ImageOS", "ImageVersion", "PROCESSOR_IDENTIFIER")},
    python=sys.version, git=output("git", "--version"), sdk=output(str(dotnet), "--version"),
    fixture_hashes={f:sha(here/f) for f in ("S03.csproj", "Program.cs", "replay.py", "study.py", "PLAN.md", "verify-latency.py")},
)
(out/"identities.json").write_text(json.dumps(identity, indent=2)+"\n", encoding="utf-8")
apps = {}
for arm, (head, tree) in ARMS.items():
    subprocess.run(["git", "merge-base", "--is-ancestor", head, "HEAD"], cwd=root, env=env, check=True)
    checkout = work/(arm+"src")
    app = work/(arm+"app")
    subprocess.run(["git","-c","core.autocrlf=false","worktree","add","--detach",str(checkout),head],
                   cwd=root, env=env, check=True)
    if not clean(checkout, head, tree):
        raise RuntimeError(f"Wrong source identity before {arm} build.")
    if output(str(dotnet), "--version", cwd=checkout) != EXPECTED_SDK:
        raise RuntimeError(f"Wrong selected SDK for arm {arm}.")
    app.mkdir()
    for f in ("S03.csproj","Program.cs"):
        shutil.copyfile(here/f, app/f)
    with (out/(arm+"-build.log")).open("wb") as log:
        subprocess.run([str(dotnet),"build",str(app/"S03.csproj"),"-c","Release","-m:1",
                        f"-p:SharpLinkRoot={checkout}","-p:UseSharedCompilation=false","-p:NuGetAudit=false"],
                       cwd=checkout,env=env,stdout=log,stderr=subprocess.STDOUT,check=True)
    if not clean(checkout, head, tree):
        raise RuntimeError(f"Tracked source changed during {arm} build.")
    apps[arm] = app/"bin"/"Release"/"net10.0"/"SharpLink.Benchmarks.dll"
    generated = app/"obj"/"Release"/"net10.0"/"generated"
    shutil.copytree(generated,out/(arm+"-generated"))
    (out/(arm+"-binary-hashes.json")).write_text(json.dumps(
        {f.name:sha(f) for f in sorted(apps[arm].parent.iterdir()) if f.is_file()},indent=2)+"\n", encoding="utf-8")

result = subprocess.run([sys.executable,str(here/"study.py"),str(dotnet),str(apps["A"]),str(apps["B"]),str(out/"timing")],
                        cwd=work, env=env)
if (out/"timing"/"rows.jsonl").is_file():
    with (out/"latency-reconciliation.log").open("wb") as log:
        reconcile = subprocess.run([sys.executable,str(here/"verify-latency.py"),str(out/"timing")],
                                   cwd=work,env=env,stdout=log,stderr=subprocess.STDOUT)
    if result.returncode == 0 and reconcile.returncode != 0:
        raise RuntimeError("A scored PASS is invalid because raw latency data could not be reconciled.")
raise SystemExit(result.returncode)
