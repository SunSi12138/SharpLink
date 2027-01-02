#!/usr/bin/env python3
"""Seal an original package batch and audit promotion evidence. No publication credentials or push operations."""

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
import runpy
import subprocess
import tempfile
from urllib.error import HTTPError
from urllib.request import urlopen
from zipfile import ZipFile

HERE = Path(__file__).resolve().parent
PAIRS = runpy.run_path(str(HERE / "verify-package-pairs.py"))
TOOL = runpy.run_path(str(HERE / "verify-cli-package.py"))
INVENTORY = runpy.run_path(str(HERE / "package_inventory.py"))
ROOT = HERE.parent
DESKTOP = ("linux-x64", "linux-arm64", "windows-x64", "windows-arm64", "macos-arm64", "macos-x64")
NATIVE = ("linux-x64", "win-x64", "osx-arm64")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(path):
    return PAIRS["digest"](path).hex()


def read(path):
    return json.loads(path.read_text(encoding="utf-8"))


def write(path, data):
    path.write_text(json.dumps(data, sort_keys=True, indent=2) + "\n", encoding="utf-8")


def stable(version, commit):
    require(re.fullmatch(r"5\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)", version), "Expected stable 5.x release")
    require(re.fullmatch("[0-9a-f]{40}", commit), "Invalid source commit")
    require(PAIRS["reviewed_candidate"](ROOT, read(HERE / "release-versions.json")) == version,
            "Version does not match reviewed package and project versions")


def batch(root, version, commit, run, attempt, cli_sha):
    require(re.fullmatch("[1-9][0-9]*", str(run)) and re.fullmatch("[1-9][0-9]*", str(attempt)),
            "Missing validation run identity")
    return dict(format=1, run=int(run), attempt=int(attempt),
                **verified_archives(root, version, commit, cli_sha))


def verified_archives(root, version, commit, cli_sha):
    """Verify a local batch without assigning a tag validation run to it."""
    stable(version, commit)
    packages = root / "nuget"
    manifest = PAIRS["smoke"]["package_manifest"](packages, version, commit)
    PAIRS["check_pins"](root / "packages.sha256", manifest)
    cli = TOOL["candidate"](root / "cli", version)
    require(re.fullmatch("[a-f0-9]{64}", cli_sha), "Missing verified tool SHA")
    TOOL["verify_package"](cli, version, commit, cli_sha)
    items = []
    for package in INVENTORY["packages_for_version"](version):
        for ext in ("nupkg", "snupkg"):
            name = f"{package}.{version}.{ext}"
            path = packages / name
            require(path.is_file() and not path.is_symlink(), f"Expected regular file {name}")
            items.append(dict(id=package, kind="library" if ext == "nupkg" else "symbols",
                              file=name, sha256=manifest[name]["sha256"]))
    items.append(dict(id=TOOL["TOOL"], file=cli.name, kind="tool", sha256=cli_sha))
    return dict(version=version, commit=commit, inventory=digest(root / "packages.sha256"), files=items)


def verify_run(directory, label, run, commit, version):
    metadata = read(directory / f"{label}.json")
    path, event, branch = {
        "validation": ("release-gate.yml", "push", "v" + version),
        "soak": ("nightly.yml", "workflow_dispatch", "main"),
        "performance": ("performance-evidence.yml", "workflow_dispatch", "main"),
    }[label]
    require(metadata["repository"]["full_name"] == "SunSi12138/SharpLink" and
            metadata["head_repository"]["full_name"] == metadata["repository"]["full_name"] and
            metadata["path"] == ".github/workflows/" + path and metadata["event"] == event and
            metadata["head_sha"] == commit and metadata["head_branch"] == branch and metadata["id"] == int(run)
            and metadata["status"] == "completed" and metadata["conclusion"] == "success",
            f"Unexpected {label} run, source, event or conclusion")
    attempt = metadata["run_attempt"]
    pages = read(directory / f"{label}-jobs.json")
    jobs = [job for page in pages for job in page["jobs"]]
    require(jobs and len(jobs) == pages[0]["total_count"], f"Incomplete {label} job listing")
    for job in jobs:
        require(job["run_id"] == metadata["id"] and job["run_attempt"] == attempt and job["head_sha"] == commit,
                f"Stale job in {label}")
    return attempt, jobs


