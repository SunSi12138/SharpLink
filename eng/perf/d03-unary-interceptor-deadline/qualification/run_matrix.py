#!/usr/bin/env python3
"""Frozen-R8 cross-transport/runtimes qualification; preserve every receipt."""
import argparse
import array
import json
import math
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import run_paired as paired

PIN = "213a4fce10d20f5b0af06127633b816e22d96bbb"
R7_PIN = "3eaae508dc5f736134af3e09c7bd31621e29f249"
SOURCE = Path("test/SharpLink.Benchmarks")
HARNESS = Path("test/SharpLink.R7Qualification")
INPUTS = ("RpcAllocationBaselineFixture.cs", "RpcAllocationBaselineWorkers.cs", "RpcAllocationMeterWitness.cs")
TOTAL = 65_536
TAIL_BAND = 0.10

def overlay(directory, qualification):
    paired.MODE = "interceptor"
    paired.overlay(directory, review_warmup=False)
    harness = directory / HARNESS
    harness.mkdir()
    shutil.copyfile(qualification / "Qualification.csproj", harness / "Qualification.csproj")
    shutil.copyfile(qualification / "QualificationProgram.cs", harness / "QualificationProgram.cs")
    for name in INPUTS:
        shutil.copyfile(directory / SOURCE / name, harness / name)
    fixture = harness / INPUTS[0]
    c = fixture.read_text()
    for old, new in (
        ("using System.Reflection;", "using System.Runtime.CompilerServices;"),
        ("""        _registry = typeof(SharpLinkServer).GetField(
                "_connectionRegistry", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(server) as ServerConnectionRegistry
            ?? throw new InvalidOperationException("Cannot resolve the server connection registry.");""",
         "        _registry = GetRegistry(server);"),
        ("    internal IRpcAllocationBaseline Rpc { get; }",
         """    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_connectionRegistry")]
    private static extern ref ServerConnectionRegistry GetRegistry(SharpLinkServer server);

    internal IRpcAllocationBaseline Rpc { get; }"""),
        ("int concurrency, bool suspendHandler, bool timed)", "int concurrency, bool suspendHandler, bool timed, bool sharedMemory)"),
        ("""        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseTcp(0, IPAddress.Loopback)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));""",
         """        var memoryName = $"sharplink-r7-{Guid.NewGuid():N}";
        var serverBuilder = SharpLinkServerBuilder.Create()
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        if (sharedMemory) serverBuilder.UseSharedMemory(memoryName);
        else serverBuilder.UseTcp(0, IPAddress.Loopback);"""),
        ("""        var port = ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port;
        var clientBuilder = SharpClientBuilder.Create()
            .UseTcp(IPAddress.Loopback.ToString(), port)
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));""",
         """        var clientBuilder = SharpClientBuilder.Create()
            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));
        if (sharedMemory) clientBuilder.UseSharedMemory(memoryName);
        else clientBuilder.UseTcp(IPAddress.Loopback.ToString(),
            ((IPEndPoint)serverBuilder.Transport!.LocalEndPoint!).Port);"""),
        ("""            var rpc = await BenchmarkEnvironment.PrepareServiceAsync<IRpcAllocationBaseline>(
                client, startup.Token).ConfigureAwait(false);""",
         """            var proxy = client.CreateProxy<IRpcAllocationBaseline>();
            await proxy.PrepareAsync(TimeSpan.FromSeconds(10), startup.Token).ConfigureAwait(false);
            var rpc = proxy.Service;"""),
    ):
        c = paired.edit_once(c, old, new)
    fixture.write_text(c)
    # The dynamic registration loader intentionally rejects NativeAOT. Both
    # arms use the existing statically registered generated manifest catalog
    # at setup, including Meter Off. All original metric identity/count and
    # reference-identity assertions remain unchanged.
    witness = harness / INPUTS[2]
    c = paired.edit_once(witness.read_text(),
        """        var load = SharpLinkAssemblyManifestLoader.TryLoad(typeof(IRpcAllocationBaseline).Assembly, out var manifest);
        if (!load.Succeeded)
            throw new InvalidOperationException("Cannot resolve the prepared RPC metric identity.");
        var contract = manifest!.Contracts.Single(c => c.ContractType == typeof(IRpcAllocationBaseline));""",
        """        var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
            .Single(m => ReferenceEquals(m.OwnerAssembly, typeof(IRpcAllocationBaseline).Assembly));
        var contract = manifest.Contracts.Single(c => c.ContractType == typeof(IRpcAllocationBaseline));""")
    witness.write_text(c)
    worker = harness / INPUTS[1]
    c = worker.read_text()
    for old, new in (
        ("using System;", "using System;\nusing System.Diagnostics;"),
        ("RpcAllocationBaselineWorkers(IRpcAllocationBaseline rpc, int concurrency)",
         "RpcAllocationBaselineWorkers(IRpcAllocationBaseline rpc, int concurrency, int latencyCapacity)"),
        ("new Worker(rpc, index, _parked)", "new Worker(rpc, index, _parked, latencyCapacity)"),
        ("RunWindow(int perWorker, bool invokeRpc)", "RunWindow(int perWorker, bool invokeRpc, bool recordLatency)"),
        ("worker.Start(perWorker, invokeRpc);", "worker.Start(perWorker, invokeRpc, recordLatency);"),
        ("    public async ValueTask DisposeAsync()", """    internal long[] CopyLatencyTicks(int perWorker)
    {
        if (!_atBoundary) throw new InvalidOperationException("workers not parked");
        var samples = new long[checked(_workers.Length * perWorker)];
        for (var i = 0; i < _workers.Length; i++)
            Array.Copy(_workers[i].LatencyTicks, 0, samples, i * perWorker, perWorker);
        return samples;
    }

    public async ValueTask DisposeAsync()"""),
        ("        private bool _invokeRpc;", """        private bool _invokeRpc;
        private bool _recordLatency;
        internal long[] LatencyTicks { get; }"""),
        ("Worker(IRpcAllocationBaseline rpc, int slot, CountdownEvent parked)",
         "Worker(IRpcAllocationBaseline rpc, int slot, CountdownEvent parked, int latencyCapacity)"),
        ("            _signal = new(parked);", "            _signal = new(parked);\n            LatencyTicks = new long[latencyCapacity];"),
        ("Start(int iterations, bool invokeRpc)", "Start(int iterations, bool invokeRpc, bool recordLatency)"),
        ("            (_iterations, _invokeRpc) = (iterations, invokeRpc);",
         "            (_iterations, _invokeRpc, _recordLatency) = (iterations, invokeRpc, recordLatency);"),
        ("                            var result = rpc.AddAsync(slot, i);",
         "                            var start = _recordLatency ? Stopwatch.GetTimestamp() : 0;\n                            var result = rpc.AddAsync(slot, i);"),
        ("""                                throw new InvalidOperationException("The generated call returned an incorrect result.");""",
         """                                throw new InvalidOperationException("The generated call returned an incorrect result.");
                            if (_recordLatency) LatencyTicks[i] = Stopwatch.GetTimestamp() - start;"""),
    ):
        c = paired.edit_once(c, old, new)
    worker.write_text(c)
    return {p.name: paired.digest(p) for p in sorted(harness.iterdir())}

