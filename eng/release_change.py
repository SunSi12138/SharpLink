"""Check RFC-512 observer obligations and returned receipts against the pinned matrix arguments."""

import re


def require(condition, message):
    if not condition:
        raise ValueError(message)


def change_id(value):
    return isinstance(value, str) and re.fullmatch("[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", value) \
        and value != "00000000-0000-0000-0000-000000000000"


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


def matrix_arguments(test):
    method, name = test["methodName"], test["displayName"]
    require(name.startswith(method + "(") and name.endswith(")"), f"Invalid matrix row {name}")
    return name[len(method) + 1:-1].split(", ")


def expected_observers(test):
    # Only these three matrix methods have conditional observer coverage.
    # The enclosing change matrix pins the complete UID/display-name mapping.
    method = test["methodName"]
    if method in DRAIN_METHODS:
        return 1
    if method not in ("FinishRolloutAtPublicationBarrier",
                      "InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection",
                      "CoordinatedPromotionAtPublicationBarrier"):
        return 0
    args = matrix_arguments(test)
    if method == "FinishRolloutAtPublicationBarrier":
        _, _, phase, event, condition, _ = args
        # A can follow B's earlier weight update only with the implicit condition.
        return int(phase in ("published", "draining")
                   or (phase, event, condition) == ("before", "writer", "implicit"))
    if method == "InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection":
        _, _, condition, phase, event = args
        # A later replacement or a same-direction B displaces the held stream.
        return int(phase in ("published", "draining") or event == "same"
                   or (phase, event, condition) == ("before", "opposite", "implicit"))
    _, _, phase, event = args
    # A committed local promotion can precede remote commitment. An earlier B
    # discards the local candidate, while B at approval changes only weight.
    if phase == "draining" or (phase, event) == ("published", "writer"):
        return 2
    return int(phase == "published" or (phase, event) == ("before", "writer"))


def check_approval(test, events, steps):
    uid = test["id"]
    before = events[steps.index("before")]["Data"]
    _, _, phase, interruption = matrix_arguments(test)
    require(before.get("phase") == phase and before.get("interruption") == interruption,
            f"Wrong promotion phase for {uid}")
    expected = int(phase != "before")
    require(steps.count("settled") == 1 and steps.count("approval") == steps.count("approved") == expected,
            f"Incomplete approval for {uid}")
    if expected:
        require(steps.count("local") == steps.count("remote") == 1
                and steps.index("approval") < steps.index("approved") < steps.index("settled"),
                f"Out-of-order approval for {uid}")
        data = {e["Step"]: e["Data"] for e in events}
        offer = data["approval"]
        require(isinstance(offer, dict) and change_id(offer.get("OperationId"))
                and {k: offer.get(k) for k in ("PublisherEpoch", "RegistrationId", "Revision")} == data["local"]
                and data["approved"] == data["remote"] and isinstance(data["remote"], dict),
                f"Wrong promotion proposal or responder for {uid}")