def cells(label):
    # GitHub identifies matrix jobs as "job (axis, ...)" and reusable jobs as
    # "caller / job (...)". Match whole axis values to avoid prefix collisions.
    if label == "performance":
        return [("v5-paired", "")]
    if label == "soak":
        return [("node-1h", ""), ("generated-abi-dynamic-module-soak", ""),
                ("release-soak", "tcp"), ("release-soak", "sharedmemory")]
    return ([(name, "") for name in ("pack", "allocation-gate", "interop-smoke", "release-summary",
                                     "codec-compatibility / summary", "codec-mobile-evidence / android",
                                     "codec-mobile-evidence / desktop-reference", "codec-mobile-evidence / summary")] +
            [("codec-mobile-evidence / ios-coreclr", "ios-simulator-arm64"),
             ("codec-mobile-evidence / ios-coreclr", "ios-simulator-x64")] +
            [("v5-codecs", os) for os in ("ubuntu-24.04", "macos-15")] +
            [(job, tfm) for job in ("v5-package-measurements", "v5-stream-matrix") for tfm in INVENTORY["TARGETS"]] +
            [("v5-consumers", f"{host}, {tfm}") for host in ("ubuntu-24.04", "windows-2025")
             for tfm in ("net10.0", "net11.0")] +
            [(job, host) for job, hosts in (
                ("matrix-build-test", ("ubuntu-latest", "windows-latest", "macos-latest")),
                ("chaos-smoke", ("ubuntu-latest", "windows-latest", "macos-15")),
                ("aot-smoke", NATIVE), ("packaged-trim-aot / packaged-consumers", NATIVE),
                ("codec-compatibility / produce", DESKTOP), ("codec-compatibility / verify", DESKTOP))
             for host in hosts])


def matrix(label, jobs):
    reports = []
    for name, axis in cells(label):
        def matches(job):
            key, _, axes = job["name"].partition(" (")
            if name in ("v5-consumers", "v5-package-measurements", "v5-codecs", "v5-stream-matrix"):
                return job["name"] == f"{name} ({axis})"
            return key == name and (not axis or axis in axes.rstrip(")").split(", "))

        choices = [j for j in jobs if matches(j)]
        outcome = "Missing"
        if len(choices) == 1:
            outcome = {"success": "Passed", "skipped": "Skipped"}.get(choices[0]["conclusion"], "Failed")
        elif choices:
            outcome = "Duplicate"
        report = dict(run=label, name=name, axis=axis, status=outcome)
        if len(choices) == 1:
            job = choices[0]
            report["conclusion"] = job["conclusion"]
            if axis == "ios-simulator-x64" and job["conclusion"] == "failure":
                # The Intel runner may lack the required workload. A later
                # compilation, simulator or codec failure is still a failure.
                failures = [s["name"] for s in job.get("steps", []) if s["conclusion"] == "failure"]
                inspected = [s["conclusion"] for s in job.get("steps", [])
                             if s["name"] == "Inspect the installed Xcode version"]
                if ("macos-26-intel" in job["name"].partition(" (")[2].rstrip(")").split(", ")
                        and inspected == ["success"] and
                        failures == ["Require Xcode 27.2 for the GA iOS workload"]):
                    report.update(status="Unsupported",
                                  reason="Experimental Intel simulator failed the Xcode 27.2 prerequisite")
        reports.append(report)
    return reports


RESOURCE_KEYS = ("managed", "rss", "handles", "threads")
IDLE_ADMISSION = dict(Active=0, Queued=0, IdentityPartitions=0, DroppedNotifications=0)
TICKS_PER_SECOND = 10_000_000  # TimeSpan ticks, independent of Stopwatch frequency.


def valid_memory(sample):
    return isinstance(sample, dict) and all(type(sample.get(key)) is int and sample[key] > 0 for key in RESOURCE_KEYS)


def ticks(seconds):
    require(type(seconds) in (int, float) and math.isfinite(seconds) and seconds >= 0, "Invalid Node duration")
    return round(seconds * TICKS_PER_SECOND)


def validate_soak(report, run, attempt, commit):
    require(report["commit"] == commit and report["run"] == str(run) and report["attempt"] == str(attempt),
            "Node soak belongs to a different run, attempt or commit")
    validate_node_workload(report)


def validate_node_workload(report):
    _validate_node_report(report)
    require(report["workSeconds"] >= 3600, "Missing full continuous RC soak")


