#!/usr/bin/env python3
"""Select explicitly listed feature profiles; collect smoke receipts, not a release verdict."""

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys
from uuid import UUID

build_dir = runpy.run_path(str(Path(__file__).with_name("build_layout.py")))["build_dir"]
ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "eng/perf/feature-profiles.json"
BENCHMARK = build_dir(ROOT, "test/SharpLink.Benchmarks") / "SharpLink.Benchmarks.dll"
FAMILY_IDS = {f"F{i:02}" for i in range(1, 11)}
EXPECTED_SHAPE = "prepared-generated-unary-int32-int32-to-int32"
EXPECTED_TRANSPORT = "tcp-loopback-same-process"
DIRECTIONAL = {"tcp-output-stream-credit512": ("generated-output-fixed4", [0]),
               "tcp-duplex-stream-credit512": ("generated-duplex-fixed4", [1, 0]),
               "tcp-oneway-stream-credit512": ("generated-oneway-input-fixed4", [1])}
NAMED_CONTROLS = {"tcp-named-stream-credit512-deadline", "tcp-named-stream-credit512-cancel"}
COMBINED = "idempotent-retry-deadline-typed-meter"
RETRY_OUTCOMES = (COMBINED, COMBINED + "-recovered", COMBINED + "-exhausted")
MATCHED_UNARY = {"idempotent-off": [], "idempotent-deadline": ["F05"],
                 **{case: ["F05", "F09", "F10"] for case in RETRY_OUTCOMES}}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def directional_plan(entry, name):
    shape, directions = DIRECTIONAL[name]
    up, down = int(1 in directions), int(0 in directions)
    sizes = [(128 * up, 128 * down)]
    if up:
        sizes.append((1024, 128 * down))
    if down:
        sizes.append((128 * up, 1024))
    windows = []
    for order in (sizes, reversed(sizes)):
        windows.extend([["control", 0, 0, 0], ["fixed-flow", 0, 0, 16]])
        windows.extend(["steady-item", u, d, 16] for u, d in order)
    entry.update(state="planned", adapter="named-credit512", transport="tcp-loopback-two-process",
                 shape=shape, runtime="net10.0-jit", performanceProfile="Balanced", concurrency=1,
                 rawReport=f"{name}/raw.json", windows=windows,
                 witness=dict(creditBytes=512, itemBytes=4, clientWaiters=up, serverWaiters=down,
                              directions=directions, completedItemsPerDirection=256,
                              simultaneousSameRequest=directions == [1, 0],
                              localReturnBeforeHandlerCompletion=directions == [1],
                              sameSession=True, separateWindow=True))


def plan_typed(entry):
    name = entry["featureProfile"]
    bits = name.removeprefix("tcp-typed-success-")
    token = name in ("tcp-typed-cancellable-success", "tcp-typed-cancel")
    timeout = name == "tcp-typed-timeout"
    require(token or timeout or (bits != name and bits in ("000", "110", "001", "111", "101", "011")),
            "unknown typed profile")
    client, server, deadline = (True, True, timeout) if token or timeout else tuple(bit == "1" for bit in bits)
    require(entry["families"] == (["F05"] if token or deadline else []) + (["F09"] if client or server else []),
            "unexpected Typed profile families")
    if entry["mode"] != "allocation":
        entry.update(state="not-run", reason="Split Typed profiles are allocation-only.")
        return
    outcome = "DeadlineExceeded" if timeout else "caller-cancel" if name == "tcp-typed-cancel" else "success"
    counts = [512, 0, 128, 512, 0, 512, 128] if outcome == "success" else [1, 0, 1, 0, 1]
    windows = [["warmup" if i == 0 else "control" if not n else outcome, n] for i, n in enumerate(counts)]
    entry.update(state="planned", adapter="typed-allocation", transport="tcp-loopback-two-process",
                 runtime="net10.0-jit", performanceProfile="Balanced", concurrency=1,
                 shape="TypedAsync(int,CancellationToken)" if token else "TypedAsync(int)",
                 clientTyped=client, serverTyped=server, deadlineMs=1000 if timeout else 5000 if deadline else 0,
                 callerToken=token, outcome=outcome, windows=windows + [["injected-tail", 0]],
                 rawReport=f"{name}/raw.json")


