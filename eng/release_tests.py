#!/usr/bin/env python3
"""Reconcile Release Gate's independent MTP discovery with native TUnit reports."""

import argparse
from collections import Counter
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess

SUITES = {"SharpLink.UnitTests": "Unit Tests", "SharpLink.Generator.Tests": "Generator Tests",
          "SharpLink.LoadTest.Tests": "Load Test Tests", "SharpLink.StreamLoadTest.Tests": "Stream Load Test Tests",
          "SharpLink.IntegrationTests": "Integration Tests"}
PLATFORMS = {"Linux": ("ubuntu-latest", ("Ubuntu ", "Debian GNU/Linux ")),
             "Windows": ("windows-latest", ("Microsoft Windows ",)),
             "macOS": ("macos-latest", ("Darwin ", "macOS "))}
# TUnit lists these [Explicit] probes, but does not run them in an unfiltered
# process. They require dedicated drivers or process-wide GC isolation. They
# must still be discovered. A skipped result is never accepted, even for them.
EXPLICIT = {
    "SharpLink.UnitTests": {
        "Validation.AdmissionDiagnosticsValidationProbe.1.1.Run.1.1.0": "eng/validate-pending-lifecycle.py",
        "Validation.PendingLifecycleValidationProbe.1.1.Run.1.1.0": "eng/validate-pending-lifecycle.py",
        "Validation.CodecValidationProbe.1.1.DateTimeCrossZone.1.1.0": "eng/validate-codec-semantics.py",
        "Validation.CodecValidationProbe.1.1.DateTimeOffsetFragmentation.1.1.0": "eng/validate-codec-semantics.py",
        "Validation.DateTimeOffsetPerformanceValidationProbe.1.1.Run.1.1.0": "eng/validate-datetimeoffset-performance.py",
    },
    "SharpLink.IntegrationTests": {
        "RuntimeAssemblyIntegrationTests.1.1.CollectibleSnapshotPoolShouldReleaseBudgetWhileHostStaysAlive.1.1.0":
            "isolated snapshot budget probe",
        "RuntimeAssemblyIntegrationTests.1.1.GeneratedDtoSnapshotPoolsReturnToIdleAndReleaseTheirOwners.1.1.0":
            "isolated forced-GC probe",
    },
}
# RFC-512, CHANGE-MATRIX.md. Pin the reviewed method arguments independently
# of the surrounding suite. A missing journal cannot remove a row from the gate.
CHANGE_MATRIX = dict(total=2227, sha256="98e3c371e6149c9063ceda856a9b85f8418af953a06df393eb289819ae5ef450")
CHANGE_STEPS = {
    "AdmissionChangePreservesTheBusyUnaryAndStreamUntilPhysicalReturn": "busyPolicy decision history verified",
    "CompressionChangePreservesBothDirectionsOfAnAdmittedDuplexAttempt": "busyPolicy decision history verified",
    "CoordinatedPromotionAtPublicationBarrier": "localResult remoteResult directory released resources",
    "FinishRolloutAtPublicationBarrier": "current currentRetirement rolloutHandle released withdrawal",
    "GroupCreationKeepsOneOwnerAcrossPublication": "winner eventObserved nodeDisposed",
    "GroupDisposalJoinsTheSamePhysicalWithdrawal": "held disposeReturned withdrawal released nodeDisposed",
    "GroupReplacementChecksTheOriginalRevisionBeforeExchange": "original current released nodeDisposed",
    "GroupReplacementKeepsItsReceiptAndStreamUntilRelease": "original published held released withdrawal nodeDisposed",
    "GroupWithdrawalKeepsOneReceiptForPrimaryAndCandidate": "original held withdrawal released nodeDisposed",
    "ImplicitServiceWriteFollowsReplacementOnTheSameOwner": "writerA writerB releasedA releasedB ownership",
    "InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection": "attempts initialOpposite settled cleanup",
    "ModuleChangesPreserveTheWithdrawnProxyCall": "withdrawn held attempt resumeProxy cleanup",
    "ModuleDisposalReturnsOnlyItsOwnReference": "retained writerA settled",
    "ModuleImportKeepsIndependentOwnersAcrossPublication": "dependency releasedDependency settled",
    "PeerPreferenceChecksStopCancellationAndRevisionBeforeSending": "eventResult writerA",
    "PeerPreferenceDistinguishesAnInFlightControlFromLocalAcknowledgement": "preferenceRequest preferenceReply resumeWire writerA",
    "PeerPreferenceKeepsTheAcknowledgedResultAndExistingDownload": "preferenceRequest preferenceReply eventResult writerA",
    "PolicyChangeChecksPreexistingWritersAndImmediateRetirement": "policy settled",
    "RolloutPolicyAtPublicationBarrier": "current currentRetirement rolloutHandle released withdrawal",
    "RolloutPolicyControlsDefaultAdmissionAtPublication": "policy selection health released",
    "SingleServiceChangeKeepsTheCommittedReceipt": "published held released finalWithdrawal",
    "SingleServiceChangeRechecksBeforeCommit": "original currentRetirement released",
    "SingleServiceCreationKeepsOneOwner": "interruptionObserved winner",
    "SingleServiceDisposalJoinsOneWithdrawal": "disposeRequested disposeReturned withdrawal released",
    "StageServiceAtPublicationBarrier": "atBarrier original current currentRetirement released",
    "SynchronousPolicyUpdatesRecheckInsideTheGateAndDeliverTheWinningReceipt": "policy settled",
    "TargetCreationKeepsTheNameAndItsOriginalHandle": "copy lookup",
    "TargetDisposalJoinsOneWithdrawalAcrossThePublicationGate": "joining disposed released resolverExits",
    "TargetPoolChangeRetainsTheSubmittedStreamAndCancelledHandshakeUntilBothExit": "oldPool published held streamExited released",
    "TargetPublicationRetainsItsReceiptAndPendingResolver": "eventResult published held released resolverExits",
    "TargetWritersDiscardSupersededSnapshotsBeforePublication": "preparation",
    "TargetWritersWithoutAConditionObserveTheLastCommittedSnapshot": "writerA writerB released secondReleased",
}
INVENTORY = Path(__file__).with_name("release-tests.json")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "Duplicate JSON key")
    return result