def _validate_node_report(report):
    require(report["status"] == "Passed" and report["mode"] == "single-process" and report["pid"] > 0
            and ticks(report["seconds"]) == ticks(report.get("workSeconds")) + ticks(report.get("overheadSeconds"))
            and report["seconds"] >= report["workSeconds"] and report["cycles"] >= 2 and report["sessions"] == 0
            and report.get("serverState") == report.get("callerState") == "Stopped"
            and report.get("serverAdmission") == report.get("callerAdmission") == IDLE_ADMISSION
            and report["leases"] == 0 and report["lastUnreleased"] is None and report["errors"] == 0
            and report["rotations"] == report["disconnects"] == report["cycles"]
            and report["callbackDrains"] == report["cycles"] and report["leaseObservations"] > 0
            and report["completedSessions"] == 2 * report["cycles"]
            and report["confirmedUnsubscribes"] == report["unsubscribes"] == report["callbacks"] == report["duplex"]
            and min(report["callbacks"], report["unsubscribes"], report["duplex"]) >= report["cycles"]
            and report["failure"] is None and valid_memory(report["before"]) and valid_memory(report["after"]),
            "Missing full continuous RC soak")


def validate_checkpoints(directory, report):
    _validate_windows(directory, report, 60)


def _validate_windows(directory, report, slice_seconds):
    # Every completed rotation produces one entry after both sessions and
    # all leases have retired. Never combine fragments across retries.
    counters = ("callbacks", "confirmedUnsubscribes", "duplex")
    # Both probes allow 45 extra seconds for rotation, disposal and the idle baseline.
    elapsed, count, work = 0, 0, 0
    peak = dict.fromkeys(RESOURCE_KEYS, 0)
    first = None
    totals = dict.fromkeys(counters, 0)
    with (directory / "checkpoints.jsonl").open(encoding="utf-8") as records:
        for count, line in enumerate(records, 1):
            row = json.loads(line)
            start, end = row.get("workStartTicks"), row.get("workEndTicks")
            current = ticks(row["seconds"])
            require(type(start) is int and type(end) is int and elapsed <= start < end <= current
                    and slice_seconds * TICKS_PER_SECOND <= end - start <= current - elapsed
                    <= (slice_seconds + 45) * TICKS_PER_SECOND,
                    f"Invalid Node work window {count}")
            work += end - start
            require(all(row[key] == report[key] for key in ("commit", "run", "attempt", "pid"))
                    and row["cycles"] == count == row["callbackDrains"]
                    and row["completedSessions"] == 2 * count and row["leases"] == row["sessions"] == 0
                    and row["serverAdmission"] == row["callerAdmission"] == IDLE_ADMISSION and row["collectibleAlive"] is False
                    and ticks(row.get("workSeconds")) == work and ticks(row.get("overheadSeconds")) == current - work
                    and row["seconds"] <= report["seconds"]
                    and row["callbacks"] == row["duplex"] == row["confirmedUnsubscribes"]
                    and all(row[key] > totals[key] for key in counters)
                    and valid_memory(row["memory"]),
                    f"Invalid soak checkpoint {count}")
            elapsed = current
            first = first or row["memory"]
            peak = {key: max(peak[key], row["memory"][key]) for key in RESOURCE_KEYS}
            totals = {key: row[key] for key in counters}
    require(count == report["cycles"] and ticks(report["seconds"]) - elapsed <= 45 * TICKS_PER_SECOND
            and ticks(report.get("workSeconds")) == work
            and ticks(report.get("overheadSeconds")) == ticks(report["seconds"]) - work
            and all(report[key] == total for key, total in totals.items()),
            "Incomplete soak checkpoints")
    require(report.get("firstIdle") == first and report.get("checkpointPeak") == peak, "Invalid idle resource samples")
    for key, baseline in (("afterMinusBefore", report["before"]), ("afterMinusFirstIdle", first),
                          ("afterMinusPeak", peak)):
        require(report.get(key) == {k: report["after"][k] - baseline[k] for k in RESOURCE_KEYS},
                f"Invalid Node resource change: {key}")


def short_probe(directory, run, attempt, commit):
    # The PR smoke has separate three-second windows and cannot issue RC evidence.
    report = read(directory / "final.json")
    require(report["commit"] == commit and report["run"] == str(run) and report["attempt"] == str(attempt),
            "Short probe belongs to a different run, attempt or commit")
    _validate_node_report(report)
    require(10 <= report["workSeconds"] <= report["seconds"] < 3600, "Invalid short probe duration")
    _validate_windows(directory, report, 3)


def node_soak(directory, run, attempt, commit):
    report = read(directory / "final.json")
    validate_soak(report, run, attempt, commit)
    validate_checkpoints(directory, report)