def make_plan(args):
    contents = MANIFEST.read_bytes()
    manifest = json.loads(contents)
    require(manifest["schemaVersion"] == 1, "unsupported feature manifest schema")
    require(set(manifest["configurationFamilies"]) == FAMILY_IDS, "expected F01 through F10")
    selected = args.feature_profile
    require(len(set(selected)) == len(selected), "duplicate feature profile")
    entries = []
    for name in selected:
        require(re.fullmatch(r"[a-z0-9][a-z0-9-]*", name) is not None, "invalid feature profile ID")
        require(name in manifest["profiles"], f"unknown feature profile: {name}")
        config = manifest["profiles"][name]
        families = config["families"]
        require(len(set(families)) == len(families) and set(families) <= FAMILY_IDS, f"invalid families: {name}")
        entry = {"featureProfile": name, "families": families, "mode": args.mode}
        if name in ("tcp-ack-plain", "tcp-input-stream-credit512") and args.mode != "allocation":
            entry.update(state="not-run", reason="ACK and single input are allocation-only.")
        elif name in DIRECTIONAL:
            require(config["adapter"] == "named-credit512" and families == ["F02"], "wrong directional profile")
            if args.mode == "allocation":
                directional_plan(entry, name)
            else:
                entry.update(state="not-run", reason="Directional flow cells are allocation-only.")
        elif "adapter" not in config:
            require(bool(config["reason"]), f"unavailable profile needs a reason: {name}")
            entry.update(state="not-run", reason=config["reason"])
        elif config["adapter"] == "typed-allocation":
            plan_typed(entry)
        elif config["adapter"] == "oneway":
            require(name in ("tcp-oneway-plain", "tcp-ack-plain"), "wrong delivery profile")
            ack = name == "tcp-ack-plain"
            entry.update(state="planned", adapter="oneway", transport="tcp-loopback-two-process",
                         shape="generated-ack-int32-int32" if ack else "generated-oneway-int32-int32",
                         runtime="net10.0-jit",
                         performanceProfile="Balanced", clientIssuers=1, rawReport=f"{name}/raw.json")
            if args.mode == "allocation":
                entry.update(windows=[["warmup", 512], ["control", 0], ["rpc", 128], ["rpc", 512],
                                      ["control", 0], ["rpc", 512], ["rpc", 128]])
            else:
                entry.update(windows=[["warmup", 4096], ["rpc", 32768]],
                             cpuTicksPerSecond=10_000_000, cpuBoundary="through-local-drain",
                             rateBoundary={"client": "local-acceptance", "server": "last-business-completion"})
        elif config["adapter"] == "named-credit512":
            controlled = name in NAMED_CONTROLS
            require(controlled or name in ("tcp-named-stream-credit512", "tcp-input-stream-credit512"), "wrong input profile")
            if controlled:
                require(families == ["F02", "F05"], "wrong named control families")
            cancel = name.endswith("-cancel")
            if controlled and args.mode == "performance":
                entry["controlWitness"] = dict(outcome="caller-cancelled" if cancel else "DeadlineExceeded",
                                               entered=True, pendingClientWaiters=2, deadlineMs=0 if cancel else 2000,
                                               callerToken=cancel, callerTokenMatched=cancel, physicalDrained=True,
                                               sameSessionReused=True, serverCancellation=True, separateWindow=True,
                                               measuredCallsWithControl=128)
            single = name == "tcp-input-stream-credit512"
            entry.update(state="planned", adapter=config["adapter"], transport="tcp-loopback-two-process",
                         shape="generated-single-input-fixed4" if single else "generated-dual-named-input-fixed4",
                         runtime="net10.0-jit",
                         performanceProfile="Balanced", concurrency=1, rawReport=f"{name}/raw.json",
                         witness={"creditBytes": 512, "itemBytes": 4, "directionCount": 1 if single else 2,
                                  "kind": "held-reader-one-client-credit-waiter" if single else
                                          "held-readers-two-client-credit-waiters", "separateWindow": True})
            if controlled and args.mode == "allocation":
                entry.update(denominator="terminal",
                             controlWitness=dict(terminalMetric="blocked-to-drain-terminal",
                                                 deadlineMs=0 if cancel else 2000, callerToken=cancel,
                                                 sameSessionReused=True, measuredTerminals=6),
                             windows=["cold", "warmup"] + 2 * ["control", "terminal", "terminal", "terminal", "control"])
                entries.append(entry)
                continue
            entry["windows"] = [list(row) for row in (
                (("control", 0, 0), ("fixed-flow", 0, 16), ("steady-item", 128, 16), ("steady-item", 1024, 16),
                 ("control", 0, 0), ("fixed-flow", 0, 16), ("steady-item", 1024, 16), ("steady-item", 128, 16))
                if args.mode == "allocation" else (("timed-stream", 1024, 128),))]
        elif config["adapter"] == "unary-split":
            case = name.removeprefix("tcp-unary-").removesuffix("-split")
            require(case in ("idempotent-off", COMBINED + "-recovered") and name == f"tcp-unary-{case}-split" and
                    families == MATCHED_UNARY[case], "wrong split Unary profile")
            if args.mode != "performance":
                entry.update(state="not-run", reason="Split Unary profiles collect timing only.")
            else:
                recovered = case == COMBINED + "-recovered"
                entry.update(state="planned", adapter=config["adapter"], case=case,
                             transport="tcp-loopback-two-process", shape="prepared-generated-unary-int32-to-int32",
                             runtime="net10.0-jit", performanceProfile="Balanced", concurrency=1,
                             accounting="client-server-separate-processes", rawReport=f"{name}/raw.json",
                             operations=1024, warmupOperations=512,
                             witness=dict(method="RetryAsync(int)", attemptsPerKey=2 if recovered else 1,
                                          typedSides=["client", "server"] if recovered else [],
                                          positiveDeadline=recovered, meter=recovered))
        elif config["adapter"] == "admission-retry":
            prefix = "tcp-unary-admission-retry-deadline-"
            require(name in (prefix + "first", prefix + "recovered") and families == ["F05", "F06"],
                    "wrong admission and retry profile")
            entry.update(state="planned", adapter=config["adapter"], transport=EXPECTED_TRANSPORT,
                         shape="prepared-unary-int32-admission-retry-deadline", runtime="net10.0-jit",
                         performanceProfile="Balanced", concurrency=2, accounting="client-server-process-total",
                         rawReport=f"{name}/raw.json", latencyKind="queued-follower",
                         witness=dict(budgetTicks=150_000_000, shortBudgetTicks=10_000_000,
                                      recovered=name.endswith("-recovered"), maxAttempts=2),
                         windows=([[kind, n] for n in (16, 64, 16, 64) for kind in ("harness", "rpc")]
                                  if args.mode == "allocation" else [["rpc", 128]]))
        elif config["adapter"] == "call-lifetime":
            require(name == "tcp-unary-call-di-async-dispose" and families == ["F08"], "wrong Call DI profile")
            if args.mode == "performance":
                entry.update(state="planned", adapter=config["adapter"], shape=EXPECTED_SHAPE,
                             transport=EXPECTED_TRANSPORT, runtime="net10.0-jit", performanceProfile="Balanced",
                             concurrency=1, accounting="client-server-process-total", operations=512, warmupOperations=64,
                             rawReport=f"{name}/raw.json", latencyKind="rpc-caller", cpuBoundary="logical-completion",
                             witness={"serviceHeld": True, "scopeHeld": True})
            else:
                entry.update(state="planned", adapter=config["adapter"], shape=EXPECTED_SHAPE,
                             transport=EXPECTED_TRANSPORT, runtime="net10.0-jit", performanceProfile="Balanced",
                             concurrency=1, accounting="client-server-process-total", warmupPerArm=64,
                             rawReport=f"{name}/raw.json", hostBoundary="registered-call-awaiting-lease-without-transport-or-dispatch",
                             witness={"serviceHeld": True, "scopeHeld": True},
                             windows=[["empty", 0], ["host", 64], ["tcp", 64], ["host", 256], ["tcp", 256],
                                      ["empty", 0], ["tcp", 256], ["host", 256], ["tcp", 64], ["host", 64]])
        elif config["adapter"] == "admission-compression":
            case = config["case"]
            full = case == "admission-queue-full"
            metadata = case in ("metadata-zstd-below-threshold", "metadata-zstd-compressed")
            if metadata:
                require(families == ["F07", "F09"], "wrong metadata/compression families")
            require((full or metadata or case in ("admission-immediate", "admission-queued",
                                                 "zstd-below-threshold", "zstd-compressed")) and
                    name == f"tcp-unary-{case}", f"unknown admission/compression feature: {name}")
            admission = case.startswith("admission-")
            queued = full or case == "admission-queued"
            if full:
                require(families == ["F06"], "wrong full admission queue family")
                if args.mode != "allocation":
                    entry.update(state="not-run", reason="Admission queue-full evidence is allocation-only.")
                    entries.append(entry)
                    continue
            compressed = case in ("zstd-compressed", "metadata-zstd-compressed")
            entry.update(state="planned", adapter=config["adapter"], case=case,
                         transport=EXPECTED_TRANSPORT,
                         shape="prepared-unary-int32-admission" if admission else "prepared-unary-bytes8192-zstd-request",
                         runtime="net10.0-jit", performanceProfile="Balanced", concurrency=3 if full else 2 if queued else 1,
                         latencyKind="not-timed" if full else "queued-follower" if queued else "rpc-caller",
                         accounting="client-server-process-total", rawReport=f"{name}/raw.json",
                         witness={"admissionPermits": int(admission), "queuedFollowers": int(queued),
                                  "nativeWaiters": int(queued), "zstdProvider": None if admission else "zstd-rfc8878-w23-checksum/v1",
                                  "payloadBytes": 0 if admission else 8192,
                                  "requestThreshold": 0 if admission else 256 if compressed else 16384,
                                  "requestCompressed": int(compressed)})
            if metadata:
                entry.update(shape="prepared-unary-bytes8192-metadata-zstd-request")
                entry["witness"].update(metadataActivation="empty-A-A-B-B-empty", metadataPattern="A-A-B-B")
            if full:
                entry["witness"].update(pendingCalls=2, wireCode=9, wireDetail=4, wireMessage=(
                    "Server admission rejected the call (admission_queue; queue/queue_count)."))
                entry["windows"] = [[kind, count] for count in (16, 64, 64, 16) for kind in ("harness", "rpc")]
                entries.append(entry)
                continue
            sizes = (16, 64) if queued else (64, 256)
            entry["windows"] = ([[kind, count] for _ in range(2) for count in sizes for kind in ("harness", "rpc")]
                                if args.mode == "allocation" else [["rpc", 128 if queued else 512]])
        elif config["adapter"] == "unary-controls":
            case = config["case"]
            matched = case in MATCHED_UNARY
            expected = f"tcp-unary-{case}"
            if "activity" in config:
                decision = config["activity"]
                require(case == COMBINED + "-recovered" and decision in ("none", "propagation", "all-data"),
                        "unsupported Activity policy")
                entry["activity"] = decision
                expected += f"-activity-{decision}"
            require((matched or case in ("typed", "typed-deadline", "retry-first", "retry-once")) and
                    name == expected, f"unknown Unary feature case: {name}")
            if matched:
                require(families == MATCHED_UNARY[case], "wrong matched Unary families")
                if case == COMBINED + "-exhausted" and args.mode != "allocation":
                    entry.update(state="not-run", reason="Exhaustion has no successful latency samples.")
                    entries.append(entry)
                    continue
            combined = case in RETRY_OUTCOMES
            retry = combined or case.startswith("retry-")
            typed = combined or case in ("typed", "typed-deadline")
            entry.update(state="planned", adapter=config["adapter"], case=case,
                         transport=EXPECTED_TRANSPORT, shape="prepared-generated-unary-int32-to-int32",
                         runtime="net10.0-jit", performanceProfile="Balanced", concurrency=1,
                         accounting="client-server-process-total", rawReport=f"{name}/raw.json",
                         witness={"typedSides": ["client", "server"] if typed else [],
                                  "positiveDeadline": combined or case in ("typed-deadline", "idempotent-deadline"),
                                  "canaryAttempts": 2 if retry else 1,
                                  "canaryUnavailable": 1 if retry else 0})
            if matched:
                entry["witness"].update(method="RetryAsync(int)", meter=combined,
                                        heldHandlerResult="DeadlineExceeded" if case == "idempotent-deadline" else None)
            entry["windows"] = ([[kind, count] for _ in range(2) for count in (128, 512)
                                 for kind in ("harness", "rpc")] if args.mode == "allocation" else [["rpc", 1024]])
        else:
            require(config["adapter"] == "prepared-unary" and config["meter"] in ("on", "off"), f"unsupported adapter: {name}")
            transport = config.get("transport", "tcp")
            case = "meter" if config["meter"] == "on" else "plain"
            require(transport in ("tcp", "sharedmemory", "namedpipe", "uds") and name == f"{transport}-unary-{case}",
                    "wrong prepared transport or Meter profile")
            if transport != "tcp":
                require(families == (["F03", "F10"] if case == "meter" else ["F03"]), "wrong IPC families")
                if args.mode != "allocation" or (transport == "uds" and sys.platform not in ("linux", "darwin")):
                    entry.update(state="not-run", reason="Local IPC is allocation-only; UDS requires Linux or macOS.")
                    entries.append(entry)
                    continue
                entry["localTransport"] = transport
            entry.update(state="planned", adapter=config["adapter"], meter=config["meter"],
                         transport=EXPECTED_TRANSPORT if transport == "tcp" else f"{transport}-same-process",
                         shape=EXPECTED_SHAPE, runtime="net10.0-jit",
                         performanceProfile="Balanced", concurrency=1,
                         rawReport=f"{name}/raw.json",
                         witness={"meter": "SharpLink", "instrument": "sharplink.calls.duration",
                                  "sides": ["client", "server"], "status": "Ok",
                                  "expectedPerSide": "completed RPCs" if config["meter"] == "on" else "0"})
            if args.mode == "allocation":
                entry.update(operationsPerWindow=[128, 512], repetitionsPerWindow=2)
            else:
                entry.update(operations=4096,
                             ticksPerSecond={"elapsedTicks": "raw.frequency", "latencyTicks": "raw.frequency",
                                             "cpuTicks": 10_000_000})
        entries.append(entry)
    return {"schemaVersion": 1, "manifestSchemaVersion": manifest["schemaVersion"],
            "manifestSha256": hashlib.sha256(contents).hexdigest(),
            "configurationFamilies": manifest["configurationFamilies"],
            "mode": args.mode, "qualification": "smoke-only", "profiles": entries}