def read(path):
    require(path.is_file() and not path.is_symlink(), f"Missing regular file {path}")
    return json.loads(path.read_bytes(), object_pairs_hook=unique)


def discover(directory):
    # A stale sidecar must never stand in for a test process that failed to run.
    directory.mkdir(parents=True, exist_ok=False)
    for suite in SUITES:
        dll = Path("test") / suite / "bin/Release/net10.0" / f"{suite}.dll"
        with (directory / f"{suite}.json").open("xb") as output:
            subprocess.run(["dotnet", str(dll), "--list-tests", "json"], stdout=output, check=True)


def discovered(path, suite):
    listing = read(path)
    require(listing["schemaVersion"] == 1 and listing["tests"], f"Invalid discovery for {suite}")
    cases = {}
    for row in listing["tests"]:
        uid = row["uid"]
        require(row["type"]["assemblyFullName"].split(",")[0] == suite and uid.startswith(suite + ".")
                and uid not in cases and row["displayName"], f"Wrong or duplicate discovery {uid}")
        cases[uid] = row["displayName"]
    return cases


def fingerprint(cases):
    # UIDs carry the full method signature and row index. Also pin the display
    # name to catch changing an argument without changing the number of rows.
    data = json.dumps(cases, sort_keys=True, separators=(",", ":")).encode()
    return dict(total=len(cases), sha256=hashlib.sha256(data).hexdigest())


def summary(observed, count, name):
    expected = dict(total=count, passed=count, failed=0, skipped=0, cancelled=0, timedOut=0, flaky=0)
    require(count > 0 and observed == expected and all(type(n) is int for n in observed.values()),
            f"{name} requires {count} passes, got {observed}")