def check_returned_change(test, events, steps, receipt):
    # Called for DRAIN_METHODS after change_journal validates IDs, stamps and
    # per-operation contract lists. The matrix pins the argument strings.
    method, uid = test["methodName"], test["id"]
    args = matrix_arguments(test)

    def one(key):
        require(steps.count(key) == 1, f"Expected one {key} for {uid}")
        return events[steps.index(key)]["Data"]

    before = one("before")
    require(isinstance(before, dict) and set(before) == {"PublisherEpoch", "RegistrationId", "Revision"}, f"Missing owner for {uid}")
    stamp = receipt["RevisionStamp"]
    delta = 2 if method.startswith("TargetWriters") else 1
    require(stamp == dict(before, Revision=before["Revision"] + delta), f"Wrong publication owner or revision for {uid}")

    def same(data, expected):
        # Retirement snapshots can evolve even when the identity is unchanged.
        require(isinstance(data, dict) and all(data.get(key) == expected[key]
                for key in ("OperationId", "RevisionStamp", "AffectedContracts")), f"Wrong returned receipt for {uid}")

    def other(key, expected_stamp):
        data = one(key)
        require(isinstance(data, dict) and data.get("RevisionStamp") == expected_stamp
                and "AffectedContracts" in data and data.get("OperationId") != receipt["OperationId"],
                f"Wrong {key} owner or operation for {uid}")
        return data

    # The group's creation returns a bare stamp before the operation under test.
    cut = steps.index("before")
    results = [(i, step, events[i]["Data"]) for i, step in enumerate(steps) if step in ("directResult", "tryResult")]
    if method.startswith("Group"):
        require(results and results[0][0] < cut and results[0][1:] == ("directResult", dict(before, Revision=1)),
                f"Wrong group creation for {uid}")
        results = results[1:]
    if not method.startswith("Target"):
        original = other("original", before)
        next_removal = method.startswith("GroupReplacement") or (
            method.startswith("SingleServiceChange") and args[0] != "remove")
        require(one("after").get("Revision") == stamp["Revision"] + int(next_removal), f"Wrong final revision for {uid}")

    use_try = args[-1]
    returned = "Disposal" not in method
    following = dict(stamp, Revision=stamp["Revision"] + 1)
    if method.startswith("SingleServiceChange"):
        operation, use_try, _, _, race = args
        require(steps.count("stopWithdrawal") == int(operation != "remove" and race == "stop"),
                f"Wrong service withdrawal path for {uid}")
        same(one("writerA"), receipt)
        if operation == "remove":
            same(one("finalWithdrawal"), receipt)
        else:
            final = other("finalWithdrawal", following)
            if race == "stop":
                same(one("stopWithdrawal"), final)
    elif method.startswith("GroupReplacement"):
        _, race, _, single, use_try = args
        require(len(receipt["AffectedContracts"]) == (1 if single == "True" else 2), f"Wrong replacement for {uid}")
        final = other("withdrawal", following)
        same(one("current"), final if race == "stop" else receipt)
    elif method.startswith(("GroupWithdrawal", "GroupDisposal")):
        phase, race = args[:2]
        early = phase in ("before", "gate")
        retry = early and race == "cancel"
        returned = returned and (not early or (phase == "before" and args[2] == "omitted" and not retry))
        require(steps.count("published") == int(not early) and steps.count("retry") == int(retry),
                f"Wrong group withdrawal path for {uid}")
        same(one("current"), original if retry else receipt)
        if retry:
            same(one("retry"), receipt)
        if not early:
            same(one("published"), receipt)
        if early and race == "writer":
            winner = one("writerB")
            require(isinstance(winner, dict) and winner.get("IsCompletedSuccessfully") is True
                    and winner.get("MatchedReceipt") == receipt["OperationId"],
                    f"Wrong winning withdrawal for {uid}")
    elif method.startswith(("SingleServiceDisposal", "TargetDisposal")):
        phase, race = args
        if race == "writer":
            service = method.startswith("SingleService")
            result = one("writerBReceipt" if service else "writerB")
            if phase in ("before", "prepared"):
                same(result, receipt)
            else:
                require(result is None if service else isinstance(result, dict) and result.get("Succeeded") is False
                        and "OperationId" not in result, f"Unexpected competing receipt for {uid}")
    elif method.startswith("TargetWriters"):
        other("writerB", dict(before, Revision=before["Revision"] + 1))
        require(one("after") == stamp, f"Wrong implicit target owner for {uid}")
    else:
        operation, race = args[0], args[-2]
        pool = method.startswith("TargetPool")
        reused = pool and operation.startswith("remove")
        active = one("active") if pool else stamp
        if reused:
            require(isinstance(active, dict) and active.get("RegistrationId") != before["RegistrationId"]
                    and active == dict(before, RegistrationId=active.get("RegistrationId")), f"Wrong successor for {uid}")
        else:
            require(active == stamp, f"Wrong active target for {uid}")
        current = active
        shutdown = race == "stop" and (pool or not operation.startswith("remove"))
        require(steps.count("withdrawal") == int(shutdown), f"Wrong target withdrawal path for {uid}")
        if shutdown:
            current = dict(active, Revision=active["Revision"] + 1)
            other("withdrawal", current)
        require((not pool or one("current") == current) and one("after") == (stamp if reused else current),
                f"Wrong target after publication for {uid}")

    require(len(results) == int(returned), f"Wrong number of returned receipts for {uid}")
    if returned:
        index, step, data = results[0]
        require(index > cut and use_try in ("True", "False")
                and step == ("tryResult" if use_try == "True" else "directResult"), f"Wrong return path for {uid}")
        same(data, receipt)