def validate_meter(receipt, count):
    require(receipt["unexpected"] == 0 and receipt["attempts"] == count, "unexpected Meter events")
    for side in ("client", "server"):
        require(all(receipt[side][tag] == count for tag in
                    ("started", "completed", "activeAdded", "activeRemoved", "duration")),
                f"{side} Meter events did not match {count} calls")


def validate_typed(entry, report, *, fresh=False):
    def natural(value):
        return type(value) is int and value >= 0

    version = report["schemaVersion"]
    caller_profile = entry["featureProfile"] in (
        "tcp-typed-cancellable-success", "tcp-typed-cancel", "tcp-typed-timeout")
    observes_source = version == 2 and caller_profile
    if fresh and caller_profile:
        require(observes_source, "new typed run missing caller CTS evidence; rebuild the benchmark")
    require(type(version) is int and (version == 1 or observes_source) and
            report["mode"] == entry["mode"] == "allocation" and
            report["configuration"] == "Release" and report["runtimePatch"].startswith("10.") and
            report["runtimeProfile"] == "Balanced" and report["jit"] is True and
            all(type(report[k]) is type(entry[k]) and report[k] == entry[k] for k in
                ("featureProfile", "transport", "concurrency", "clientTyped", "serverTyped",
                 "deadlineMs", "callerToken", "outcome")), "wrong typed configuration")
    require(all(natural(report[k]) and report[k] > 0 for k in ("clientPid", "serverPid")) and
            report["clientPid"] != report["serverPid"] and
            report["physicalSession"] == report["serverPhysicalSession"] and
            UUID(report["physicalSession"]).int != 0 and report["sameSessionDrainedAndReused"] is True,
            "typed allocation requires two processes and one reused Session")
    if entry["featureProfile"] == "tcp-typed-success-001":
        require(report.get("deadlineCanary") == "DeadlineExceeded", "missing unhooked deadline proof")
    windows = report["windows"]
    require(len(windows) == len(entry["windows"]), "missing or duplicate typed window")
    readings = []
    calls = 0
    sides = ("client", "server")
    totals = dict.fromkeys(sides, 0)
    for index, (row, (kind, count)) in enumerate(zip(windows, entry["windows"])):
        terminal = count > 0 and entry["outcome"] != "success"
        require(all(natural(row[k]) for k in ("id", "calls", "attempts", "pending", "clientHits", "serverHits",
                                              "physicalConsumptions")) and
                row["id"] == index and row["kind"] == kind and row["calls"] == row["attempts"] ==
                row["pending"] == count and row["heldThroughTerminal"] is terminal and
                row["physicalConsumptions"] == int(terminal), "missing pending, terminal or physical consumption")
        require(row["clientHits"] == (count if entry["clientTyped"] and not terminal else 0) and
                (row["serverHits"] <= count if terminal else
                 row["serverHits"] == (count if entry["serverTyped"] else 0)), "wrong typed response hits")
        reading = {"kind": kind, "calls": count}
        # Legacy receipts have no construction evidence. Keep their exact shape on replay.
        if observes_source:
            source = row.get("callerSource")
            require(type(source) is dict and set(source) == {"count", "allocatedBytes"} and
                    all(natural(n) for n in source.values()) and source["count"] == int(entry["callerToken"]) and
                    (source["allocatedBytes"] > 0) == entry["callerToken"], "invalid caller CTS construction")
            reading["callerSource"] = source
        else:
            require("callerSource" not in row, "unexpected caller CTS construction in v1")
        for side in sides:
            start, logical, drained = [row[side][k + "AllocatedBytes"] for k in ("start", "logical", "drained")]
            require(all(natural(n) for n in (start, logical, drained)) and start <= logical <= drained and
                    (kind != "injected-tail" or drained - logical >= 512), "invalid typed allocation boundary")
            reading[side] = dict(rawBytes=drained - start, physicalTailBytes=drained - logical)
            if kind == entry["outcome"]:
                totals[side] += drained - start
        if kind == entry["outcome"]:
            calls += count
        readings.append(reading)
    require(calls > 0, "empty typed denominator")
    return dict(windows=readings, denominator="rpc" if entry["outcome"] == "success" else "terminal",
                completed=calls, physicalAttempts=calls, rawBytes=totals, controlSubtracted=False,
                bytesPerOperation={side: totals[side] / calls for side in sides},
                combinedBytesPerOperation=sum(totals.values()) / calls)


def validate_raw(entry, report, *, fresh=False):
    if entry.get("adapter") == "typed-allocation":
        return validate_typed(entry, report, fresh=fresh)
    if entry.get("adapter") == "oneway":
        return validate_oneway(entry, report)
    if entry.get("adapter") == "named-credit512":
        return validate_named_credit(entry, report)
    if entry.get("adapter") == "unary-split":
        return validate_unary_split(entry, report)
    if entry.get("adapter") == "unary-controls":
        return validate_unary_controls(entry, report)
    if entry.get("adapter") == "call-lifetime":
        return validate_call_lifetime(entry, report)
    if entry.get("adapter") in ("admission-compression", "admission-retry"):
        return validate_admission_compression(entry, report)
    label = entry["featureProfile"]
    version = report.get("schemaVersion")
    expected_version = 2 if entry["mode"] == "allocation" else 1
    require(type(version) is int and version == expected_version, f"{label}: unexpected raw schema version")
    session = report.get("physicalSession")
    require(isinstance(session, str), f"{label}: missing physicalSession")
    try:
        physical_id = UUID(session)
    except ValueError as exc:
        raise ValueError(f"{label}: invalid physicalSession") from exc
    require(physical_id.int != 0 and str(physical_id) == session.lower(), f"{label}: invalid physicalSession")
    require(report["shape"] == entry["shape"] and report["transport"] == entry["transport"] and
            report["runtimeProfile"] == entry["performanceProfile"] and report["meterMode"] == entry["meter"] and
            report["concurrency"] == entry["concurrency"] and report["configuration"] == "Release" and
            report["runtimePatch"].startswith("10.") and report["jit"] is True and
            report["meterInstrumentCount"] > 0,
            f"{label}: raw configuration or Meter inventory did not match the plan")
    meter_on = entry["meter"] == "on"
    if entry["mode"] == "allocation":
        require(report["receipt"] == "PASS" and report["error"] is None and report["traceOnly"] is False and
                report["profile"] == "sync-untimed", "M01 allocation receipt was not valid")
        if "localTransport" in entry:
            require(report.get("clientTransport") == report.get("serverTransport") == entry["localTransport"],
                    "actual connected peers did not both use the requested IPC transport")
        windows = report["samples"]
        kinds = ("harness", "rpc", "injected-tail")
        expected = [(kind, size) for _ in range(entry["repetitionsPerWindow"])
                    for size in entry["operationsPerWindow"] for kind in kinds]
        require([(w["kind"], w["requested"]) for w in windows] == expected, "missing, reordered or duplicate allocation windows")
        for window in windows:
            require(window["valid"] is True and window["meterValid"] is True and
                    window["completed"] == window["requested"] and
                    0 <= window["startAllocatedBytes"] <= window["logicalAllocatedBytes"] <= window["drainedAllocatedBytes"],
                    "invalid allocation window")
            if "localTransport" in entry:
                expected_calls = window["requested"] if window["kind"] == "rpc" else 0
                require(window["handlerCounts"] == dict(calls=expected_calls, registered=0, published=0, consumed=0),
                        "wrong IPC handler count")
                for boundary in (window["initial"], window["final"]):
                    require(boundary["sameConnection"] is True and boundary["clientSendIdle"] is True and
                            boundary["serverSendIdle"] is True and
                            all(type(boundary[k]) is int and boundary[k] == 0 for k in
                                ("logicalCalls", "pendingCalls", "clientReservations", "clientSendBytes",
                                 "globalServerCalls", "pendingServerAdmissions", "serverConnectionCalls",
                                 "serverCancellations", "serverSendBytes")), "IPC Session did not drain")
                if window["kind"] == "injected-tail":
                    require(window["drainedAllocatedBytes"] - window["logicalAllocatedBytes"] >= 512 * window["requested"],
                            "missing injected tail")
            validate_meter(window["meterReceipt"], window["completed"] if meter_on and window["kind"] == "rpc" else 0)
    else:
        count = entry["operations"]
        require(report["operations"] == count and len(report["latencyTicks"]) == count and
                all(type(n) is int and n >= 0 for n in report["latencyTicks"]) and
                report["elapsedTicks"] > 0 and report["frequency"] > 0 and report["cpuTicks"] >= 0 and
                report["sameSessionDrained"] is True and report["meterValid"] is True,
                "missing or invalid performance window")
        validate_meter(report["meterReceipt"], count if meter_on else 0)


