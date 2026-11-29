#!/usr/bin/env python3
"""D03 diagnostics only: no-timing handshake, same-binary A/A, and sensitivity."""
import argparse
import json
import os
from pathlib import Path
import random
import statistics
import subprocess

from provenance import host_snapshot, read, require, runtime_config, sha

HERE = Path(__file__).resolve().parent
P = json.loads((HERE / "plan.json").read_text())


def verify_manifest(work, dotnet):
    m = read(work / "alc-manifest.json")
    if m["dotnet"] != {"path": str(dotnet), "sha256": sha(dotnet)}:
        raise RuntimeError("Wrong verified SDK launcher.")
    for name, digest in m["source"].items():
        if sha(HERE / name) != digest:
            raise RuntimeError(f"Harness changed: {name}")
    for name, digest in m["artifacts"].items():
        if sha(work / name) != digest:
            raise RuntimeError(f"Artifact changed: {name}")
    require(m["emittedRuntimeSwitches"] ==
            runtime_config(work/"host/bin/Host.runtimeconfig.json", P["runtime"]),
            "Emitted runtime switches changed.")
    return m


def interval(groups):
    rng = random.Random(P["bootstrapSeed"])
    def estimate(blocks):
        values = [p for g in blocks for p in g]
        return statistics.fmean(values), statistics.median(values)
    mean, median = estimate(groups)
    all_means, all_medians = [], []
    for _ in range(P["bootstrapResamples"]):
        # Cohorts are independently started and counterbalanced. Keep all
        # that cohort's complete pairs together to preserve serial correlation.
        a, b = estimate(rng.choices(groups, k=len(groups)))
        all_means.append(a)
        all_medians.append(b)
    def bounds(point, values):
        values.sort()
        return {"percent": point,
                "lowerOneSided95Percent": values[int(len(values) * .05)],
                "upperOneSided95Percent": values[int(len(values) * .95)]}
    return {"mean": bounds(mean, all_means), "median": bounds(median, all_medians),
            "pairs": sum(map(len, groups)), "cohorts": len(groups)}


def summarize(raw, phase, manifests, expected_host, expected_clock):
    modes = ("empty",) if phase == "sensitivity" else tuple(P["chunk"])
    pairs = P["injectionPairsPerEmptyCohort"] if phase == "sensitivity" else P["pairsPerCellPerCohort"]
    groups = {cell: {clock: [[] for _ in range(P["cohorts"])] for clock in ("wall","threadCpu")}
              for cell in modes}
    identity = {}
    seen = set()
    warm = set()
    done = set()
    for line in raw.read_text().splitlines():
        r = json.loads(line)
        c = r["cohort"]
        require(0 <= c < P['cohorts'] and r['phase'] == phase, "Hard protocol check failed (original line 70).")
        if r["kind"] == "identity":
            require(c not in identity and c not in done and r["runtime"] == P["runtime"],
                    "Missing exact runtime identity or duplicate cohort.")
            validate_identity(r, manifests, expected_host, expected_clock, control=True)
            identity[c] = r
            continue
        if r["kind"] == "end":
            require(c in identity and c not in done and r["host"] == identity[c]["host"],
                    "Boot, pinned core, cgroup or clock changed inside cohort.")
            done.add(c)
            continue
        cell = r["cell"]
        require(c in identity and c not in done and cell in modes, "Hard protocol check failed (original line 85).")
        frequency = identity[c]["frequency"]
        if r["kind"] == "warm":
            ident = (c, cell, r["Slot"])
            require(ident not in warm and r['Slot'] in ('base', 'other'), "Hard protocol check failed (original line 89).")
            require(r['Ops'] > 0 and r['Checksum'] == P['checksumPerOp'][cell] * r['Ops'], "Hard protocol check failed (original line 90).")
            require(r['WallTicks'] >= frequency * P['warmMsPerArmAndCell'] / 1000, "Hard protocol check failed (original line 91).")
            warm.add(ident)
            continue
        key = (c, cell, r["pair"])
        require(r['kind'] == 'pair' and key not in seen and (0 <= r['pair'] < pairs), "Hard protocol check failed (original line 95).")
        require({(c, cell, 'base'), (c, cell, 'other')} <= warm, "Hard protocol check failed (original line 96).")
        require(r['validDuration'], "Hard protocol check failed (original line 97).")
        seen.add(key)
        vals = {side: {"wall": 0, "cpu": 0, "ops": 0} for side in (False, True)}
        counts = {False:0, True:0}
        for i, s in enumerate(r["slices"]):
            require((s['Round'], s['Position']) == divmod(i, 4), "Hard protocol check failed (original line 102).")
            require(s['Other'] is ((i % 4 in (1, 2)) != ((s['Round'] + r['pair'] + c) % 2 == 1)), "Hard protocol check failed (original line 103).")
            require(s['Ops'] > 0 and s['Ops'] % P['chunk'][cell] == 0, "Hard protocol check failed (original line 104).")
            require(s['Checksum'] == P['checksumPerOp'][cell] * s['Ops'], "Hard protocol check failed (original line 105).")
            require(s['WallTicks'] >= frequency * P['sliceTargetMs'] / 1000 and s['ThreadCpuNs'] > 0, "Hard protocol check failed (original line 106).")
            require(s['ThreadCpuNs'] <= s['WallTicks'] * 1000000000.0 / frequency + 1000000.0, "Hard protocol check failed (original line 107).")
            counts[s["Other"]] += 1
            vals[s["Other"]]["wall"] += s["WallTicks"]
            vals[s["Other"]]["cpu"] += s["ThreadCpuNs"]
            vals[s["Other"]]["ops"] += s["Ops"]
        require(counts[False] == counts[True] and counts[False] % 2 == 0, "Hard protocol check failed (original line 112).")
        require((r['left'], r['right']) == (vals[False]['wall'], vals[True]['wall']), "Hard protocol check failed (original line 113).")
        for arm in vals.values():
            ms = arm["wall"] * 1000 / frequency
            require(P['minAggregateMsPerArm'] <= ms <= P['maxAggregateMsPerArm'], "Hard protocol check failed (original line 116).")
        def ratio(clock_key):
            old,new = vals[False],vals[True]
            return (new[clock_key]/new["ops"]/(old[clock_key]/old["ops"])-1)*100
        groups[cell]["wall"][c].append(ratio("wall"))
        groups[cell]["threadCpu"][c].append(ratio("cpu"))
    require(set(identity) == done and len(identity) == P['cohorts'] and len(warm) == P['cohorts'] * len(modes) * 2, "Hard protocol check failed (original line 122).")
    require(len(seen) == P['cohorts'] * len(modes) * pairs, "Hard protocol check failed (original line 123).")
    return {cell:{clock:interval(g) for clock,g in clocks.items()} for cell,clocks in groups.items()}


