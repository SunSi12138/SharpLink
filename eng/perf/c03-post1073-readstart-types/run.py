#!/usr/bin/env python3
"""ReadStart type evidence, on exact merged #1073; no shipping source changes."""
import argparse
import collections
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
PRIOR_DRIVER = HERE.parent / "c03-post1073-residual-ownership" / "run.py"
spec = importlib.util.spec_from_file_location("c03_ownership_driver", PRIOR_DRIVER)
if spec is None or spec.loader is None:
    raise RuntimeError("cannot load the pinned ownership driver")
ownership = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = ownership
spec.loader.exec_module(ownership)
from c03_ownership_driver import BASE, POOL, WRITER, TRANSPORT, RUNTIME_PROJECT, PROBE, REPEATS, stable, git, run, digest, edit

IDENTITY = Path("src/SharpLink.Runtime/C03ReadIdentity.cs")
CALIBRATION = Path("test/SharpLink.Benchmarks/C03ReadStartCalibration.cs")
PROGRAM = Path("test/SharpLink.Benchmarks/Program.cs")
PREVIOUS = "28227904321661e607bb4a6f805df4e9a0d3078a"


def put(root, source, target):
    path = root / target
    if path.exists():
        raise RuntimeError("unexpected overlay path collision: " + str(target))
    path.write_bytes(source.read_bytes())
    subprocess.run(["git", "add", "-N", str(target)], cwd=root, check=True)


def overlay_calibration(root):
    put(root, HERE / "C03ReadIdentity.cs", IDENTITY)
    put(root, HERE / "C03ReadStartCalibration.cs", CALIBRATION)
    edit(root, RUNTIME_PROJECT, [
        ('      <InternalsVisibleTo Include="SharpLink.UnitTests" />',
         '      <InternalsVisibleTo Include="SharpLink.UnitTests" />\n      <InternalsVisibleTo Include="SharpLink.Benchmarks" />'),
    ])
    edit(root, PROGRAM, [
        ("    public static async Task Main(string[] args)\n    {",
         """    public static async Task Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--c03-readstart-calibration")
        {
            C03ReadStartCalibration.Run(args[1]);
            return;
        }"""),
    ])
    return {str(x) for x in (IDENTITY, CALIBRATION, PROGRAM, RUNTIME_PROJECT)}


def overlay_rpc(root):
    stable.overlay(root)
    ownership.instrument(root, inventory=False)
    put(root, HERE / "C03ReadIdentity.cs", IDENTITY)
    # Prior counters remain exactly as they were. The new identity fields are
    # attached outside the exact current-thread byte measurement. No object
    # is boxed merely to retrieve the read ValueTask's backing reference.
    edit(root, PROBE, [
        ("long Ordinal, long Timestamp, string Site, long Bytes, bool CompletedSynchronously);",
         "long Ordinal, long Timestamp, string Site, long Bytes, bool CompletedSynchronously, C03ReadWitness? Witness);"),
        ("    internal void Record(string site, long bytes, bool completed)",
         "    internal readonly C03ReadIdentityTracker Identity = new();\n\n    internal void Record(string site, long bytes, bool completed, C03ReadWitness? witness = null)"),
        ("_events.Add(new(ordinal, Stopwatch.GetTimestamp(), site, bytes, completed));",
         "_events.Add(new(ordinal, Stopwatch.GetTimestamp(), site, bytes, completed, witness));"),
    ])
    edit(root, TRANSPORT, [
        ("""            var beforeRead = GC.GetAllocatedBytesForCurrentThread();
            read = inner.ReadAsync(cancellationToken);
            var readBytes = GC.GetAllocatedBytesForCurrentThread() - beforeRead;
            if (readBytes > 0)
                _c03Read.Record("ReadStart", readBytes, read.IsCompletedSuccessfully);""",
         """            var identityBefore = C03ReadIdentity.CaptureBefore(inner, cancellationToken);
            var beforeRead = GC.GetAllocatedBytesForCurrentThread();
            read = inner.ReadAsync(cancellationToken);
            var readBytes = GC.GetAllocatedBytesForCurrentThread() - beforeRead;
            var source = _c03Read.Identity.Observe(read);
            if (readBytes > 0)
                _c03Read.Record("ReadStart", readBytes, read.IsCompletedSuccessfully,
                    C03ReadIdentity.Describe(inner, cancellationToken, identityBefore, source));"""),
    ])
    return {str(x) for x in (*stable.HARNESS_FILES, POOL, WRITER, TRANSPORT, RUNTIME_PROJECT, PROBE, IDENTITY)}