def check_change_drains(test, events, steps):
    uid = test["id"]
    method = test["methodName"]
    total = steps.count("observersStarting")
    require(total == expected_observers(test), f"Unexpected observer count for {uid}")
    if method == "CoordinatedPromotionAtPublicationBarrier":
        check_approval(test, events, steps)
    if method in DRAIN_METHODS:
        label, count = DRAIN_METHODS[method]
        require(total == 1 and all(steps.count(key) == 1 for key in ("held", "released", label))
                and max(steps.index("held"), steps.index("observersStarting")) < steps.index("released"),
                f"Missing or reversed retirement observations for {uid}")
        held = events[steps.index("held")]["Data"]
        require(isinstance(held, dict), f"Missing held state for {uid}")
        if method.startswith(("GroupWithdrawal", "GroupDisposal")):
            require(all(type(held.get(k)) is int and held[k] > 0 for k in ("Primary", "Candidate", "Services"))
                    and held["Primary"] != held["Candidate"] and held["Services"] == 4
                    and steps.count("withdrawalHeld") == 1, f"Missing held generations for {uid}")
            held = events[steps.index("withdrawalHeld")]["Data"]
        require(isinstance(held, dict) and held.get("ReferencesReleased") is False and "Status" in held,
                f"Missing held retirement for {uid}")
        receipt = events[steps.index(label)]["Data"]
        require(isinstance(receipt, dict) and "OperationId" in receipt and "AffectedContracts" in receipt
                and (len(receipt["AffectedContracts"]) in (1, 2) if count is None
                     else len(receipt["AffectedContracts"]) == count), f"Missing {label} receipt for {uid}")
        check_returned_change(test, events, steps, receipt)
        if method == "SingleServiceChangeKeepsTheCommittedReceipt":
            require(steps.count("writerA") == 1 and steps.count("observersCanceled") == 1
                    and steps.index("held") < steps.index("observersStarting") < steps.index("observersCanceled")
                    < steps.index("released"), f"Inconsistent service retirement for {uid}")
    elif method in ("FinishRolloutAtPublicationBarrier",
                    "InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection",
                    "CoordinatedPromotionAtPublicationBarrier"):
        obligation = {"FinishRolloutAtPublicationBarrier": "writerA",
                      "InterceptorReplacementKeepsOneSharedRevisionAndRetiresOnlyItsDirection": "released",
                      "CoordinatedPromotionAtPublicationBarrier": "generationReleased"}[method]
        require(total == steps.count(obligation), f"Missing observer pair for {uid}")

    markers = ("observersStarting", "waitCancelled", "drainCancelled")
    require([s for s in steps if s in markers] == list(markers) * total,
            f"Missing or reordered observer results for {uid}")
    if not total:
        return
    release = {"FinishRolloutAtPublicationBarrier": "displacedReleased",
               "CoordinatedPromotionAtPublicationBarrier": "generationReleased"}.get(method, "released")
    # Other threads can write unrelated observations while either wait is pending.
    sequence = [(e["Step"], e["Data"]) for e in events if e["Step"] in (*markers, release)]
    require([s for s, _ in sequence] == [*markers, release] * total, f"Out-of-order release for {uid}")
    for i in range(0, len(sequence), 4):
        held, wait, drain, final = [data for _, data in sequence[i:i+4]]
        require(isinstance(held, dict) and held.get("ReferencesReleased") is False and "Status" in held
                and isinstance(wait, dict) and wait.get("IsCanceled") is True and wait.get("GraceCompleted") is False
                and isinstance(drain, dict) and drain.get("IsCanceled") is True
                and drain.get("ReferencesReleased") is False, f"Observer cancellation disturbed retirement for {uid}")
        if method.startswith("InterceptorReplacement") and isinstance(final, dict):
            final = final.get("Retirement")
        require(isinstance(final, dict) and final.get("ReferencesReleased") is True
                and final.get("RemainingCalls") == final.get("RemainingStreams") == 0
                and final.get("Status") == "RanToCompletion", f"Missing final release for {uid}")
    pending = None
    for event in events:
        step, data = event["Step"], event["Data"]
        if step == "observersStarting":
            pending = []
        elif pending is not None:
            if step == "expectedError":
                pending.append(data["Cancelled"])
            elif step in ("waitCancelled", "drainCancelled"):
                require(pending == [True], f"Missing observer cancellation for {uid}")
                pending = [] if step == "waitCancelled" else None
