from pathlib import Path
import json
import os
import re
import shutil
import subprocess as sp
import tempfile

from full_overlay import apply

DEV = "f416e5886d0936903316cf896784728880fa336f"
PR_HEAD = "3c0339356e3ee4f84a726db9153f302984fba3f0"
EXPECTED_CANDIDATE = "697439ce326b624658f718621eba4051ed3d892f"
EXPECTED_TESTS = 2426
REPO = Path.cwd()
WORK = Path(tempfile.mkdtemp(prefix="sl-fast-read-"))
OUT = REPO / "read-fast-evidence"
OUT.mkdir()
rows = []

# Same ordered shell commands as the existing Fast Linux job through Unit Tests.
# Follow its remaining tests after Unit only when that arm passes.
PRE_UNIT = [
    ("restore", ["dotnet", "restore", "Sharplink.slnx"]),
    ("project-boundaries", ["python3", "eng/check-project-reference-boundaries.py"]),
    ("format", ["dotnet", "format", "whitespace", "Sharplink.slnx", "--no-restore", "--verify-no-changes", "--verbosity", "minimal"]),
    ("performance-shell", ["python3", "-m", "unittest", "discover", "-s", "eng/tests", "-p", "test_performance_matrix_*.py", "-v"]),
    ("census", ["python3", "eng/tests/test_regression_full_suite_counts.py"]),
    ("abi-shell", ["python3", "-m", "unittest", "discover", "-s", "eng/tests", "-p", "test_generated_abi_evidence_batch.py", "-v"]),
    ("api-evidence", ["python3", "-m", "unittest", "discover", "-s", "eng/tests", "-p", "test_compare_published_api.py", "-v"]),
    ("api-ledger", ["python3", "-m", "unittest", "discover", "-s", "eng/tests", "-p", "test_api_decision_ledger.py", "-v"]),
    ("dispatch-parity", ["python3", "eng/tests/test_admitted_dispatch_parity.py"]),
    ("maintainability-tests", ["python3", "eng/test-verify-maintainability.py"]),
    ("maintainability", ["bash", "eng/check-maintainability.sh"]),
    ("build", ["dotnet", "build", "Sharplink.slnx", "--no-restore", "-c", "Release", "-v", "minimal"]),
    ("runtime-refs", ["bash", "eng/verify-generated-assembly-dependencies.sh"]),
]
UNIT = ["dotnet", "test", "--project", "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj",
        "-c", "Release", "--no-build", "--results-directory", "test/SharpLink.UnitTests/bin/Release/net10.0/TestResults"]
POST_UNIT = [(name, ["dotnet", "test", "--project", project, "-c", "Release", "--no-build"]) for name, project in [
    ("generator-tests", "test/SharpLink.Generator.Tests/SharpLink.Generator.Tests.csproj"),
    ("load-tests", "test/SharpLink.LoadTest.Tests/SharpLink.LoadTest.Tests.csproj"),
    ("stream-load-tests", "test/SharpLink.StreamLoadTest.Tests/SharpLink.StreamLoadTest.Tests.csproj"),
]]


def invoke(argv, cwd=REPO, log="command.log", check=True, timeout=240, env=None):
    result = sp.run(argv, cwd=cwd, env=env, stdout=sp.PIPE, stderr=sp.STDOUT,
                    text=True, encoding="utf8", errors="replace", timeout=timeout)
    (OUT / log).write_text(result.stdout, encoding="utf8")
    if check and result.returncode:
        raise RuntimeError(f"{argv} failed ({result.returncode}): {result.stdout[-3600:]}")
    return result


def checkout(commit, target):
    invoke(["git", "worktree", "add", "--detach", str(target), commit],
           log=target.name + "-checkout.log")


def save():
    (OUT / "summary.json").write_text(json.dumps({
        "stock": DEV, "product_head": PR_HEAD, "candidate_tree": EXPECTED_CANDIDATE,
        "fixture": os.environ.get("GITHUB_SHA"), "expected_unit_tests_per_full_suite": EXPECTED_TESTS,
        "order": ["exact-stock", "exact-candidate", "phase-candidate-if-reader-fails", "phase-stock-if-reader-fails"],
        "conditions": "same Ubuntu job, official Fast steps and test counts, optional second pair only to attribute a newly witnessed reader failure",
        "rows": rows,
    }, indent=2), encoding="utf8")