def check_cases(report, expected):
    suite = report["assemblyName"]
    spans = {}
    sessions = set()
    bodies = Counter()
    for span in report["spans"]:
        if span["source"] != "TUnit":
            continue
        if span["spanType"] in ("test body", "test case"):
            require(span["status"] in ("Unset", "Ok") and span["durationMs"] > 0,
                    f"Invalid execution span in {suite}")
        if span["spanType"] == "test body":
            bodies[span["traceId"], span["parentSpanId"]] += 1
        if span["spanType"] == "test case":
            key = span["traceId"], span["spanId"]
            require(key not in spans, f"Duplicate test span in {suite}")
            spans[key] = unique([(tag["key"], tag["value"]) for tag in span["tags"]])
    remaining = expected.copy()
    for group in report["groups"]:
        name = group["namespace"] + "." + group["className"]
        for test in group["tests"]:
            uid = test["id"]
            require(uid in remaining and remaining.pop(uid) == test["displayName"],
                    f"Unexpected, duplicate or mismatched test {uid}")
            require(test["status"] == "passed" and not test.get("exception"),
                    f"{uid} was {test['status']}")
            key = test["traceId"], test["spanId"]
            require(key in spans and bodies.pop(key, 0) == 1, f"Missing unique execution for {uid}")
            tags = spans.pop(key)
            require(tags["tunit.test.node_uid"] == uid and tags["test.case.result.status"] == "pass"
                    and tags["tunit.assembly.name"] == suite and tags["tunit.test.class"] == name
                    and tags["tunit.test.method"] == test["methodName"] and test["className"] == group["className"],
                    f"Inconsistent TUnit trace for {uid}")
            sessions.add(tags["tunit.session.id"])
        summary(group["summary"], len(group["tests"]), name)
    require(not remaining and not bodies and not spans and len(sessions) == 1 and all(sessions),
            f"Missing tests or inconsistent traces in {suite}: {list(remaining)[:5]}")
    summary(report["summary"], len(expected), suite)


# These cases always keep one retirement alive across the two cancelled
# observers. A target publication can observe a held resolver after cancelling
# its observers. Only require ordering guaranteed by the corresponding test.
DRAIN_METHODS = {
    "SingleServiceChangeKeepsTheCommittedReceipt": ("published", 1),
    "SingleServiceDisposalJoinsOneWithdrawal": ("withdrawal", 1),
    "GroupReplacementKeepsItsReceiptAndStreamUntilRelease": ("published", None),
    "GroupWithdrawalKeepsOneReceiptForPrimaryAndCandidate": ("withdrawal", 2),
    "GroupDisposalJoinsTheSamePhysicalWithdrawal": ("withdrawal", 2),
    "TargetPublicationRetainsItsReceiptAndPendingResolver": ("published", 0),
    "TargetPoolChangeRetainsTheSubmittedStreamAndCancelledHandshakeUntilBothExit": ("published", 0),
    "TargetDisposalJoinsOneWithdrawalAcrossThePublicationGate": ("withdrawal", 0),
    "TargetWritersWithoutAConditionObserveTheLastCommittedSnapshot": ("writerA", 0),
}