def read_rows(report):
    events = []
    for window in report["windows"]:
        if window["kind"] != "rpc":
            continue
        for peer, read in window["read"].items():
            for event in read["events"]:
                witness = event.get("witness")
                if event["site"] == "ReadStart":
                    if witness is None or not witness["identityTrackingComplete"]:
                        raise RuntimeError("missing exact read-start identity receipt")
                elif witness is not None:
                    raise RuntimeError("ReadAwaitStart cannot have an inner-source witness")
                events.append(dict(event, peer=peer, windowOrdinal=window["ordinal"]))
    return events


def node_candidate(witness, source):
    n = witness[source]
    return (n["sameSource"] and n["sameRegistrations"] and n["freeListWasEmpty"]
            and n["activeHeadChanged"] and not n["activeHeadWasPriorFreeHead"]
            and n["headNextWasPriorHead"]
            and n["activeHeadType"] == "System.Threading.CancellationTokenSource+CallbackNode")


def classify(event):
    w = event["witness"]
    if event["site"] != "ReadStart":
        return "OUTER_AWAIT_SCOPE"
    if event["bytes"] == 216 and w["returnedSourceType"] is not None:
        if ("StateMachineBox" in w["returnedSourceType"] and
                "StreamPipeReader" in w["returnedSourceType"] and w["firstSourceObservationOnReader"]):
            return "BOX_SIGNATURE_FIRST_ON_READER"
    if event["bytes"] == 80:
        external = node_candidate(w, "external") and w["external"]["callbackStateIsReader"]
        inner = node_candidate(w, "internal")
        if external and inner:
            return "AMBIGUOUS_BOTH_NODE_WITNESSES"
        if external:
            return "EXTERNAL_NODE_SIGNATURE"
        if inner:
            return "INTERNAL_NODE_SIGNATURE"
    return "UNRESOLVED"


def summarize_identity(raw, pending):
    result = ownership.summarize(raw, "rare", pending)
    events = read_rows(result)
    expected = sum(result["totals"][name]["allocatingScopes"] for name in ("clientRead", "serverRead"))
    if len(events) != expected:
        raise RuntimeError("read scope count mismatch")
    for e in events:
        e["identityClassification"] = classify(e)
    histogram = collections.Counter((e["peer"], e["site"], e["bytes"], e["identityClassification"])
                                    for e in events)
    result["identity"] = {
        "status": "OBSERVATIONAL_NOT_EXACT_TYPE_ATTRIBUTION",
        "rpcReadAllocatingScopes": len(events),
        "histogram": [{"peer": k[0], "site": k[1], "bytes": k[2], "classification": k[3], "count": v}
                      for k, v in sorted(histogram.items())],
        "events": events,
    }
    return result