def run_unit(label, target, phase):
    env = os.environ.copy()
    for var in ("DOTNET_TC_OnStackReplacement", "COMPlus_TC_OnStackReplacement", "DOTNET_OSR_HitLimit",
                "COMPlus_OSR_HitLimit", "DOTNET_TC_OnStackReplacement_InitialCounter",
                "SHARPLINK_READ_OWNERSHIP_ALLOCATION_PROBE", "SHARPLINK_READ_ALLOCATION_DIAGNOSTIC"):
        env.pop(var, None)
    phase_dir = OUT / (label + "-table")
    if phase:
        phase_dir.mkdir()
        env["SL_COMBINED_FAST_READER_PHASES"] = str(phase_dir)
    r = invoke(UNIT, target, label + "-unit.log", check=False, timeout=240, env=env)
    clean = re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", r.stdout)
    counts = {k: int(v.replace(",", "")) for k, v in re.findall(
        r"(?m)^\s*(total|failed|succeeded|skipped): ([\d,]+)\s*$", clean)}
    run_completed = counts.get("total") == EXPECTED_TESTS and counts.get("skipped") == 0 and r.returncode in (0, 2)
    tests_dir = target / "test/SharpLink.UnitTests/bin/Release/net10.0/TestResults"
    if tests_dir.is_dir():
        shutil.copytree(tests_dir, OUT / (label + "-testresults"))
    direct_failures = sorted(set(re.findall(r"(?m)^failed ([A-Za-z][A-Za-z0-9_]+)\s+\(", clean)))
    matched = sorted(set(int(n) for n in re.findall(
        r"(?:successful suspended read/release|suspended reads with a cached consumer) must allocate 0 bytes, got (\d+)", clean)))
    row = {"label": label, "exit": r.returncode, "counts": counts, "complete": run_completed,
           "failed_tests": direct_failures, "existing_reader_nonzero_B": matched}
    if phase:
        row["phase_receipts"] = []
        for p in sorted(phase_dir.glob("*.txt")):
            line = p.read_text().strip().split("|")
            fields = dict(s.split("=", 1) for s in line[1:]) if line[0] == "CAST_CACHE_PHASE" else {}
            row["phase_receipts"].append({"case_file": p.name, **fields})
    rows.append(row)
    print(json.dumps(row), flush=True)
    save()
    return row


def exact_arm(role, target):
    for step, argv in PRE_UNIT:
        invoke(argv, target, f"exact-{role}-{step}.log", timeout=300)
    row = run_unit("exact-" + role, target, False)
    if row["exit"] == 0 and row["complete"]:
        for step, argv in POST_UNIT:
            invoke(argv, target, f"exact-{role}-{step}.log", timeout=240)
    return row


save()
invoke(["dotnet", "--info"], log="dotnet-info.log")
invoke(["uname", "-a"], log="kernel.log")
invoke(["git", "fetch", "--no-tags", "origin", DEV, PR_HEAD], log="fetch.log", timeout=150)
tree = invoke(["git", "merge-tree", "--write-tree", DEV, PR_HEAD], log="merge-tree.log").stdout.strip()
if tree != EXPECTED_CANDIDATE:
    raise RuntimeError(f"Wrong composed candidate tree: {tree}")
invoke(["git", "diff", "--exit-code", DEV, tree, "--", "src/SharpLink.Runtime",
        "test/SharpLink.UnitTests/Runtime", ".github/workflows/pr-fast.yml"], log="reader-diff.log")
invoke(["git", "diff", "--stat", DEV, tree], log="product-diff.log")
paths = {"stock": WORK / "stock", "candidate": WORK / "candidate"}
synthetic = invoke(["git", "-c", "user.name=SharpLink Validation", "-c", "user.email=validation@example.invalid",
                    "commit-tree", tree, "-p", DEV, "-p", PR_HEAD,
                    "-m", "Runner-local paired Fast candidate"], log="candidate-local-commit.log").stdout.strip()
checkout(DEV, paths["stock"])
checkout(synthetic, paths["candidate"])

exact = [exact_arm(role, paths[role]) for role in ("stock", "candidate")]
if all(r["complete"] for r in exact) and any(r["existing_reader_nonzero_B"] for r in exact):
    # New evidence, not a pass-seeking repeat: look for a changed actual VM table in
    # the same nonzero test window. No added allocation inside the read window.
    for role in ("candidate", "stock"):
        target = paths[role]
        apply(target)
        invoke(["dotnet", "build", "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj", "--no-restore", "-c", "Release", "-v", "q"],
               target, f"phase-{role}-build.log")
        # Keep original TestResults separate before the second full context.
        old = target / "test/SharpLink.UnitTests/bin/Release/net10.0/TestResults"
        if old.exists():
            old.rename(WORK / (role + "-exact-testresults"))
        run_unit("phase-" + role, target, True)

save()
if any(not r["complete"] for r in rows):
    raise SystemExit("One run failed to produce the original complete unit-suite census; see its receipt.")