def validate_oneway(entry, report):
    def whole(value, lower=0):
        return type(value) is int and value >= lower

    ack = entry["featureProfile"] == "tcp-ack-plain"
    if ack:
        require(entry["mode"] == "allocation" and report.get("ackWitness") == "pending-until-handler-release",
                "the ACK was not held until business completion")
    else:
        require(entry["featureProfile"] == "tcp-oneway-plain" and report.get("ackWitness") is None,
                "unexpected ACK witness for OneWay")
    require(whole(report["schemaVersion"]) and report["schemaVersion"] == 1 and
            report["featureProfile"] == entry["featureProfile"] and
            report["mode"] == entry["mode"] and report["transport"] == entry["transport"] and
            report["shape"] == entry["shape"] and report["runtimeProfile"] == entry["performanceProfile"] and
            whole(report["clientIssuers"]) and report["clientIssuers"] == entry["clientIssuers"] and
            report["configuration"] == "Release" and isinstance(report["runtimePatch"], str) and
            report["runtimePatch"].startswith("10.") and report["jit"] is True, "wrong OneWay cell or runtime")
    require(whole(report["clientPid"], 1) and whole(report["serverPid"], 1) and
            report["clientPid"] != report["serverPid"], "OneWay requires separate processes")
    session = report["physicalSession"]
    require(isinstance(session, str) and UUID(session).int != 0 and session == report["serverPhysicalSession"],
            "OneWay peers did not observe the same Session")
    rows = report["windows"]
    require(isinstance(rows, list) and len(rows) == len(entry["windows"]), "incomplete OneWay windows")
    last = {"client": 0, "server": 0}
    measured = []
    for index, ((kind, count), row) in enumerate(zip(entry["windows"], rows)):
        require(whole(row["id"]) and row["id"] == index and row["kind"] == kind and
                row["sameSessionDrained"] is True, "wrong OneWay window or drain")
        require(("localAccepted" if ack else "clientAcknowledged") not in row, "wrong completion boundary")
        for key in ("clientAcknowledged" if ack else "localAccepted", "remoteReceived", "remoteCompleted"):
            require(whole(row.get(key)) and row[key] == count, f"{key} does not match the planned count")
        sample = dict(id=index, kind=kind, calls=count)
        for role in ("client", "server"):
            if entry["mode"] == "performance":
                side = row[role]
                require(set(side) == {"elapsedTicks", "frequency", "cpuTicks"} and
                        whole(side["elapsedTicks"], 1) and whole(side["frequency"], 1) and whole(side["cpuTicks"]),
                        f"{role}: invalid OneWay timing")
                rate = "localAcceptedPerSecond" if role == "client" else "remoteCompletedPerSecond"
                sample[role] = {rate: count * side["frequency"] / side["elapsedTicks"],
                                "cpuMicrosecondsPerRpc": side["cpuTicks"] / 10 / count,
                                "cpuTicksObserved": side["cpuTicks"] != 0}
                continue
            start, logical, drained = (row[role][k] for k in
                                       ("startAllocatedBytes", "logicalAllocatedBytes", "drainedAllocatedBytes"))
            require(all(whole(x) for x in (start, logical, drained)) and last[role] <= start <= logical <= drained,
                    f"{role}: invalid OneWay byte boundaries")
            last[role] = drained
            sample[role] = dict(logicalBytes=logical - start, drainedBytes=drained - start)
            if kind == "rpc":
                sample[role].update(logicalBytesPerRpc=(logical - start) / count,
                                    drainedBytesPerRpc=(drained - start) / count)
        if kind != "warmup":
            measured.append(sample)
    if entry["mode"] == "performance":
        return {"windows": measured, "accounting": "process-total-per-side",
                "clock": "independent-monotonic", "latency": "not-measured"}
    return {"windows": measured, "accounting": "process-total-per-side", "controlSubtracted": False}


def validate_named_terminals(entry, report):
    rows = report["windows"]
    require(isinstance(rows, list) and [r["kind"] for r in rows] == entry["windows"],
            "missing, duplicated or reordered terminal windows")
    cancel = entry["controlWitness"]["callerToken"]
    seen = set()
    last = {"client": 0, "server": 0}
    totals = {"client": 0, "server": 0}
    samples = []
    count = 0
    for row in rows:
        kind, request = row["kind"], row["requestId"]
        held = kind != "control"
        require(type(request) is int and (request > 0 and request not in seen if held else request == 0),
                "missing, repeated or spurious terminal request")
        if held:
            seen.add(request)
        outcome = ("caller-cancelled" if cancel else "DeadlineExceeded") if held else "control"
        reason = ("RemoteCancel" if cancel else "DeadlineExceeded") if held else "None"
        expected = dict(issued=int(held), entered=int(held), pendingClientWaiters=2 if held else 0,
                        waiterMask=6 if held else 0, preCreditSerializedBytes=0, preCreditSerializedWaiterCount=0,
                        clientOutcome=outcome, callerTokenMatched=held and cancel, serverReason=reason,
                        serverTokenCancelled=held, serverOwnerMatched=held, sameSessionDrained=True)
        for key, value in expected.items():
            require(type(row.get(key)) is type(value) and row[key] == value, f"wrong {kind} terminal witness: {key}")
        require(set(row) == set(expected) | {"kind", "requestId", "client", "server"},
                "unexpected fields in terminal allocation window")
        sample = dict(kind=kind, requestId=request)
        for role in ("client", "server"):
            side = row[role]
            keys = ("startAllocatedBytes", "logicalAllocatedBytes", "drainedAllocatedBytes")
            require(set(side) == set(keys) and all(type(side[key]) is int for key in keys),
                    f"{role}: invalid terminal allocation stamps")
            start, logical, end = (side[key] for key in keys)
            require(last[role] <= start <= logical <= end, f"{role}: invalid terminal boundary order")
            last[role] = end
            sample[role] = dict(logicalBytes=logical - start, drainTailBytes=end - logical, rawBytes=end - start)
            if kind == "terminal":
                totals[role] += end - start
        count += int(kind == "terminal")
        samples.append(sample)
    require(count == entry["controlWitness"]["measuredTerminals"], "wrong blocked-terminal denominator")
    return {"measuredTerminals": count, "bytesPerTerminal": {k: v / count for k, v in totals.items()},
            "controlSubtraction": False, "windows": samples}


def validate_named_credit(entry, report):
    label = entry["featureProfile"]

    def whole(value, minimum=0):
        return type(value) is int and value >= minimum

    require(type(report["schemaVersion"]) is int and report["schemaVersion"] == 1 and
            report["featureProfile"] == label and report["mode"] == entry["mode"], "wrong named-credit cell or mode")
    require(report["transport"] == entry["transport"] and report["shape"] == entry["shape"] and
            report["runtimeProfile"] == entry["performanceProfile"] and report["concurrency"] == entry["concurrency"] and
            report["configuration"] == "Release" and report["runtimePatch"].startswith("10.") and report["jit"] is True,
            "wrong named-credit runtime or configuration")
    require(whole(report["clientPid"], 1) and whole(report["serverPid"], 1) and
            report["clientPid"] != report["serverPid"], "named-credit client and server must be separate processes")
    session = report["physicalSession"]
    require(isinstance(session, str) and UUID(session).int != 0 and
            session == report["serverPhysicalSession"], "named-credit peers did not observe the same physicalSession")
    if label in DIRECTIONAL:
        return validate_directions(entry, report)
    if label in NAMED_CONTROLS:
        require(json.dumps(report.get("controlWitness"), sort_keys=True) == json.dumps(entry["controlWitness"], sort_keys=True),
                "missing named stream control, terminal or same-Session recovery")
    single = label == "tcp-input-stream-credit512"
    directions = 1 if single else 2
    witness = report["creditWitness"]
    require(whole(witness["clientWaiters"]) and whole(witness["directionCount"]) and
            all(whole(d) for d in witness["directions"]) and witness["sameSession"] is True and
            witness["separateWindow"] is True and witness ==
            {"creditBytes": 512, "clientWaiters": directions, "completedItemsPerDirection": 256,
             "directionCount": directions, "directions": [1] if single else [1, 2],
             "sameSession": True, "separateWindow": True},
            "real pending client credit waits and completion were not witnessed")
    require(whole(report["frequency"], 1), "invalid timing frequency")
    if label in NAMED_CONTROLS and entry["mode"] == "allocation":
        return validate_named_terminals(entry, report)
    rows = report["windows"]
    require([[row["kind"], row["itemsPerDirection"], row["flows"]] for row in rows] == entry["windows"],
            "missing, reordered or duplicate named-credit windows")
    samples = []
    for row in rows:
        count, items = row["flows"], row["itemsPerDirection"]
        require(whole(count) and whole(items) and whole(row["totalInputItems"]) and
                row["totalInputItems"] == directions * count * items and row["sameSessionDrained"] is True,
                "invalid item denominator or same-Session drain")
        sample = {}
        for role in ("client", "server"):
            side = row[role]
            require(whole(side["completed"]) and side["completed"] == count and whole(side["cpuTicks"]),
                    f"{role}: named-credit peer completion or CPU is invalid")
            stamps = [side[key] for key in ("startAllocatedBytes", "logicalAllocatedBytes", "drainedAllocatedBytes")]
            require(all(whole(value) for value in stamps) and stamps == sorted(stamps),
                    f"{role}: allocation boundaries are missing or invalid")
            sample[role] = stamps[2] - stamps[0]
        samples.append(sample)
        if entry["mode"] == "allocation":
            require(row["latencyTicks"] is None and row["elapsedTicks"] == row["client"]["cpuTicks"] ==
                    row["server"]["cpuTicks"] == 0, "allocation included timed profiling")
        else:
            require(whole(row["elapsedTicks"], 1) and len(row["latencyTicks"]) == count and
                    all(whole(t) for t in row["latencyTicks"]) and all(v == 0 for v in samples[-1].values()),
                    "invalid independent named-credit performance window")
    if entry["mode"] == "performance":
        row = rows[0]
        seconds = row["elapsedTicks"] / report["frequency"]
        latencies = sorted(row["latencyTicks"])
        cpu = {role: row[role]["cpuTicks"] / (10 * row["flows"]) for role in ("client", "server")}
        return {"flowsPerSecond": row["flows"] / seconds, "inputItemsPerSecond": row["totalInputItems"] / seconds,
                "cpuMicrosecondsPerFlow": {**cpu, "sum": sum(cpu.values())},
                "latencyMicroseconds": {f"p{int(p * 100)}": latencies[math.ceil(len(latencies) * p) - 1] *
                                        1_000_000 / report["frequency"] for p in (0.50, 0.90, 0.99)}}
    rounds = []
    metric = "steadyBytesPerInputItem" if single else "steadyBytesPerCombinedInputItem"
    for at in (0, 4):
        low, high = (at + 2, at + 3) if at == 0 else (at + 3, at + 2)
        delta = rows[high]["totalInputItems"] - rows[low]["totalInputItems"]
        require(delta > 0, "no distinct item counts")
        rounds.append({role: {"controlBytes": samples[at][role],
                              "fixedBytesPerFlow": samples[at + 1][role] / rows[at + 1]["flows"],
                              metric: (samples[high][role] - samples[low][role]) / delta}
                       for role in ("client", "server")})
    return {"rounds": rounds,
            "itemDenominator": "single-input-items" if single else "combined-left-and-right-items; no per-direction estimate",
            "fixedDenominator": "zero-item single input flows; no control subtraction" if single else
                                "zero-item named flows; no control subtraction"}