def check_change_drains(test, events, steps):
    uid = test["id"]
    method = test["methodName"]
    total = steps.count("observersStarting")
    if method in DRAIN_METHODS:
        label, count = DRAIN_METHODS[method]
        require(total == 1 and all(steps.count(key) == 1 for key in ("held", "released", label))
                and max(steps.index("held"), steps.index("observersStarting")) < steps.index("released"),
                f"Missing or reversed retirement observations for {uid}")
        released = events[steps.index("released")]["Data"]
        require(isinstance(released, dict) and released.get("ReferencesReleased") is True
                and released.get("RemainingCalls") == released.get("RemainingStreams") == 0
                and released.get("Status") == "RanToCompletion", f"Missing final release for {uid}")
        receipt = events[steps.index(label)]["Data"]
        require(isinstance(receipt, dict) and "OperationId" in receipt and "AffectedContracts" in receipt
                and (len(receipt["AffectedContracts"]) in (1, 2) if count is None
                     else len(receipt["AffectedContracts"]) == count), f"Missing {label} receipt for {uid}")
        if label != "withdrawal":
            # The group fixture creates a group before starting its second write.
            results = [e["Data"] for e in events if e["Step"] in ("tryResult", "directResult")]
            require(results and isinstance(results[-1], dict)
                    and results[-1].get("OperationId") == receipt["OperationId"] and "AffectedContracts" in results[-1],
                    f"Returned operation differs from {label} for {uid}")
        if method == "SingleServiceChangeKeepsTheCommittedReceipt":
            require(steps.count("writerA") == 1 and steps.count("observersCanceled") == 1
                    and steps.index("held") < steps.index("observersStarting") < steps.index("observersCanceled")
                    < steps.index("released"), f"Inconsistent service retirement for {uid}")
            writer = events[steps.index("writerA")]["Data"]
            require(isinstance(writer, dict) and writer.get("OperationId") == receipt["OperationId"]
                    and "AffectedContracts" in writer, f"Wrong service receipt for {uid}")
    elif method in ("FinishRolloutAtPublicationBarrier",
                    "InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection",
                    "CoordinatedPromotionAtPublicationBarrier"):
        obligation = {"FinishRolloutAtPublicationBarrier": "writerA",
                      "InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection": "released",
                      "CoordinatedPromotionAtPublicationBarrier": "generationReleased"}[method]
        require(total == steps.count(obligation), f"Missing observer pair for {uid}")

    markers = [(e["Step"], e["Data"]) for e in events
               if e["Step"] in ("observersStarting", "waitCancelled", "drainCancelled")]
    require([s for s, _ in markers] == ["observersStarting", "waitCancelled", "drainCancelled"] * total,
            f"Missing or reordered observer results for {uid}")
    for i in range(0, len(markers), 3):
        held, wait, drain = [data for _, data in markers[i:i+3]]
        require(isinstance(held, dict) and held.get("ReferencesReleased") is False
                and isinstance(wait, dict) and wait.get("IsCanceled") is True and wait.get("GraceCompleted") is False
                and isinstance(drain, dict) and drain.get("IsCanceled") is True
                and drain.get("ReferencesReleased") is False, f"Observer cancellation disturbed retirement for {uid}")


