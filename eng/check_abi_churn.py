#!/usr/bin/env python3
"""Replay SharpLink's serial, ten-case generated ABI soak from its three receipts."""

import argparse
import json
from pathlib import Path
import re


MODES = ("normal", "cancellation-before-first", "cancellation-mid-stream", "consumer-break", "service-exception")
# Shell invocation order. Discovery order between methods is immaterial.
METHODS = (
    ("OneHundredClientReplacementsShouldLeaveOneReusableRegistration", "", (None,)),
    ("MultiClusterReplacementShouldPublishCoordinatorRoutesBeforeOldDrainAndAfterCallerCancellation", "", (None,)),
    ("Api4DynamicStreamExitShouldReleaseItsCollectibleContext", "System.String", MODES),
    ("RejectedApi4DynamicRegistrationShouldReleaseItsCollectibleContext", "", (None,)),
    ("CollectibleContextShouldUnloadAfterFrameworkReferencesAreReleased", "System.Boolean", ("False", "True")),
)
NAMESPACE = "SharpLink.IntegrationTests"
CLASS = "RuntimeAssemblyIntegrationTests"
ANSI = re.compile(r"\x1b\[[0-9;]*m")
NS = 1_000_000_000


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, f"Duplicate field {key}")
        result[key] = value
    return result


def discover(path):
    data = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=unique)
    require(type(data["schemaVersion"]) is int and data["schemaVersion"] == 1 and isinstance(data["tests"], list),
            "Invalid TUnit discovery")
    selected = {name: [] for name, _, _ in METHODS}
    seen = set()
    for test in data["tests"]:
        uid, method = test["uid"], test["type"]["methodName"]
        require(isinstance(uid, str) and uid and uid not in seen, "Missing or duplicate discovery UID")
        seen.add(uid)
        if method in selected:
            selected[method].append(test)

    uids = []
    for name, parameter, cases in METHODS:
        require(len(selected[name]) == len(cases), f"Wrong discovery count for {name}")
        for index, (row, case) in enumerate(zip(selected[name], cases), 1):
            signature = f"({parameter})" if parameter else ""
            uid = f"{NAMESPACE}.{CLASS}.1.1.{name}{signature}.{index}.1.0"
            display = name if case is None else f"{name}({case})"
            info = row["type"]
            require(row["uid"] == uid and row["displayName"] == display
                    and info["namespace"] == NAMESPACE and info["typeName"] == CLASS
                    and info["parameterTypeFullNames"] == ([parameter] if parameter else []),
                    f"Wrong discovery mapping for {display}")
            uids.append(uid)
    return uids


def read_result(lines, context):
    # Only allow the normal HTML report preamble before a complete TUnit summary.
    line = next(lines, "")
    if line == "In process file artifacts produced:":
        require(re.fullmatch(r"- .*/SharpLink\.IntegrationTests-linux-net10\.0-report\.html", next(lines, "")),
                f"Invalid report path in {context}")
        line = next(lines, "")
    require(re.fullmatch(r"Test run summary: Passed! - .*/SharpLink\.IntegrationTests\.dll \(net10\.0\|x64\)", line),
            f"Missing passing TUnit result in {context}")
    for counter in ("total: 1", "failed: 0", "succeeded: 1", "skipped: 0"):
        require(next(lines, "") == counter, f"Expected {counter} in {context}")
    match = re.fullmatch(r"duration: (?:(\d+)m )?(?:(\d+)s )?(\d{1,3})ms", next(lines, ""))
    require(match, f"Missing TUnit duration in {context}")
    minutes, seconds, millis = (int(part or 0) for part in match.groups())
    duration = (minutes * 60 + seconds) * 1000 + millis
    require(0 < duration <= 120_000, f"Invalid TUnit duration in {context}")
    return duration