def collect(raw, args, revision, profile, meter):
    if (raw["status"] != "VALID" or raw["revision"] != revision or raw["profile"] != profile or
            raw["transport"] != args.transport or raw["concurrency"] != args.concurrency or
            raw["meter"] != meter or raw["jit"] != (args.runtime == "jit") or
            not raw["runtimePatch"].startswith(args.framework[3:5] + ".")):
        raise RuntimeError("cell identity mismatch")
    windows = raw["measurements"]
    if len(windows) != 2 or any(w["completed"] != TOTAL or w["handlerCalls"] != TOTAL or
            w["interceptorCalls"] != TOTAL or w["seconds"] <= 0 or w["cpuTicks"] <= 0 for w in windows):
        raise RuntimeError("incomplete measured windows")
    for w in windows:
        expected = TOTAL if profile == "pending-timed" else 0
        if any(w[k] != expected for k in ("registered", "published", "consumed")):
            raise RuntimeError("handler suspension proof missing")
    if len(raw["controls"]) != 2 or len(raw["injections"]) != 2:
        raise RuntimeError("control census mismatch")
    for w in raw["controls"] + raw["injections"]:
        if w["handlerCalls"] != 0 or w["interceptorCalls"] != 0:
            raise RuntimeError("no-RPC control emitted traffic")
    if any(w["tailBytes"] < w["completed"] * 512 for w in raw["injections"]):
        raise RuntimeError("positive allocation injection invisible")
    if len(raw["latency"]) != 2 or any(w["count"] != TOTAL or not all(
            math.isfinite(w[k]) and w[k] > 0 for k in ("p50Us", "p95Us", "p99Us", "p999Us"))
            for w in raw["latency"]):
        raise RuntimeError("latency sample census mismatch")
    if len(raw["heap"]) != 4:
        raise RuntimeError("retained heap census mismatch")
    count = 2 * TOTAL
    return {"bytesPerRpc": sum(w["bytes"] for w in windows) / count,
            "allocationWindows": [w["bytes"] / TOTAL for w in windows],
            "qps": count / sum(w["seconds"] for w in windows),
            "cpuUsPerRpc": sum(w["cpuTicks"] for w in windows) / (10 * count),
            "p99Us": max(w["p99Us"] for w in raw["latency"]),
            "p999Us": max(w["p999Us"] for w in raw["latency"]),
            "heap": raw["heap"],
            "strictZero": ("INCONCLUSIVE" if any(w["bytes"] != 0 for w in raw["controls"])
                           else "PASS" if all(w["bytes"] == 0 for w in windows) else "FAIL")}