def configure_affinity():
    allowed = sorted(os.sched_getaffinity(0))
    cores = {}
    for cpu in allowed:
        topology = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        if (topology / "physical_package_id").exists() and (topology / "core_id").exists():
            cores.setdefault(((topology / "physical_package_id").read_text().strip(),
                              (topology / "core_id").read_text().strip()), cpu)
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    os.sched_setaffinity(0, chosen)
    return {"available": allowed, "used": chosen, "distinctPhysicalCores": len(cores) >= 4}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", required=True, choices=("calibration", "pending-timed", "sync-timed"))
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("expected clean evidence branch on frozen base")
    for path in ("src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json",
                 "eng/perf/c03-post1073-residual-ownership",
                 "eng/perf/c03-callstate-pool-contended-retry"):
        expected = PREVIOUS if path.startswith("eng/") else BASE
        if git(root, "rev-parse", f"{expected}:{path}") != git(root, "rev-parse", f"{head}:{path}"):
            raise RuntimeError("shipping, benchmark or reused evidence driver drift: " + path)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    report = {"base": BASE, "evidence": head, "priorEvidence": PREVIOUS,
              "mode": args.mode, "status": "INCOMPLETE",
              "affinity": configure_affinity(), "sourceHashes": {
                  name: digest(HERE / name)
                  for name in ("run.py", "C03ReadIdentity.cs", "C03ReadStartCalibration.cs")}}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    stable.PENDING_REPEATS = stable.SYNC_REPEATS = REPEATS
    stable.WARMUP = 32768
    stable.host_receipt(out, "before")
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    with tempfile.TemporaryDirectory(prefix="c03-readstart-identity-") as tmp:
        source = Path(tmp) / "source"
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(source), BASE], cwd=root, check=True)
            calibration = args.mode == "calibration"
            expected = overlay_calibration(source) if calibration else overlay_rpc(source)
            if set(git(source, "diff", "--name-only").splitlines()) != expected:
                raise RuntimeError("unexpected temporary overlay")
            patch = out / "overlay.diff"
            patch.write_text(git(source, "diff") + "\n")
            report["overlaySha256"] = digest(patch)
            save()
            build = out / "build.log"
            try:
                run(["dotnet", "build", str(stable.PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"],
                    source, build, env)
            except subprocess.CalledProcessError:
                print(build.read_text(errors="replace")[-20000:], flush=True)
                raise
            report["binaries"] = {f.name: digest(f) for f in (source / stable.BIN).glob("SharpLink*.dll")}
            pipeline = source / stable.BIN / "System.IO.Pipelines.dll"
            if pipeline.exists():
                report["binaries"]["System.IO.Pipelines.dll"] = digest(pipeline)
            save()
            receipt = out / "receipt.json"
            command = ["dotnet", str(stable.DLL)]
            if calibration:
                command += ["--c03-readstart-calibration", str(receipt)]
            else:
                command += ["--rpc-allocation-baseline", "--profile", args.mode, "--concurrency", "8",
                            "--per-worker", str(stable.PER_WORKER), "--repeats", str(REPEATS),
                            "--meter", "off", "--output", str(receipt)]
            log = out / "run.log"
            with log.open("w") as f:
                completed = subprocess.run(command, cwd=source, env=env, stdout=f, stderr=subprocess.STDOUT)
            report["exitCode"] = completed.returncode
            if not receipt.exists():
                print(log.read_text(errors="replace")[-16000:], flush=True)
                raise RuntimeError("missing diagnostic receipt")
            report["receiptSha256"] = digest(receipt)
            raw = json.loads(receipt.read_text())
            if calibration:
                box_counts = collections.Counter((row["bytes"], row["firstObservation"], row["pending"])
                                                 for row in raw["boxRows"])
                node_counts = collections.Counter((row["scenario"], row["bytes"], row["sameBox"])
                                                  for row in raw["nodeRows"])
                data = {k: v for k, v in raw.items() if not k.endswith("Rows")}
                data["boxHistogram"] = [{"bytes": k[0], "first": k[1], "pending": k[2], "count": v}
                                        for k, v in sorted(box_counts.items())]
                data["nodeHistogram"] = [{"scenario": k[0], "bytes": k[1], "sameBox": k[2], "count": v}
                                         for k, v in sorted(node_counts.items())]
                data["sequentialAllocatingScopes"] = sum(row["bytes"] != 0 for row in raw["sequentialRows"])
                report["result"] = data
                report["status"] = raw["status"]
                save()
                print("Calibration", json.dumps(data), flush=True)
                return 0 if completed.returncode == 0 and raw["status"] == "CALIBRATED_SIGNATURES" else 2
            if completed.returncode:
                print(log.read_text(errors="replace")[-16000:], flush=True)
                raise RuntimeError("RPC correctness receipt failed")
            result = summarize_identity(raw, args.mode == "pending-timed")
            report["result"] = result
            report["status"] = result["identity"]["status"]
            save()
            print("Identity", json.dumps(result["identity"]), flush=True)
            print("Raw", json.dumps(result["raw"]), flush=True)
            return 0
        finally:
            stable.host_receipt(out, "after")
            if source.exists():
                subprocess.run(["git", "worktree", "remove", "--force", str(source)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