def hosted_soaks(directory, commit, run, attempt):
    operations = ("Unary", "ServerStreamingEarlyBreak", "ClientStreaming", "Cancellation", "OneWay", "DuplexStreaming")
    idle = dict.fromkeys(("sharplink.connections.active", "sharplink.calls.active", "sharplink.requests.pending",
                          "sharplink.streams.active", "sharplink.send.queue.bytes"), 0)
    for transport in ("tcp", "sharedmemory"):
        report = read(directory / transport / f"release-60m-{transport}.json")
        require(report["Transport"].lower() == transport and report["Status"] == "Passed" and report["IsFinal"] is True
                and report["ExitCode"] == 0 and report["Commit"] == commit and report["Success"] > 0
                and report["RunId"] == str(run) and report["RunAttempt"] == str(attempt)
                and math.isfinite(report["DurationSeconds"]) and math.isfinite(report["ActualElapsedSeconds"])
                and report["ActualElapsedSeconds"] >= report["DurationSeconds"] >= 3600
                and report["UnexpectedFailures"] == report["UnobservedTaskExceptions"] == 0
                and report["WorkingTreeDirty"] is False and report["Phase"] == "Completed"
                and report["TerminalFailure"] is None and report["RestartCount"] > 0 and report["ExpectedFailures"] > 0
                and all(report["OperationAttempts"].get(key, 0) > 0 for key in operations)
                and report["Drain"]["Drained"] is True and report["Drain"]["Metrics"] == report["FinalMetrics"] == idle
                and report["Drain"]["ActiveCallBreakdown"] == report["ActiveCallBreakdown"] == {}
                and report["ClientErrors"] == report["ServerErrors"] == [],
                f"Missing successful one-hour {transport} evidence")
        runpy.run_path(str(HERE / "check_chaos_memory.py"))["check"](report)
    try:
        runpy.run_path(str(HERE / "check_abi_churn.py"))["check"](directory / "abi", commit, run, attempt, 3600)
    except ValueError as error:
        raise ValueError(f"Invalid one-hour generated ABI evidence: {error}") from error


def paired_performance(directory, commit):
    review = runpy.run_path(str(HERE / "perf/v5/compare.py"))["check"](directory)
    require(review["candidate"] == commit and review["profile"] == "full" and review["status"] == "Measured"
            and not review["skipped"], "Full v3.3.0 paired performance evidence required")
    return review


def verify_evidence(root, env):
    version, commit = env["TARGET_VERSION"], env["GITHUB_SHA"]
    stable(version, commit)
    require(env["GITHUB_REF"] == "refs/heads/main" and env["PROTECTED"] == "true", "Expected protected main")
    require(subprocess.check_output(["git", "rev-parse", f"refs/tags/v{version}^{{commit}}"],
                                    text=True).strip() == commit, "Tag does not resolve to this commit")
    require(subprocess.check_output(["git", "rev-parse", "refs/remotes/origin/main"], text=True).strip() == commit,
            "The protected main tip has changed. Revalidate the intended release.")
    receipts = root / "runs"
    rows, attempts = [], {}
    for label in ("validation", "soak", "performance"):
        attempts[label], jobs = verify_run(receipts, label, env[label.upper() + "_RUN"], commit, version)
        if label == "validation":
            validation_jobs = jobs
        rows.extend(matrix(label, jobs))
    write(root / "matrix.json", rows)
    for row in rows:
        print(row["run"], row["name"], row["axis"], row["status"], row.get("reason", ""))
    require(all(row["status"] in ("Passed", "Unsupported") for row in rows), "Required job did not pass")
    runpy.run_path(str(HERE / "release_tests.py"))["replay"](
        root / "tunit", commit, env["VALIDATION_RUN"], attempts["validation"], validation_jobs)
    runpy.run_path(str(HERE / "release_isolated.py"))["replay"](
        root / "isolated", root / "tunit/Linux", commit, env["VALIDATION_RUN"], attempts["validation"], validation_jobs)
    runpy.run_path(str(HERE / "perf/v5/telemetry/replay.py"))["verify_release"](
        root / "telemetry", commit, env["VALIDATION_RUN"], attempts["validation"], validation_jobs)
    node_soak(root / "soak", env["SOAK_RUN"], attempts["soak"], commit)
    hosted_soaks(root / "soak", commit, env["SOAK_RUN"], attempts["soak"])
    write(root / "paired-review.json", paired_performance(root / "performance", commit))
    frozen = root / "batch.json"
    require(digest(frozen) == env["MANIFEST_SHA256"], "Frozen manifest digest mismatch")
    original = read(frozen)
    observed = batch(root, version, commit, env["VALIDATION_RUN"], attempts["validation"],
                     original["files"][-1]["sha256"])
    require(original == observed, "Batch differs from the original validation run")
    runpy.run_path(str(HERE / "release_measurements.py"))["verify_release"](root, observed, validation_jobs)
    runpy.run_path(str(HERE / "release_interop.py"))["verify_release"](root, observed, validation_jobs)
    return observed