def tail(a, b):
    return {k: b[k] / a[k] for k in ("p99Us", "p999Us")}

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--transport", choices=("tcp", "sharedmemory"), required=True)
    p.add_argument("--concurrency", type=int, choices=(1, 8, 32, 128), required=True)
    p.add_argument("--framework", choices=("net10.0", "net11.0"), required=True)
    p.add_argument("--runtime", choices=("jit", "aot"), required=True)
    p.add_argument("--host", choices=("hosted", "dedicated"), required=True)
    p.add_argument("--comparison", choices=("dev", "r7"), default="dev")
    p.add_argument("--aot-preflight", action="store_true",
                   help="Independent functional harness diagnosis only; not a paired performance gate")
    args = p.parse_args()
    if args.aot_preflight and (args.runtime != "aot" or args.concurrency != 8 or
                               args.comparison != "dev" or args.host != "hosted"):
        p.error("AOT preflight is fixed to dev vs candidate, native AOT, c8, hosted")
    baseline = paired.BASELINE if args.comparison == "dev" else R7_PIN
    root = Path(paired.git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = paired.git(root, "rev-parse", "HEAD")
    if paired.git(root, "status", "--porcelain") or paired.git(root, "diff", "--name-only", PIN, head, "--", "src"):
        raise RuntimeError("qualification requires clean frozen R8 product")
    if paired.git(root, "merge-base", PIN, head) != PIN:
        raise RuntimeError("R8 must be ancestor")
    if paired.git(root, "merge-base", baseline, head) != baseline:
        raise RuntimeError("comparison baseline must be an ancestor")
    paired.check_benchmark_inputs(root, baseline, head)
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    paired.ALLOCATION_NOISE, paired.MINIMUM_SAVING, paired.SYNC_ALLOCATION_INCREASE = 8.0, 24.0, 8.0
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    env.pop("SHARPLINK_R7_HEAP_CENSUS", None)
    report = {"product": PIN, "candidate": head, "baseline": baseline, "comparison": args.comparison,
              "transport": args.transport, "concurrency": args.concurrency, "framework": args.framework,
              "runtime": args.runtime, "host": args.host, "status": "INCOMPLETE", "cells": [],
              "aotPreflight": args.aot_preflight,
              "thresholds": {"timingBand": 0.03, "tailBand": TAIL_BAND, "minSavingB": 24, "untimedIncreaseB": 8,
                             "aaAllocationSpreadB": 8},
              "target": ("functional harness receipt only, no performance decision" if args.aot_preflight else
                         "timed allocation saving" if args.comparison == "dev" else
                         "donor increment non-regression; overflow separately counted"),
              "notes": "Independent fixed-count matrix; no subtraction. Retained process heap is descriptive; pool stock has its own test."}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    if args.host == "dedicated" and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted":
        raise RuntimeError("hosted runner cannot be labeled dedicated")
    if hasattr(os, "sched_getaffinity"):
        allowed = sorted(os.sched_getaffinity(0))
        cores = {}
        for cpu in allowed:
            base = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
            if (base / "physical_package_id").exists() and (base / "core_id").exists():
                key = ((base / "physical_package_id").read_text().strip(), (base / "core_id").read_text().strip())
                cores.setdefault(key, cpu)
        chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
        if args.host == "dedicated" and len(cores) < 4:
            report["status"] = "INCONCLUSIVE_HOST_TOPOLOGY"
            save()
            return 2
        os.sched_setaffinity(0, chosen)
        report["affinity"] = chosen
        save()
    paired.run(["dotnet", "--info"], root, out / "runtime.txt", env)
    if shutil.which("lscpu"):
        paired.run(["lscpu"], root, out / "cpu.txt", env)
    qualification = Path(__file__).resolve().parent
    failed = False
    with tempfile.TemporaryDirectory(prefix="r7-qualification-") as temp:
        roots = {k: Path(temp) / k for k in ("A", "B")}
        revisions = {"A": baseline, "B": head}
        try:
            for label, directory in roots.items():
                subprocess.run(["git", "worktree", "add", "--detach", str(directory), revisions[label]],
                               cwd=root, check=True)
            normalization = paired.normalize_benchmark_inputs(roots["A"], roots["B"], out)
            report["normalization"] = normalization
            hashes = {label: overlay(directory, qualification) for label, directory in roots.items()}
            if hashes["A"] != hashes["B"]:
                raise RuntimeError("common qualification harness differs")
            report["harnessSha256"] = hashes["A"]
            report["binarySha256"] = {}
            commands = {}
            for label, directory in roots.items():
                project = directory / HARNESS / "Qualification.csproj"
                publish = directory / "qualification-published"
                if args.runtime == "aot":
                    command = ["dotnet", "publish", project, "-c", "Release",
                               "-p:QualificationFramework=" + args.framework, "-r", "linux-x64",
                               "-p:PublishAot=true", "-o", publish, "-m:1", "/nodeReuse:false"]
                    executable = publish / "SharpLink.Benchmarks"
                    commands[label] = [str(executable)]
                else:
                    command = ["dotnet", "build", project, "-c", "Release",
                               "-p:QualificationFramework=" + args.framework, "-o", publish, "-m:1", "/nodeReuse:false"]
                    executable = publish / "SharpLink.Benchmarks.dll"
                    commands[label] = ["dotnet", str(executable)]
                try:
                    paired.run(command, directory, out / f"build-{label}.log", env)
                except subprocess.CalledProcessError:
                    report["status"] = "INCOMPLETE_BUILD"
                    report["failedBuildArm"] = label
                    save()
                    print((out / f"build-{label}.log").read_text(errors="replace")[-16000:], flush=True)
                    raise
                report["binarySha256"][label] = {p.name: paired.digest(p) for p in sorted(publish.iterdir()) if p.is_file()}
                if not executable.is_file():
                    raise RuntimeError("expected actual executable missing")
                save()

            # A failed cell does not hide remaining cells. Within a cell A/A
            # failure prevents AB; AB failure prevents BA, as in original M01.
            for meter in ("off", "on"):
                for profile in (("pending-timed",) if args.aot_preflight else
                                ("pending-timed", "sync-timed", "sync-untimed")):
                    cell = {"meter": meter, "profile": profile, "status": "INCOMPLETE", "arms": {}}
                    report["cells"].append(cell)
                    save()
                    def arm(name, label):
                        raw = out / f"{meter}-{profile}-{name}.json"
                        try:
                            paired.run(commands[label] + [args.transport, str(args.concurrency), meter, profile,
                                       revisions[label], str(raw)], roots[label], raw.with_suffix(".log"), env)
                        except subprocess.CalledProcessError:
                            print(raw.with_suffix(".log").read_text(errors="replace")[-8000:], flush=True)
                            raise
                        raw_data = json.loads(raw.read_text())
                        data = collect(raw_data, args, revisions[label], profile, meter)
                        for i, expected in enumerate(raw_data["latency"]):
                            source = Path(str(raw) + f".latency-{i}.bin")
                            ticks = array.array("q")
                            with source.open("rb") as stream:
                                ticks.fromfile(stream, TOTAL)
                                if stream.read(1):
                                    raise RuntimeError("extra latency samples")
                            if sys.byteorder != "little":
                                ticks.byteswap()
                            if len(ticks) != TOTAL or min(ticks) <= 0 or raw_data["stopwatchFrequency"] <= 0:
                                raise RuntimeError("invalid raw latency samples")
                            ordered = sorted(ticks)
                            for field, q in (("p50Us", .5), ("p95Us", .95), ("p99Us", .99), ("p999Us", .999)):
                                actual = ordered[math.ceil(q * TOTAL) - 1] * (1_000_000.0 / raw_data["stopwatchFrequency"])
                                if not math.isclose(actual, expected[field], rel_tol=1e-12):
                                    raise RuntimeError("latency quantile recomputation mismatch")
                        cell["arms"][name] = data
                        save()
                        print(meter, profile, name, json.dumps(data), flush=True)
                        return data
                    try:
                        if args.aot_preflight:
                            # Both native executables must prove the actual
                            # generated contract, handler, meter, drain, raw
                            # controls and latency census. Record both even if
                            # one fails; do not compute performance ratios.
                            errors = {}
                            for label in ("A", "B"):
                                try:
                                    arm("preflight-" + label, label)
                                except Exception as e:
                                    errors[label] = repr(e)
                            if errors:
                                cell["errors"] = errors
                                cell["status"] = "INCOMPLETE_AOT_PREFLIGHT"
                                failed = True
                            else:
                                cell["status"] = "AOT_HARNESS_VALID_DIAGNOSTIC_ONLY"
                            continue
                        a1, a2 = arm("AA1", "A"), arm("AA2", "A")
                        cell["aa"] = paired.aa(a1, a2)
                        cell["aaTail"] = tail(a1, a2)
                        if not paired.aa_ok(cell["aa"]) or any(abs(v - 1) > TAIL_BAND for v in cell["aaTail"].values()):
                            cell["status"] = "INCONCLUSIVE_AA"
                            failed = True
                            continue
                        # R8 is a donor-overflow experiment, not a per-call saving
                        # claim in unsaturated cells. Dev cumulative gates stay exact.
                        target = args.comparison == "dev" and profile != "sync-untimed"
                        a, b = arm("AB-A", "A"), arm("AB-B", "B")
                        cell["ab"] = paired.ab(a, b)
                        cell["abTail"] = tail(a, b)
                        if not paired.ab_ok(cell["ab"], target) or any(v > 1 + TAIL_BAND for v in cell["abTail"].values()):
                            cell["status"] = "STOP_AB"
                            failed = True
                            continue
                        b, a = arm("BA-B", "B"), arm("BA-A", "A")
                        cell["ba"] = paired.ab(a, b)
                        cell["baTail"] = tail(a, b)
                        if not paired.ab_ok(cell["ba"], target) or any(v > 1 + TAIL_BAND for v in cell["baTail"].values()):
                            cell["status"] = "STOP_BA"
                            failed = True
                            continue
                        cell["status"] = "PAIRED_PASS_RETAINED_REVIEW_REQUIRED"
                    except Exception as e:
                        cell["error"] = repr(e)
                        cell["status"] = "INCOMPLETE_ERROR"
                        failed = True
                    finally:
                        save()
                        print(meter, profile, "decision", json.dumps({
                            k: v for k, v in cell.items() if k != "arms"}), flush=True)
            report["status"] = ("FAILED_OR_INCONCLUSIVE" if failed else
                                "AOT_HARNESS_VALID_DIAGNOSTIC_ONLY" if args.aot_preflight else
                                "PAIRED_PASS_REVIEW_REQUIRED")
            save()
            return 1 if failed else 0
        finally:
            for directory in roots.values():
                subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)

if __name__ == "__main__":
    raise SystemExit(main())
