from pathlib import Path
import json
import os
import re
import subprocess as sp
import tempfile

from overlay import apply

REPO = Path.cwd()
OUT = REPO / "read-osr-evidence"
OUT.mkdir()
SOURCES = {
    "current-dev": "2fcc2ae252487b6119dd3b7cf1a37d5a9c0bcb7f",
    "failing-parent": "97df0ac5694a8d239980f66dfc654916604bd253",
    "failing-merge": "944b6c3e87c4cbacf303d817d4135245f972ed59",
}
CASE = "SuccessfulSuspensionsShouldNotAllocateAfterWarmup"
BUILD = "test/SharpLink.UnitTests/SharpLink.UnitTests.csproj"
DLL = "test/SharpLink.UnitTests/bin/Release/net10.0/SharpLink.UnitTests.dll"
FILTER = f"/*/*/ReadOwnershipPipeReaderLifetimeTests/{CASE}"
WORK = Path(tempfile.mkdtemp(prefix="sl-rd-"))
rows = []


def cmd(argv, cwd=REPO, log=None, check=True, **kw):
    result = sp.run(argv, cwd=cwd, stdout=sp.PIPE, stderr=sp.STDOUT,
                    text=True, encoding="utf-8", errors="replace", **kw)
    if log:
        (OUT / log).write_text(result.stdout, encoding="utf-8")
    if check and result.returncode:
        raise RuntimeError(f"exit={result.returncode} {argv}: {result.stdout[-4500:]}")
    return result


def snapshot():
    cmd(["git", "fetch", "--no-tags", "origin", *SOURCES.values()], log="fetch.log", timeout=150)
    equal = cmd(["git", "diff", "--exit-code", SOURCES["failing-parent"], SOURCES["failing-merge"], "--",
                 "src/SharpLink.Runtime", "test/SharpLink.UnitTests/Runtime"], log="reader-diff.log")
    assert equal.returncode == 0
    for label, sha in SOURCES.items():
        resolved = cmd(["git", "rev-parse", f"{sha}^{{commit}}"]).stdout.strip()
        if resolved != sha:
            raise RuntimeError(f"snapshot changed: {label} resolved to {resolved}")
        directory = WORK / label
        directory.mkdir()
        archive = WORK / f"{label}.tar"
        cmd(["git", "archive", "--format=tar", f"--output={archive}", sha])
        cmd(["tar", "-xf", str(archive), "-C", str(directory)])
        archive.unlink()


def build(label, phase):
    cmd(["dotnet", "build", BUILD, "-c", "Release", "-v:q"], cwd=WORK / label,
        log=f"{label}-{phase}-build.log", timeout=240)