def change_journal(test, required):
    uid = test["id"]
    prefix = "RPC_CHANGE_V1 "
    require(type(test.get("output")) is str, f"Missing output for {uid}")
    lines = [s for s in test["output"].splitlines() if prefix in s]
    require(len(lines) == 1 and lines[0].startswith(prefix), f"Missing or duplicate change journal for {uid}")

    def invalid_number(number):
        raise ValueError(f"Invalid number {number} in change journal for {uid}")

    events = json.loads(lines[0][len(prefix):], object_pairs_hook=unique, parse_constant=invalid_number)
    require(type(events) is list and events, f"Empty change journal for {uid}")
    steps = []
    receipts = {}
    for i, event in enumerate(events, start=1):
        require(isinstance(event, dict) and set(event) == {"Order", "Step", "Data"}
                and type(event["Order"]) is int and event["Order"] == i
                and isinstance(event["Step"], str) and event["Step"].strip(), f"Invalid observation {i} for {uid}")
        step, data = event["Step"], event["Data"]
        steps.append(step)
        if step == "case":
            require(data == dict(TestId=uid, DisplayName=test["displayName"]), f"Misattributed change journal for {uid}")
        elif step in ("before", "after"):
            require(isinstance(data, dict) and data, f"Missing {step} snapshot for {uid}")
        elif step == "interrupt":
            require(isinstance(data, (str, dict)) and data, f"Missing interruption for {uid}")
        if step == "expectedError":
            require(isinstance(data, dict) and isinstance(data.get("Type"), str) and data["Type"]
                    and type(data.get("Cancelled")) is bool and "Code" in data, f"Missing rejection for {uid}")
        if not isinstance(data, dict):
            continue
        if "AffectedContracts" in data or ("Retirement" in data and "RevisionStamp" in data):
            operation = data.get("OperationId")
            require(change_id(operation) and type(data.get("AffectedContracts")) is list
                    and all(type(c) is int for c in data["AffectedContracts"]), f"Invalid receipt for {uid}")
            require("RevisionStamp" in data and "Retirement" in data, f"Incomplete receipt for {uid}")
            identity = data["RevisionStamp"], data["AffectedContracts"]
            require(receipts.setdefault(operation, identity) == identity, f"Inconsistent operation for {uid}")
            require(isinstance(data["RevisionStamp"], dict)
                    and set(data["RevisionStamp"]) == {"PublisherEpoch", "RegistrationId", "Revision"}
                    and isinstance(data["Retirement"], dict)
                    and set(data["Retirement"]) == {"RemainingCalls", "RemainingStreams", "ReferencesReleased", "Status"},
                    f"Incomplete receipt for {uid}")
        stamp = data.get("RevisionStamp", data)
        if isinstance(stamp, dict) and "PublisherEpoch" in stamp and "RegistrationId" in stamp:
            require(change_id(stamp["PublisherEpoch"]) and change_id(stamp["RegistrationId"])
                    and type(stamp.get("Revision")) is int and stamp["Revision"] >= 0, f"Invalid revision for {uid}")
        drain = data.get("Retirement", data)
        if isinstance(drain, dict) and "ReferencesReleased" in drain and "Status" in drain:
            require(type(drain["ReferencesReleased"]) is bool and isinstance(drain["Status"], str) and drain["Status"]
                    and all(type(drain.get(k)) is int and drain[k] >= 0 for k in ("RemainingCalls", "RemainingStreams")),
                    f"Invalid retirement for {uid}")
    require(steps[0] == "case" and steps[-1] == "after"
            and all(steps.count(s) == 1 for s in ("case", "before", "interrupt", "after"))
            and steps.index("before") < steps.index("interrupt") and set(required.split()) <= set(steps),
            f"Missing or out-of-order change observations for {uid}")
    check_change_drains(test, events, steps)
    for index, step in enumerate(steps):
        if step == "observersStarting":
            observers = []
            for item in events[index + 1:]:
                if item["Step"] == "observersStarting":
                    break
                if item["Step"] == "expectedError":
                    observers.append(item["Data"]["Cancelled"])
                    if len(observers) == 2:
                        break
            require(observers == [True, True], f"Missing observer cancellation for {uid}")
    if test["methodName"].startswith("PeerPreference"):
        writer = [e["Data"] for e in events if e["Step"] == "writerA"]
        revisions = [e["Data"] for e in events if e["Step"] == "writerARevision"]
        # TaskStatus.RanToCompletion is 5. A remote acknowledgement can
        # arrive even if the local control task was already cancelled.
        require(len(writer) == 1 and writer[0]["Status"] in (5, 6, 7)
                and len(revisions) == int(writer[0]["Status"] == 5)
                and all(type(r["revision"]) is int and r["revision"] > 0 for r in revisions),
                f"Missing or unexpected preference result for {uid}")


def change_id(value):
    return isinstance(value, str) and re.fullmatch("[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", value) \
        and value != "00000000-0000-0000-0000-000000000000"


def check_change_matrix(report):
    rows = {}
    for group in report["groups"]:
        for test in group["tests"]:
            method = test["methodName"]
            if method in CHANGE_STEPS:
                uid = test["id"]
                require(uid not in rows and f".{method}(" in uid, f"Duplicate or inconsistent change test {uid}")
                change_journal(test, CHANGE_STEPS[method])
                rows[uid] = test["displayName"]
    require(fingerprint(rows) == CHANGE_MATRIX, "Incomplete or mismatched RFC-512 change matrix")