def same_contents(candidate, published):
    # The repository adds its own signature. Compare every other logical file
    # exactly, including the nuspec, DLLs, targets and embedded analyzer assets.
    with ZipFile(candidate) as left, ZipFile(published) as right:
        a, b = left.namelist(), right.namelist()
        require(len(a) == len(set(a)) and len(b) == len(set(b)) and ".signature.p7s" in b and
                set(a) - {".signature.p7s"} == set(b) - {".signature.p7s"}, "Published package inventory differs")
        for name in a:
            if name == ".signature.p7s":
                continue
            require(left.getinfo(name).file_size == right.getinfo(name).file_size and
                    left.read(name) == right.read(name), f"Published package differs at {name}")


def published_copy(item, version, candidate):
    package = item["id"].lower()
    symbols = item.get("kind") == "symbols"
    # NuGet's flat container serves signed libraries and tools only. The
    # symbol archive is distributed unchanged on the symbol-package CDN.
    if symbols:
        require(candidate.name == f"{item['id']}.{version}.snupkg", "Unexpected symbol archive identity")
        url = f"https://globalcdn.nuget.org/symbol-packages/{candidate.name.lower()}"
    else:
        url = f"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{candidate.name.lower()}"
    try:
        response = urlopen(url, timeout=45)
    except HTTPError as error:
        if error.code == 404 and error.url == url:
            return None
        raise
    with response, tempfile.TemporaryDirectory() as tmp:
        require(response.url == url and response.status == 200, "Unexpected NuGet response")
        target = Path(tmp) / candidate.name
        with target.open("xb") as output:
            while block := response.read(1024 * 1024):
                output.write(block)
                require(output.tell() <= candidate.stat().st_size + 4 * 1024 * 1024, "Unexpected archive size")
        if symbols:
            observed = digest(target)
            require(observed == item["sha256"], f"Published symbols differ for {candidate.name}")
            return observed
        subprocess.run(["dotnet", "nuget", "verify", "--all", target], check=True, timeout=120)
        same_contents(candidate, target)
        return digest(target)


def plan(root, manifest, observe=published_copy):
    decisions = []
    for item in manifest["files"]:
        directory = "cli" if item["kind"] == "tool" else "nuget"
        candidate = root / directory / item["file"]
        require(digest(candidate) == item["sha256"], "Changed archive during preflight")
        existing = observe(item, manifest["version"], candidate)
        decision = dict(file=f"{directory}/{candidate.name}", sha256=item["sha256"],
                        kind=item["kind"], action="present" if existing else "missing")
        decision["symbolSha256" if item["kind"] == "symbols" else "signedSha256"] = existing
        decisions.append(decision)
    return decisions


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("seal", "audit", "confirm", "check-soak", "check-short-probe"))
    parser.add_argument("--root", type=Path, default=Path("artifacts"))
    args = parser.parse_args()
    root, env = args.root, os.environ
    if args.command in ("check-short-probe", "check-soak"):
        check = short_probe if args.command == "check-short-probe" else node_soak
        check(root, env["GITHUB_RUN_ID"], env["GITHUB_RUN_ATTEMPT"], env["GITHUB_SHA"])
        return
    if args.command == "seal":
        manifest = batch(root, TOOL["VERSION"], env["GITHUB_SHA"], env["GITHUB_RUN_ID"],
                         env["GITHUB_RUN_ATTEMPT"], env["CLI_SHA256"])
        write(root / "batch.json", manifest)
        print("Frozen batch SHA256", digest(root / "batch.json"))
        return
    decisions = plan(root, verify_evidence(root, env))
    write(root / f"{args.command}.json", decisions)
    missing = [item["file"] for item in decisions if item["action"] == "missing"]
    print(json.dumps(decisions, indent=2))
    if args.command == "confirm":
        require(not missing, f"Package or symbol publication not yet complete: {missing}")
    else:
        (root / "missing.txt").write_text("".join(f"{name}\n" for name in missing), encoding="utf-8")


if __name__ == "__main__":
    main()