def gate(work, phase, results):
    bound = P["originalWallMedianLimitPercent"]
    if phase == "sensitivity":
        a = read(work/"aa-summary.json")["cells"]["empty"]["wall"]["median"]
        m = results["empty"]["wall"]["median"]
        return 1 <= m["percent"] <= 3 and m["lowerOneSided95Percent"] > max(0, a["upperOneSided95Percent"])
    return all(clocks["wall"]["median"]["upperOneSided95Percent"] <= bound and
               (phase != "aa" or clocks["wall"]["median"]["lowerOneSided95Percent"] >= -bound)
               for clocks in results.values())


def validate_identity(r, m, expected, clock=None, control=False):
    for side in ("baseIdentity", "comparisonIdentity"):
        values = r[side]
        require(len(values) >= 3 and bool(values[0]) and values[1] != "",
                f"Missing exact manifest/codec identity for {side}.")
        actual = {}
        for field in values[2:]:
            key, digest = field.split(":")
            require(key + ".bin" not in actual, f"Duplicate wire fixture in {side}: {key}.")
            actual[key + ".bin"] = digest
        require(actual == m["payloads"], f"Exact independently encoded payloads differ on {side}.")
    require(r["baseIdentity"][0] == r["comparisonIdentity"][0],
            "True generated codec name differs across arms.")
    require((r["baseIdentity"][1] == r["comparisonIdentity"][1]) == control,
            "Wrong same-binary control or exact distinct artifact identity.")
    actual = r["host"]
    require(actual["BootId"] == expected["bootId"] and actual["Cgroup"] == expected["cgroupMembership"] and
            actual["Core"] == expected["pin"] and actual["Affinity"] == str(expected["pin"]),
            "Worker boot, exact Linux cgroup or observed CPU pin differs from launcher.")
    require(r["frequency"] == actual["StopwatchHz"] and actual["StopwatchHz"] > 0 and
            actual["StopwatchHighResolution"] is True and actual["MonotonicResolutionNs"] > 0 and
            actual["ThreadClockResolutionNs"] > 0, "Wrong or unavailable observed clock identity.")
    if clock is not None:
        require(actual == clock, "Observed .NET boot/pin/clock identity differs from no-timing preflight.")