def validate_directions(entry, report):
    witness = report["creditWitness"].copy()
    kinds = {(1,): ("CreditWaiter", "SizedCreditWaiter"), (0,): ("",), (1, 0): ("SizedCreditWaiter",)}
    owner = witness.pop("clientWaiterKind")
    require(owner in kinds[tuple(entry["witness"]["directions"])], "wrong client credit owner")
    require(entry["mode"] == "allocation" and type(report["concurrency"]) is int and
            json.dumps(witness, sort_keys=True) == json.dumps(entry["witness"], sort_keys=True),
            "missing directional credit, simultaneous request or OneWay business gate")
    rows = report["windows"]
    require(len(rows) == len(entry["windows"]), "wrong number of directional windows")
    directions = witness["directions"]
    previous = {"client": 0, "server": 0}
    samples = []
    for row, (kind, up, down, count) in zip(rows, entry["windows"]):
        expected = dict(flows=count, inputItemsPerFlow=up, outputItemsPerFlow=down,
                        totalInputItems=count * up, totalOutputItems=count * down,
                        remoteCompleted=count, remoteInputConsumed=count if 1 in directions else None,
                        localAccepted=count if directions == [1] else None)
        require(row["kind"] == kind and row["sameSessionDrained"] is True and
                all(type(row[k]) is type(v) and row[k] == v for k, v in expected.items()),
                "wrong flow counts, item denominator, acceptance, remote completion or drain")
        sample = {}
        for role in previous:
            side = row[role]
            stamps = [side[k] for k in ("startAllocatedBytes", "logicalAllocatedBytes", "drainedAllocatedBytes")]
            require(all(type(n) is int for n in stamps) and previous[role] <= stamps[0] <= stamps[1] <= stamps[2] and
                    type(side["completed"]) is int and side["completed"] == count and
                    type(side["cpuTicks"]) is int and side["cpuTicks"] == 0,
                    f"invalid untimed {role} allocation window")
            previous[role] = stamps[2]
            sample[role] = stamps[2] - stamps[0]
        samples.append(sample)

    rounds = []
    width = len(rows) // 2
    for start in (0, width):
        steady = list(range(start + 2, start + width))
        low = next(i for i in steady if max(rows[i]["inputItemsPerFlow"], rows[i]["outputItemsPerFlow"]) == 128)
        result = {role: dict(controlBytes=samples[start][role],
                             fixedBytesPerFlow=samples[start + 1][role] / rows[start + 1]["flows"])
                  for role in previous}
        for direction in directions:
            label = "Input" if direction else "Output"
            total = f"total{label}Items"
            other = "totalOutputItems" if direction else "totalInputItems"
            high = max(steady, key=lambda i: rows[i][total])
            delta = rows[high][total] - rows[low][total]
            require(delta > 0 and rows[high][other] == rows[low][other], "other direction was not held fixed")
            for role in previous:
                result[role][f"steadyBytesPer{label}Item"] = (samples[high][role] - samples[low][role]) / delta
        rounds.append(result)
    return {"rounds": rounds, "controlSubtracted": False, "clientWaiterKind": owner,
            "itemDenominator": "one direction only, other held fixed"}


def validate_retry_outcome(row, logical, successful, retried):
    def expect(values, key, count, optional=False):
        actual = values.get(key, 0 if optional else None)
        require(type(actual) is int and actual == count, f"wrong Retry witness for {key}: expected {count}")

    outcome, meter = row.get("retryOutcome", {}), row["meterReceipt"]
    expect(outcome, "logicalTerminals", logical)
    expect(outcome, "verifiedKeys", logical)
    expect(outcome, "failedUnavailable", logical - successful)
    expect(outcome, "clientTypedHits", successful)
    expect(outcome, "serverTypedHits", successful)
    attempts = logical * (2 if retried else 1)
    expect(meter, "attempts", attempts)
    expect(meter, "retries", attempts - logical, optional=True)
    expect(meter, "unexpected", 0)
    for side, started in (("client", logical), ("server", attempts)):
        for field in ("started", "activeAdded", "activeRemoved"):
            expect(meter[side], field, started)
        for field in ("completed", "duration"):
            expect(meter[side], field, successful)
        for field in ("failedUnavailable", "unavailableDuration"):
            expect(meter[side], field, started - successful, optional=True)