def receipt(directory, platform, commit, run, attempt, generations):
    reviewed = read(INVENTORY)
    require(set(reviewed) == set(SUITES), "Incomplete suite inventory")
    listings = {p.name for p in directory.glob("*.json")
                if p.name != "receipt.json" and not p.name.endswith(".tunit-report.json")}
    require(listings == {s + ".json" for s in SUITES}, f"Wrong discovery files for {platform}")
    files = list(directory.rglob("*.tunit-report.json"))
    require(len(files) == len(SUITES), f"Expected one TUnit report per suite for {platform}")
    results = {}
    for path in files:
        report = read(path)
        suite = report["assemblyName"]
        require(suite in SUITES and suite not in results, f"Unexpected or duplicate suite {suite}")
        generation = report["publicationGeneration"]
        require(re.fullmatch("[0-9a-f]{32}", generation) and generation not in generations,
                f"Missing or reused publication for {suite}")
        generations.add(generation)
        require(report["schemaVersion"] == 1 and report["commitSha"] == commit
                and report["operatingSystem"].startswith(PLATFORMS[platform][1])
                and report["runtimeVersion"].startswith(".NET 10.0.") and "-net10.0." in path.name,
                f"Wrong commit, target or schema for {suite}")
        cases = discovered(directory / f"{suite}.json", suite)
        observed = fingerprint(cases)
        require(reviewed[suite] == observed, f"Review {suite} discovery changes: {observed}")
        explicit = {f"{suite}.{key}": reason for key, reason in EXPLICIT.get(suite, {}).items()}
        for uid in explicit:
            require(uid in cases, f"Missing explicit probe {uid}")
            del cases[uid]
        check_cases(report, cases)
        if suite == "SharpLink.IntegrationTests":
            check_change_matrix(report)
        starts = [s["startTimeMs"] for s in report["spans"] if s["source"] == "TUnit" and s["spanType"] == "test body"]
        results[suite] = dict(**observed, publication=generation, summary=report["summary"],
                              firstMs=min(starts), lastMs=max(starts), explicitNotRun=explicit,
                              discoverySha256=hashlib.sha256((directory / f"{suite}.json").read_bytes()).hexdigest(),
                              reportSha256=hashlib.sha256(path.read_bytes()).hexdigest())
    return dict(run=str(run), attempt=str(attempt), commit=commit, platform=platform, framework="net10.0", suites=results)


def replay(root, commit, run, attempt, jobs):
    generations = set()
    for platform, (axis, _) in PLATFORMS.items():
        selected = [j for j in jobs if j["name"] == f"matrix-build-test ({axis})"]
        require(len(selected) == 1 and selected[0]["conclusion"] == "success", f"Missing test job on {platform}")
        job = selected[0]
        for step in SUITES.values():
            conclusions = [s["conclusion"] for s in job["steps"] if s["name"] == step]
            require(conclusions == ["success"], f"Missing or unsuccessful {step} on {platform}")
        directory = root / platform
        observed = receipt(directory, platform, commit, run, attempt, generations)
        require(observed == read(directory / "receipt.json"), f"Mismatched TUnit receipt for {platform}")
        # A copied successful report for an older job on the same commit is stale.
        start, end = [datetime.fromisoformat(job[key].replace("Z", "+00:00")).timestamp() * 1000
                      for key in ("started_at", "completed_at")]
        for suite, row in observed["suites"].items():
            require(start <= row["firstMs"] <= row["lastMs"] < end + 1000,
                    f"Stale {suite} execution on {platform}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("discover", "check"))
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    directory = args.directory
    if args.command == "discover":
        discover(directory)
        data = {s: fingerprint(discovered(directory / f"{s}.json", s)) for s in SUITES}
    else:
        env = os.environ
        data = receipt(directory, env["RUNNER_OS"], env["GITHUB_SHA"], env["GITHUB_RUN_ID"],
                       env["GITHUB_RUN_ATTEMPT"], set())
        path = directory / "receipt.json"
        if path.exists():
            require(read(path) == data, "TUnit receipt differs from the original")
        else:
            with path.open("x", encoding="utf-8") as stream:
                json.dump(data, stream, indent=2)
    print(json.dumps(data, indent=2))


if __name__ == "__main__":
    main()