def prior_receipt(work, phase, manifest, host):
    path = work/f"{phase}-summary.json"
    x = read(path)
    require(x["valid"] and x["phase"] == phase and x["manifestSha256"] == sha(manifest) and
            x["rawSha256"] == sha(work/f"{phase}-raw.jsonl") and
            x["hostLogSha256"] == sha(work/f"{phase}-host.jsonl") and x["hostIdentity"] == host,
            f"Prior {phase} receipt does not match this boot, pin, cgroup, clock or manifest.")
    return x


def main():
    ap=argparse.ArgumentParser(description=__doc__)
    ap.add_argument("phase", choices=["check","aa","sensitivity"])
    ap.add_argument("--dotnet", type=Path, required=True)
    ap.add_argument("--work", type=Path, required=True)
    ap.add_argument("--cpu", type=int, required=True)
    a=ap.parse_args()
    work, dotnet = a.work.resolve(strict=True), a.dotnet.resolve(strict=True)
    require(os.getenv("D03_V3_DIAGNOSTICS_AUTHORIZED") == "1",
            "Requires actual approval for a diagnostic on the selected host; this flag reserves nothing.")
    first = host_snapshot(a.cpu)
    stable = first["identity"]
    verify_manifest(work,dotnet)
    manifest = work/"alc-manifest.json"
    original = read(work/"exact-v2-manifest.json")
    previous = None if a.phase == "check" else prior_receipt(work, "check", manifest, stable)
    if a.phase == "sensitivity":
        prior_receipt(work, "aa", manifest, stable)
    raw=work/f"{a.phase}-raw.jsonl"
    hosts=work/f"{a.phase}-host.jsonl"
    env={k:v for k,v in os.environ.items() if not k.lower().startswith(("dotnet_","complus_","coreclr_"))}
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    timeout=P["cohortTimeoutSeconds"][a.phase]
    require(type(timeout) is int and 0 < timeout <= 240, "Unbounded or invalid cohort timeout.")
    with raw.open("x") as stream, hosts.open("x") as snapshots:
        for c in range(1 if a.phase=="check" else P["cohorts"]):
            other = "candidate" if a.phase == "check" else "base"
            with (work/f"{a.phase}-cohort-{c}-stderr.log").open("x") as err:
                before = host_snapshot(a.cpu)
                snapshots.write(json.dumps(dict(before, cohort=c, point="start")) + "\n")
                snapshots.flush()
                require(before["identity"] == stable, "Launcher host/pin/governor/cgroup changed before cohort.")
                try:
                    subprocess.run(["taskset","-c",str(a.cpu),dotnet,work/"host/bin/Host.dll",a.phase,
                                    work/"base/bin/SharpLink.Benchmarks.dll",
                                    work/other/"bin/SharpLink.Benchmarks.dll",work/"common",work/"wire",str(c),
                                    str(a.cpu)], check=True, timeout=timeout, stdin=subprocess.DEVNULL,
                                   stdout=stream,stderr=err,env=env)
                finally:
                    after = host_snapshot(a.cpu)
                    snapshots.write(json.dumps(dict(after, cohort=c, point="end")) + "\n")
                    snapshots.flush()
                require(after["identity"] == stable, "Launcher host/pin/governor/cgroup changed during cohort.")
            print(f"{a.phase}: completed diagnostic load/warm cohort {c + 1}",flush=True)

    if a.phase=="check":
        rows = [json.loads(line) for line in raw.read_text().splitlines()]
        require(len(rows) == 2 and [r["kind"] for r in rows]==["identity","end"],
                "No-timing phase emitted unexpected timing/work row or did not complete.")
        item, end = rows
        require(item["runtime"] == P["runtime"] and item["phase"] == end["phase"] == "check" and
                item["cohort"] == end["cohort"] == 0 and item["host"] == end["host"],
                "No-timing handshake mismatches runtime, cohort or pin/clock.")
        validate_identity(item, original, stable)
        result={"pass":True, "workerClockIdentity":item["host"], "timedSampleCount":0}
    else:
        results=summarize(raw,a.phase,original,stable,previous["workerClockIdentity"])
        result={"pass":gate(work,a.phase,results),"cells":results,
                "workerClockIdentity":previous["workerClockIdentity"]}
    result.update(phase=a.phase, valid=True, rawSha256=sha(raw), hostLogSha256=sha(hosts),
                  manifestSha256=sha(manifest),hostIdentity=stable,
                  status="DIAGNOSTIC_ONLY",candidateTimingAuthorized=False)
    with (work/f"{a.phase}-summary.json").open("x") as output:
        output.write(json.dumps(result,indent=2)+"\n")
    print(json.dumps(result,indent=2))
    if not result["pass"]:
        print("Valid but not precise/distinguishable; preserve evidence. No candidate timing exists.")


if __name__=="__main__":
    main()