def split_unary_metrics(client, server, count, attempts, latencies):
    def whole(value, minimum=0):
        return type(value) is int and minimum <= value < 2 ** 63

    measurements = {"logicalCompleted": count, "physicalAttempts": attempts}
    for role, side in (("client", client), ("server", server)):
        frequency, elapsed, cpu = side["frequency"], side["elapsedTicks"], side["cpuTicks"]
        require(whole(frequency, 1) and whole(elapsed, 1) and whole(cpu), f"invalid {role} clock or CPU")
        measurements[role] = {
            "cpuTicksObserved": cpu > 0,
            "cpuMicrosecondsPerLogicalRpc": cpu / (10 * count) if cpu else None,
            "cpuMicrosecondsPerAttempt": cpu / (10 * attempts) if cpu else None,
            "elapsedSeconds": elapsed / frequency,
        }
    require(isinstance(latencies, list) and len(latencies) == count and all(whole(tick) for tick in latencies)
            and sum(latencies) <= client["elapsedTicks"], "invalid c1 logical response latencies")
    # CPU ticks always use TimeSpan's 100 ns unit. The two clocks and drain
    # boundaries are independent, so sum only the two observed CPU costs.
    total = client["cpuTicks"] + server["cpuTicks"] if client["cpuTicks"] and server["cpuTicks"] else None
    measurements["sumCpuMicrosecondsPerLogicalRpc"] = total / (10 * count) if total else None
    measurements["sumCpuMicrosecondsPerAttempt"] = total / (10 * attempts) if total else None
    ordered = sorted(latencies)
    measurements["logicalRpcPerSecond"] = count * client["frequency"] / client["elapsedTicks"]
    measurements["serverAttemptsPerSecond"] = attempts * server["frequency"] / server["elapsedTicks"]
    measurements["latencyMicroseconds"] = {
        label: ordered[(count * rank + 999) // 1000 - 1] * 1_000_000 / client["frequency"]
        for label, rank in (("p50", 500), ("p95", 950), ("p99", 990), ("p999", 999))
    }
    return measurements


def validate_unary_split(entry, report):
    def confirm(source, key, expected):
        require(type(source.get(key)) is type(expected) and source[key] == expected,
                f"wrong split Unary field: {key}")

    witness = entry["witness"]
    for key, expected in dict(schemaVersion=1, mode="performance", configuration="Release", jit=True,
                              runtimeProfile=entry["performanceProfile"], sameSessionReused=True,
                              method=witness["method"]).items():
        confirm(report, key, expected)
    for key in ("featureProfile", "transport", "shape", "concurrency", "accounting", "warmupOperations"):
        confirm(report, key, entry[key])
    require(isinstance(report["runtimePatch"], str) and re.fullmatch(r"10\.\d+\.\d+", report["runtimePatch"]) and
            report["serverRuntimePatch"] == report["runtimePatch"] and
            all(type(report[k]) is int and report[k] > 0 for k in ("clientPid", "serverPid")) and
            report["clientPid"] != report["serverPid"], "invalid split Unary process identity")
    session = report["physicalSession"]
    require(isinstance(session, str) and UUID(session).int != 0 and session == report["serverPhysicalSession"],
            "split Unary peers require a common original session")
    count = entry["operations"]
    attempts = count * witness["attemptsPerKey"]
    unavailable = attempts - count
    for k, v in dict(logicalCompleted=count, verifiedKeys=count, attempts=attempts, unavailable=unavailable,
                     clientDrained=True, serverDrained=True).items():
        confirm(report, k, v)
    for role in ("client", "server"):
        confirm(report, role + "TypedHits", count if role in witness["typedSides"] else 0)
        remaining = report[role + "CanaryDeadlineTicks"]
        require(type(remaining) is int and 0 < remaining <= 50_000_000 if witness["positiveDeadline"] else remaining is None,
                f"{role}: did not observe split Unary deadline policy")
        receipt = report[role]["meterReceipt"]
        confirm(receipt, "attempts", attempts if witness["meter"] and role == "client" else 0)
        confirm(receipt, "unexpected", 0)
        retries = unavailable if role == "client" else 0
        if retries or "retries" in receipt:
            confirm(receipt, "retries", retries)
        for side in ("client", "server"):
            completed = count if role == side and witness["meter"] else 0
            failed = unavailable if role == side == "server" else 0
            for key in ("started", "activeAdded", "activeRemoved"):
                confirm(receipt[side], key, completed + failed)
            for key in ("completed", "duration"):
                confirm(receipt[side], key, completed)
            for key in ("failedUnavailable", "unavailableDuration"):
                if failed or key in receipt[side]:
                    confirm(receipt[side], key, failed)
    return split_unary_metrics(report["client"], report["server"], count, attempts, report["latencyTicks"])


def validate_retry_activity(receipt, mode, n):
    # ActivitySamplingResult.None still receives sampling callbacks. The link
    # checked here is local (logical client -> attempts), not wire propagation.
    expected = {"mode": mode, "invalid": 0}
    for role, samples in (("client", n), ("attempt", n * 2), ("server", n * 2)):
        active = samples if mode != "none" else 0
        expected[role] = dict(sampled=samples, started=active, stopped=active,
                              errors=n if active and role != "client" else 0,
                              identityTags=samples if mode == "all-data" else 0,
                              linkedAttempts=active if role == "attempt" else 0)
    require(json.dumps(receipt, sort_keys=True) == json.dumps(expected, sort_keys=True),
            "wrong Activity sampling, spans, outcome, identity tags or attempt links")


def validate_unary_controls(entry, report):
    def whole(value, minimum=0):
        return type(value) is int and value >= minimum

    require(whole(report["schemaVersion"], 1) and report["schemaVersion"] == 1 and
            report["featureProfile"] == entry["featureProfile"] and report["mode"] == entry["mode"],
            "wrong Unary feature cell or mode")
    for key in ("transport", "shape", "runtimeProfile", "concurrency", "accounting"):
        expected = entry["performanceProfile"] if key == "runtimeProfile" else entry[key]
        require(report[key] == expected, f"wrong Unary feature configuration: {key}")
    require(report["configuration"] == "Release" and report["runtimePatch"].startswith("10.") and
            report["jit"] is True and whole(report["frequency"], 1), "invalid Unary feature runtime or clock")
    session = report["physicalSession"]
    require(isinstance(session, str) and UUID(session).int != 0, "invalid Unary feature physicalSession")
    witness = entry["witness"]
    matched = entry["case"] in MATCHED_UNARY
    expected = "idempotent-retry" if entry["case"].startswith("retry-") else "typed-response"
    if matched:
        expected = "idempotent-int32"
    require(report["invocation"] == expected, "wrong generated Unary invocation")
    activation = report["activation"]
    if matched:
        require(activation.get("heldHandlerResult") == witness["heldHandlerResult"],
                "wrong held-handler deadline result")
    require(whole(activation["attempts"]) and activation["attempts"] == witness["canaryAttempts"] and
            whole(activation["unavailable"]) and activation["unavailable"] == witness["canaryUnavailable"] and
            activation["sameSessionDrained"] is True, "Unary feature canary did not hit the expected attempts")
    for role in ("client", "server"):
        hits = activation[f"{role}TypedHits"]
        remaining = activation[f"{role}CanaryDeadlineTicks"]
        require(whole(hits) and hits == int(role in witness["typedSides"]),
                f"{role} typed middleware was not witnessed")
        require((whole(remaining, 1) and remaining <= 50_000_000) if witness["positiveDeadline"] and role in witness["typedSides"]
                else remaining is None, f"{role} did not witness the expected deadline")
    rows = report["samples"]
    require([[row["kind"], row["requested"]] for row in rows] == entry["windows"],
            "missing, reordered or duplicate Unary feature windows")
    allocation = entry["mode"] == "allocation"
    measurements = []
    for row in rows:
        requested = row["requested"]
        logical = requested if row["kind"] == "rpc" else 0
        case = entry["case"]
        completed = 0 if case == COMBINED + "-exhausted" else logical
        retried = case in ("retry-once", COMBINED + "-recovered", COMBINED + "-exhausted")
        unavailable = logical * (2 if retried else 1) - completed
        require(all(whole(row[k]) for k in ("requested", "logicalCompleted", "attempts", "unavailable"))
                and row["logicalCompleted"] == completed and row["attempts"] == completed + unavailable
                and row["unavailable"] == unavailable and row["sameSessionDrained"] is True,
                "wrong Unary feature logical/physical counts or original Session drain")
        stamps = [row[k] for k in ("startAllocatedBytes", "logicalAllocatedBytes", "drainedAllocatedBytes")]
        require(all(whole(v) for v in stamps) and stamps == sorted(stamps), "invalid Unary allocation boundaries")
        if "activity" in entry:
            validate_retry_activity(row.get("activityReceipt"), entry["activity"], logical)
        else:
            require("activityReceipt" not in row, "unexpected Activity result in a non-Activity profile")
        if case in RETRY_OUTCOMES:
            validate_retry_outcome(row, logical, completed, retried)
        elif matched:
            meter = row["meterReceipt"]
            require(whole(meter["attempts"]) and whole(meter["unexpected"]) and
                    all(whole(meter[side][key]) for side in ("client", "server") for key in
                        ("started", "completed", "activeAdded", "activeRemoved", "duration")),
                    "invalid matched Meter counts")
            validate_meter(meter, completed if witness["meter"] else 0)
        if allocation:
            require(row["elapsedTicks"] == row["cpuTicks"] == 0 and row["latencyTicks"] is None,
                    "Unary allocation included performance timing")
            measured = {"kind": row["kind"], "requested": requested, "rawBytes": stamps[2] - stamps[0]}
            if logical and case in RETRY_OUTCOMES:
                measured.update(logicalTerminals=logical, successful=completed, failedUnavailable=logical - completed,
                                physicalAttempts=row["attempts"], bytesPerTerminal=measured["rawBytes"] / logical,
                                bytesPerAttempt=measured["rawBytes"] / row["attempts"])
            if completed:
                measured.update(bytesPerLogicalRpc=measured["rawBytes"] / completed, physicalAttempts=row["attempts"])
            measurements.append(measured)
        else:
            latencies = row["latencyTicks"]
            require(stamps == [0, 0, 0] and whole(row["elapsedTicks"], 1) and whole(row["cpuTicks"]) and
                    isinstance(latencies, list) and len(latencies) == completed and all(whole(t) for t in latencies),
                    "invalid independent Unary performance window")
            latencies = sorted(latencies)
            return {"logicalRpcPerSecond": completed * report["frequency"] / row["elapsedTicks"],
                    "attemptsPerSecond": row["attempts"] * report["frequency"] / row["elapsedTicks"],
                    "totalCpuMicrosecondsPerLogicalRpc": row["cpuTicks"] / (10 * completed),
                    "latencyMicroseconds": {f"p{int(p * 100)}": latencies[math.ceil(completed * p) - 1] *
                                            1_000_000 / report["frequency"] for p in (0.50, 0.90, 0.99)}}
    return {"windows": measurements, "controlSubtraction": False}


def validate_queue_full(entry, rows):
    def integer(row, key):
        value = row.get(key)
        require(type(value) is int and value >= 0, f"invalid full queue {key}")
        return value

    witness = entry["witness"]
    last = 0
    end = 0
    measured = []
    for row in rows:
        requested = integer(row, "requestedIterations")
        rejected = requested if row["kind"] == "rpc" else 0
        require(integer(row, "rejected") == rejected and integer(row, "businessEntries") == 0 and
                integer(row, "followerEntries") == integer(row, "recoveryEntries") == 1 and
                row["sameSessionDrained"] is True, "wrong queue rejection, business entry or Session recovery count")
        first, final = integer(row, "firstKey"), integer(row, "lastKey")
        if rejected:
            require(first > last and final - first + 1 == rejected, "reused or missing queue rejection keys")
            last = final
        else:
            require(first == final == 0, "control issued rejection keys")
        for key in ("wireCode", "wireDetail"):
            require(integer(row, key) == (witness[key] if rejected else 0), "wrong admission wire code/detail")
        require(row["wireMessage"] == (witness["wireMessage"] if rejected else None), "wrong admission queue reason")
        for point in (row["before"], row["after"]):
            require(integer(point, "activePermits") == integer(point, "queuedCalls") ==
                    integer(point, "nativeWaiters") == 1 and integer(point, "queuedBytes") > 0 and
                    integer(point, "pendingCalls") == witness["pendingCalls"], "missing held queue pair")
        require(row["before"] == row["after"], "queue charge changed during rejections")
        stamps = [integer(row, k) for k in ("setupStart", "rejectionStart", "logicalEnd", "heldEnd",
                                           "pairDrained", "recoveryDrained")]
        require(stamps == sorted(stamps) and stamps[0] >= end, "invalid queue rejection boundaries")
        setup, start, logical, held, drain, end = stamps
        item = dict(kind=row["kind"], requestedIterations=requested, rejected=rejected,
                    rawBytes=held - start, setupBytes=start - setup, rejectionTailBytes=held - logical,
                    pairReleaseAndDrainBytes=drain - held, recoveryAndDrainBytes=end - drain)
        if rejected:
            item["bytesPerRejection"] = item["rawBytes"] / rejected
        measured.append(item)
    return {"windows": measured, "controlSubtraction": False}


def validate_call_lifetime(entry, report):
    def whole(value, minimum=0):
        return type(value) is int and value >= minimum

    require(entry["mode"] == report["mode"] and whole(report["schemaVersion"]) and
            report["schemaVersion"] == 1 and report["configuration"] == "Release" and report["jit"] is True and
            report["runtimePatch"].startswith("10.") and report["runtimeProfile"] == entry["performanceProfile"],
            "wrong Call DI mode or runtime")
    allocation = entry["mode"] == "allocation"
    specifics = ("hostBoundary", "warmupPerArm") if allocation else ("operations", "warmupOperations")
    for key in ("featureProfile", "shape", "transport", "accounting", "concurrency", *specifics):
        require(type(report[key]) is type(entry[key]) and report[key] == entry[key], f"wrong Call DI configuration: {key}")
    require(UUID(report["physicalSession"]).int != 0 and report["sameSessionDrained"] is True and
            report["sameSessionReused"] is True and all(report["activation"].get(k) is True for k in entry["witness"]),
            "missing Call DI disposal gates or same-Session recovery")
    def check_counts(evidence, n):
        for key in ("handlerEntered", "handlerPending", "handlerPublished", "handlerConsumed", "serviceCreated",
                    "serviceDisposePending", "serviceDisposed", "scopeCreated", "scopeDisposePending", "scopeDisposed",
                    "completed", "distinctOwners"):
            require(whole(evidence.get(key)) and evidence[key] == n, f"wrong Call DI lifecycle count: {key}")

    if allocation:
        require(not {"frequency", "cpuTicks", "elapsedTicks", "latencyTicks"} & report.keys(),
                "Call DI allocation report contains timing")
        rows = report["samples"]
        require([[r["kind"], r["count"]] for r in rows] == entry["windows"],
                "missing or reordered Call DI windows")
        windows = []
        for row in rows:
            count = row["count"]
            require(whole(count) and row["sameSessionDrained"] is True, "Call DI window did not drain")
            check_counts(row["lifecycleWitness"], count)
            counters = [row[k] for k in ("start", "logical", "drained")]
            require(all(whole(n) for n in counters) and sorted(counters) == counters,
                    "invalid Call DI allocation boundaries")
            start, logical, drained = counters
            item = dict(kind=row["kind"], count=count, logicalBytes=logical - start, drainedBytes=drained - start)
            if count:
                unit = "bytesPerHostCall" if row["kind"] == "host" else "bytesPerLogicalRpc"
                item[unit] = (drained - start) / count
            windows.append(item)
        return dict(windows=windows, hostBoundary=entry["hostBoundary"], controlSubtraction=False)

    n = entry["operations"]
    check_counts(report["lifecycleWitness"], n)
    ticks = report["latencyTicks"]
    require(whole(report["frequency"], 1) and whole(report["elapsedTicks"], 1) and whole(report["cpuTicks"]) and
            isinstance(ticks, list) and len(ticks) == n and all(whole(t) for t in ticks), "invalid Call DI timing")
    samples = sorted(ticks)
    return {"logicalRpcPerSecond": n * report["frequency"] / report["elapsedTicks"],
            "totalCpuMicrosecondsPerLogicalRpc": report["cpuTicks"] / (10 * n),
            "latencyKind": entry["latencyKind"], "cpuBoundary": entry["cpuBoundary"],
            "latencyMicroseconds": {f"p{int(p * 100)}": samples[math.ceil(n * p) - 1] * 1_000_000 / report["frequency"]
                                    for p in (0.50, 0.90, 0.99)}}


def validate_metadata(row, calls, absent, compressed):
    zipped = calls * compressed
    expected = dict(absent=absent, single=(calls - absent) // 2, multiple=(calls - absent) // 2,
                    clientCompressAttempts=zipped, clientCompressProduced=zipped, serverDecoded=zipped,
                    serverCompressAttempts=0, clientDecoded=0)
    actual = row.get("metadataReceipt")
    require(actual == expected and all(type(v) is int for v in actual.values()),
            "metadata delivery or per-window Zstd provider evidence mismatch")


def validate_queued_terminals(activation, witness):
    require(activation.get("sameSessionDrained") is True and
            all(type(activation.get(k)) is int and activation[k] == witness[k] for k in ("budgetTicks", "shortBudgetTicks")),
            "missing queued-call drain or wrong timeout generation")
    for key, terminal in (("timeout", "DeadlineExceeded"), ("cancellation", "CallerCanceled"), ("recovery", "Succeeded")):
        proof = activation.get(key)
        recovered = key == "recovery"
        require(isinstance(proof, dict) and proof.get("terminal") == terminal and
                type(proof.get("queuedBytes")) is int and proof["queuedBytes"] > 0,
                f"missing true admission queue or wrong terminal: {key}")
        expected = dict(nativeWaiters=1, pendingWhileHeld=2, permitsAfterFollowerTerminal=None if recovered else 1,
                        holderEntries=1, followerEntries=2 if recovered else 0, unavailable=int(recovered),
                        positiveDeadlines=3 if recovered else 1, latencyTicks=0)
        for field, value in expected.items():
            require(field in proof and type(proof[field]) is type(value) and proof[field] == value,
                    f"wrong {key} queue witness: {field}")


def validate_admission_compression(entry, report):
    def whole(value, minimum=0):
        return type(value) is int and value >= minimum

    require(whole(report["schemaVersion"], 1) and report["schemaVersion"] == 1 and
            report["featureProfile"] == entry["featureProfile"] and report["mode"] == entry["mode"],
            "wrong Admission/Compression cell or mode")
    for key in ("transport", "shape", "concurrency", "accounting", "latencyKind"):
        require(report[key] == entry[key], f"wrong Admission/Compression configuration: {key}")
    require(report["runtimeProfile"] == entry["performanceProfile"] and report["configuration"] == "Release" and
            report["runtimePatch"].startswith("10.") and report["jit"] is True and whole(report["frequency"], 1),
            "invalid Admission/Compression runtime or clock")
    session = report["physicalSession"]
    require(isinstance(session, str) and UUID(session).int != 0, "invalid Admission/Compression physicalSession")
    witness, activation = entry["witness"], report["activation"]
    if entry["adapter"] == "admission-retry":
        validate_queued_terminals(activation, witness)
        return validate_admission_windows(entry, report, queued=True, retry=True)
    for key in ("admissionPermits", "queuedFollowers", "nativeWaiters", "payloadBytes", "requestThreshold"):
        require(whole(activation[key]) and activation[key] == witness[key], f"wrong feature witness: {key}")
    require(activation["sameSessionDrained"] is True and activation["provider"] == witness["zstdProvider"],
            "original Session or negotiated compression provider was not witnessed")
    metadata = "metadataPattern" in witness
    if metadata:
        validate_metadata(activation, 6, 2, witness["requestCompressed"])
    compressed = witness["requestCompressed"] * (6 if metadata else 1)
    for key, expected in (("clientCompressAttempts", compressed), ("clientCompressProduced", compressed),
                          ("serverDecoded", compressed), ("serverCompressAttempts", 0), ("clientDecoded", 0)):
        require(whole(activation[key]) and activation[key] == expected, f"wrong compression direction witness: {key}")
    return validate_admission_windows(entry, report, queued=entry["case"] == "admission-queued", metadata=metadata)


def validate_admission_windows(entry, report, *, queued, metadata=False, retry=False):
    def whole(value, minimum=0):
        return type(value) is int and value >= minimum

    witness = entry["witness"]
    rows = report["samples"]
    require([[row["kind"], row["requestedIterations"]] for row in rows] == entry["windows"],
            "missing, reordered or duplicate Admission/Compression windows")
    if entry.get("case") == "admission-queue-full":
        require(entry["mode"] == "allocation", "queue-full cannot qualify a timed workload")
        return validate_queue_full(entry, rows)
    allocation = entry["mode"] == "allocation"
    queue_counter = "nativeWaits" if retry else "queuedFollowers"
    measurements = []
    for row in rows:
        requested = row["requestedIterations"]
        completed = requested if row["kind"] == "rpc" else 0
        logical = 2 * completed if queued else completed
        if metadata:
            validate_metadata(row, completed, 0, witness["requestCompressed"])
        require(all(whole(row[key]) for key in ("requestedIterations", "completedIterations", "logicalCompleted",
                                               queue_counter)) and row["completedIterations"] == completed and
                row["logicalCompleted"] == logical and row[queue_counter] == (completed if queued else 0) and
                row["sameSessionDrained"] is True, "wrong Admission/Compression pair, logical or drain counts")
        if retry:
            failures = completed if witness["recovered"] else 0
            expected = dict(holderEntries=completed, followerEntries=completed + failures, unavailable=failures,
                            handlerEntries=logical + failures, positiveDeadlines=logical + failures)
            for key, count in expected.items():
                require(whole(row.get(key)) and row[key] == count, f"wrong queued retry counts: {key}")
        stamps = [row[k] for k in ("startAllocatedBytes", "logicalAllocatedBytes", "drainedAllocatedBytes")]
        require(all(whole(v) for v in stamps) and stamps == sorted(stamps), "invalid Admission/Compression allocation boundaries")
        if allocation:
            require(row["elapsedTicks"] == row["cpuTicks"] == 0 and row["latencyTicks"] is None,
                    "Admission/Compression allocation included performance timing")
            raw = stamps[2] - stamps[0]
            measured = {"kind": row["kind"], "requestedIterations": requested, "rawBytes": raw}
            if completed:
                measured.update(bytesPerLogicalRpc=raw / logical)
                if queued:
                    measured.update(bytesPerQueuePair=raw / completed, queuedFollowers=completed)
            measurements.append(measured)
        else:
            latencies = row["latencyTicks"]
            require(stamps == [0, 0, 0] and whole(row["elapsedTicks"], 1) and whole(row["cpuTicks"]) and
                    isinstance(latencies, list) and len(latencies) == completed and all(whole(t) for t in latencies),
                    "invalid independent Admission/Compression performance window")
            latencies = sorted(latencies)
            receipt = {"logicalRpcPerSecond": logical * report["frequency"] / row["elapsedTicks"],
                       "totalCpuMicrosecondsPerLogicalRpc": row["cpuTicks"] / (10 * logical),
                       "latencyKind": entry["latencyKind"],
                       "latencyMicroseconds": {f"p{int(p * 100)}": latencies[math.ceil(completed * p) - 1] *
                                               1_000_000 / report["frequency"] for p in (0.50, 0.90, 0.99)}}
            if queued:
                receipt.update(queuePairsPerSecond=completed * report["frequency"] / row["elapsedTicks"],
                               totalCpuMicrosecondsPerQueuePair=row["cpuTicks"] / (10 * completed))
            return receipt
    return {"windows": measurements, "controlSubtraction": False}


def write_new(path, value):
    with path.open("x", encoding="utf-8") as stream:
        json.dump(value, stream, indent=2, allow_nan=False)
        stream.write("\n")


def run(args, plan):
    require(args.output is not None, "--output must name a new attempt directory")
    directory = args.output.resolve()
    directory.mkdir(parents=True, exist_ok=False)
    write_new(directory / "plan.json", plan)
    git = ["git", "-C", str(ROOT)]
    source_commit = subprocess.check_output(git + ["rev-parse", "HEAD"], text=True).strip()
    source_dirty = bool(subprocess.check_output(git + ["status", "--porcelain", "--untracked-files=normal"], text=True).strip())
    executable = any(entry["state"] == "planned" for entry in plan["profiles"])
    binary_hash = hashlib.sha256(BENCHMARK.read_bytes()).hexdigest() if executable and BENCHMARK.is_file() else None
    results = []
    for entry in plan["profiles"]:
        name = entry["featureProfile"]
        result = {"featureProfile": name}
        results.append(result)
        if entry["state"] == "not-run" or binary_hash is None:
            result.update(state="not-run", reason=entry.get("reason", f"build the Release .NET 10 benchmark first: {BENCHMARK}"))
            continue
        raw = directory / entry["rawReport"]
        raw.parent.mkdir()
        dotnet = args.dotnet
        common = [dotnet, str(BENCHMARK)]
        if entry["adapter"] == "typed-allocation":
            command = common + ["--rpc-feature-typed-allocation", name, str(raw)]
        elif entry["adapter"] == "oneway":
            command = common + ["--rpc-feature-oneway-" + entry["mode"], name, str(raw)]
        elif entry["adapter"] == "named-credit512":
            command = common + ["--rpc-feature-named-credit", entry["mode"], name, str(raw)]
        elif entry["adapter"] == "unary-controls":
            command = common + ["--rpc-feature-unary-controls", entry["mode"], name, str(raw)]
        elif entry["adapter"] == "unary-split":
            command = common + ["--rpc-feature-unary-split", entry["mode"], name, str(raw)]
        elif entry["adapter"] == "admission-retry":
            command = common + ["--rpc-feature-admission-retry", entry["mode"], name, str(raw)]
        elif entry["adapter"] == "call-lifetime":
            command = common + ["--rpc-feature-call-lifetime", entry["mode"], name, str(raw)]
        elif entry["adapter"] == "admission-compression":
            command = common + ["--rpc-feature-admission-compression", entry["mode"], name, str(raw)]
        elif entry["mode"] == "allocation":
            low, _ = entry["operationsPerWindow"]
            command = common + ["--rpc-allocation-baseline", "--profile", "sync-untimed",
                                "--meter", entry["meter"], "--concurrency", "1",
                                "--repeats", str(entry["repetitionsPerWindow"]), "--per-worker", str(low),
                                "--output", str(raw)]
            if "localTransport" in entry:
                command.extend(["--transport", entry["localTransport"]])
        else:
            command = common + ["--rpc-feature-performance", entry["meter"], str(entry["operations"]), str(raw)]
        result["rawReport"] = entry["rawReport"]
        result["command"] = command
        try:
            with (raw.parent / "runner.log").open("x", encoding="utf-8") as log:
                process = subprocess.run(command, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT, timeout=90)
            require(process.returncode == 0, f"benchmark exit {process.returncode}")
            raw_bytes = raw.read_bytes()
            measurement = validate_raw(entry, json.loads(raw_bytes), fresh=True)
            receipt = {"schemaVersion": 1, "configuration": entry, "state": "passed",
                       "manifestSha256": plan["manifestSha256"], "rawSha256": hashlib.sha256(raw_bytes).hexdigest()}
            if measurement is not None:
                receipt["measurement"] = measurement
            write_new(raw.parent / "receipt.json", receipt)
            result.update(state="passed", receipt=f"{name}/receipt.json")
        except (OSError, KeyError, TypeError, ValueError, subprocess.TimeoutExpired) as exc:
            result.update(state="failed", reason=str(exc))
    summary = {"schemaVersion": 1, "qualification": "smoke-only", "performanceDecision": "not-assessed",
               "mode": plan["mode"], "manifestSha256": plan["manifestSha256"], "benchmarkDllSha256": binary_hash,
               "checkoutCommit": source_commit, "checkoutDirty": source_dirty,
               "selected": len(results), "results": results,
               "passed": sum(result["state"] == "passed" for result in results),
               "failed": sum(result["state"] == "failed" for result in results),
               "notRun": sum(result["state"] == "not-run" for result in results)}
    write_new(directory / "summary.json", summary)
    print(json.dumps(summary, indent=2))
    return 0 if summary["passed"] == summary["selected"] else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("allocation", "performance"), required=True)
    parser.add_argument("--feature-profile", action="append", required=True)
    parser.add_argument("--profile", type=str.lower, choices=("balanced",), default="balanced",
                        help="performance tuning (only Balanced in this smoke; not a feature profile)")
    parser.add_argument("--output", type=Path)
    parser.add_argument("--dotnet", default="dotnet", help="host with the .NET 10 runtime; a build is not implicit")
    args = parser.parse_args()
    try:
        plan_only = os.environ.get("SHARPLINK_MATRIX_PLAN_ONLY", "0")
        require(plan_only in ("0", "1"), "SHARPLINK_MATRIX_PLAN_ONLY must be 0 or 1")
        plan = make_plan(args)
        if plan_only == "1":
            print(json.dumps(plan, indent=2))
            return 0
        return run(args, plan)
    except (OSError, KeyError, TypeError, ValueError, subprocess.CalledProcessError) as exc:
        print(f"feature matrix: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