def run(label, mode, step, *, direct=True, phase=False):
    name = f"{label}-{mode}-{step:02}"
    env = os.environ.copy()
    for var in ("COMPlus_gcConcurrent", "DOTNET_gcConcurrent", "DOTNET_DiagnosticPorts",
                "COMPlus_DiagnosticPorts", "DOTNET_DefaultDiagnosticPortSuspend",
                "COMPlus_DefaultDiagnosticPortSuspend", "DOTNET_TC_OnStackReplacement",
                "COMPlus_TC_OnStackReplacement", "DOTNET_OSR_HitLimit", "COMPlus_OSR_HitLimit",
                "DOTNET_OSR_CounterBump", "COMPlus_OSR_CounterBump",
                "DOTNET_TC_OnStackReplacement_InitialCounter", "COMPlus_TC_OnStackReplacement_InitialCounter",
                "SHARPLINK_READ_OWNERSHIP_ALLOCATION_PROBE", "SHARPLINK_READ_ALLOCATION_DIAGNOSTIC"):
        env.pop(var, None)
    if direct:
        env["SHARPLINK_READ_OWNERSHIP_ALLOCATION_PROBE"] = CASE
        env["DOTNET_gcConcurrent"] = "0"
    if mode.endswith("off"):
        env["DOTNET_TC_OnStackReplacement"] = "0"
    if mode.endswith("late"):
        env["DOTNET_OSR_HitLimit"] = "1"
        env["DOTNET_TC_OnStackReplacement_InitialCounter"] = "0x800"
    if phase:
        env["DOTNET_JitDisasm"] = "MeasureWarmSuspensionsWithoutCollection"
        env["DOTNET_JitStdOutFile"] = str(OUT / f"{name}-jit.log")

    r = cmd(["dotnet", DLL, "--treenode-filter", FILTER], cwd=WORK / label, check=False,
            timeout=80, log=f"{name}.log", env=env)
    log = re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", r.stdout)
    measured = re.search(r"must allocate 0 bytes, got (\d+)", log)
    counts = dict((key, int(value)) for key, value in re.findall(
        r"(?m)^\s*(total|failed|succeeded|skipped): (\d+)\s*$", log))
    one_case = counts.get("total") == 1 and counts.get("skipped") == 0
    success = r.returncode == 0 and one_case and counts.get("succeeded") == 1
    valid_exit = success or (r.returncode == 2 and one_case and counts.get("failed") == 1 and measured is not None)
    if success and direct:
        valid_exit = f"READ_OWNERSHIP_ALLOCATION_ZERO|case={CASE}|" in log
    m = re.search(r"CAST_CACHE_PHASE\|([^\r\n]+)", log)
    packet = dict(pair.split("=", 1) for pair in m[1].split("|")) if m else None
    jit = OUT / f"{name}-jit.log"
    tier1_osr = "Tier1-OSR" in jit.read_text(encoding="utf-8", errors="replace") if jit.exists() else None
    allocated = int(measured[1]) if measured else 0 if success else None
    cast_table_match = None
    if packet is not None:
        previous, current = int(packet["before-read"]), int(packet["after-read"])
        cast_table_match = (previous != current and allocated == 24 + 4 * current)
        valid_exit = valid_exit and allocated == int(packet["bytes"]) and int(packet["positive"]) >= 128
    if phase and packet is None:
        valid_exit = False
    row = {"name": name, "source": label, "sha": SOURCES[label], "mode": mode,
           "actual_child": direct, "exit": r.returncode, "B": allocated, "cache": packet,
           "cast_table_match": cast_table_match, "tier1_osr": tier1_osr, "valid": valid_exit}
    rows.append(row)
    print(json.dumps(row), flush=True)
    save()


def save():
    (OUT / "summary.json").write_text(json.dumps({
        "sources": SOURCES, "fixture": os.environ.get("GITHUB_SHA"), "rows": rows,
        "observed_98352": [r["name"] for r in rows if r["B"] == 98_352],
        "observed_table_sized_transition": [r["name"] for r in rows if r["cast_table_match"]],
        "invalid": [r["name"] for r in rows if not r["valid"]],
        "scope": "single targeted exact-byte existing unit fixture; no changed gates and no throughput/tail sampling",
    }, indent=2), encoding="utf-8")


cmd(["dotnet", "--info"], log="dotnet-info.log")
cmd(["uname", "-a"], log="kernel.log")
save()
snapshot()
for l in SOURCES:
    build(l, "exact")
    run(l, "official-parent", 0, direct=False)
for order in (tuple(SOURCES), tuple(reversed(SOURCES))):
    for l in order:
        run(l, "exact-default", len(rows))
        run(l, "exact-off", len(rows))

# The unmodified observations above are separated from each temporary diagnostic.
# Read the actual VM table length outside the original byte-counter window.
for l in ("failing-parent", "failing-merge"):
    apply(WORK / l)
    build(l, "phase")
for mode in ("phase-default", "phase-late", "phase-off"):
    for l in ("failing-parent", "failing-merge"):
        run(l, mode, len(rows), phase=True)
save()
if any(not r["valid"] for r in rows):
    raise SystemExit("A diagnostic did not produce a valid test receipt; inspect raw logs.")