def replay(path, uids, rounds, identity, timed):
    with path.open(encoding="utf-8") as log:
        lines = (ANSI.sub("", line).strip() for line in log if line.strip())
        if timed:
            header = re.fullmatch(identity + r" started_ns=([1-9][0-9]*)", next(lines, ""))
            require(header, "Missing monotonic ABI soak header or wrong run identity")
            started = previous = int(header[1])
        total_ms = 0
        for number in range(1, rounds + 1):
            for uid in uids:
                context = f"round={number} uid={uid}"
                require(next(lines, "") == context, f"Expected {context}")
                duration = read_result(lines, context)
                total_ms += duration
                if timed:
                    marker = re.fullmatch(r"ended_ns=([1-9][0-9]*)", next(lines, ""))
                    require(marker, f"Missing process completion in {context}")
                    ended = int(marker[1])
                    # Each serial interval includes dotnet startup. Reject regressions,
                    # impossible test durations and holes longer than the 120s timeout.
                    require(duration * 1_000_000 <= ended - previous <= 120 * NS,
                            f"Invalid process interval in {context}")
                    previous = ended
        require(next(lines, None) is None, "Unexpected extra ABI soak output")
        return total_ms, (previous - started) // NS if timed else None


def _check(directory, commit, run, attempt, minimum_seconds, timed, local=False):
    valid_run = (run == attempt == "") if local else all(
        re.fullmatch("[1-9][0-9]*", str(v)) for v in (run, attempt))
    require(valid_run and isinstance(commit, str) and re.fullmatch("[0-9a-f]{40}", commit)
            and type(minimum_seconds) is int and minimum_seconds > 0, "Invalid ABI soak identity or minimum")
    try:
        directory = Path(directory)
        lines = (directory / "summary.txt").read_text(encoding="utf-8").splitlines()
        summary = unique(line.split("=", 1) for line in lines)
        rounds, seconds = int(summary["rounds"]), int(summary["duration_seconds"])
        require(rounds > 0 and seconds >= minimum_seconds, "Empty or short ABI soak")
        require(summary == dict(commit=commit, run=str(run), attempt=str(attempt), rounds=str(rounds),
                                duration_seconds=str(seconds), test_processes=str(rounds * 10),
                                client_registration_replacements=str(rounds * 100),
                                route_publication_before_old_drain=str(rounds), api4_stream_exits=str(rounds * 5),
                                api4_stream_exit_modes=",".join(MODES), registration_rejections=str(rounds),
                                framework_reference_unloads=str(rounds * 2)), "Inconsistent ABI soak summary")
        uids = discover(directory / "tests.json")
        identity = f"commit={commit} run={run} attempt={attempt}"
        total_ms, elapsed = replay(directory / "test.log", uids, rounds, identity, timed)
        require(total_ms < (seconds + 1) * 1000 and seconds <= rounds * len(uids) * 120
                and (not timed or elapsed == seconds),
                "ABI soak elapsed time disagrees with the process log")
        return dict(rounds=rounds, test_processes=rounds * len(uids), duration_seconds=seconds,
                    test_duration_ms=total_ms, timed=timed)
    except (OSError, KeyError, TypeError, RecursionError) as exc:
        raise ValueError(f"Missing or malformed ABI soak receipt: {exc}") from exc


def check(directory, commit, run, attempt, minimum_seconds):
    return _check(directory, commit, run, attempt, minimum_seconds, timed=True)


def check_local(directory, commit, minimum_seconds):
    """Replay a local probe without a hosted run identity."""
    return _check(directory, commit, "", "", minimum_seconds, timed=True, local=True)


def check_history(directory, commit, run, attempt, minimum_seconds):
    """Audit pre-clock logs only. Their reported wall time cannot qualify a release."""
    return _check(directory, commit, run, attempt, minimum_seconds, timed=False)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for field in ("directory", "commit", "run", "attempt"):
        parser.add_argument(field)
    parser.add_argument("minimum_seconds", type=int)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--local", action="store_true", help="Replay a local probe with empty run and attempt")
    mode.add_argument("--history", action="store_true", help="Audit older unclocked logs, ineligible for promotion")
    args = parser.parse_args()
    audit = check_history if args.history else check
    try:
        if args.local:
            require(args.run == args.attempt == "", "Local probes require empty run and attempt")
            result = check_local(args.directory, args.commit, args.minimum_seconds)
        else:
            result = audit(args.directory, args.commit, args.run, args.attempt, args.minimum_seconds)
        print(json.dumps(result))
    except ValueError as error:
        parser.error(str(error))
