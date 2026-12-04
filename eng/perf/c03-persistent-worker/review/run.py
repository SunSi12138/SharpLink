#!/usr/bin/env python3
"""Independent layout/saturation and latency diagnostics; never substitute for paired gates."""
import argparse
import json
import math
import os
import platform
import time
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "c03-ready-context"))
from run import git, run, digest, overlay, edit_once, PROJECT, DLL, RUNNER, FIXTURE

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--baseline", required=True)
    p.add_argument("--output", type=Path, required=True)
    p.add_argument("--host-class", choices=("hosted", "dedicated"), required=True)
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if args.baseline != git(root, "rev-parse", "refs/remotes/origin/dev") or git(root, "merge-base", args.baseline, head) != args.baseline:
        raise RuntimeError("explicit current dev ancestor required")
    if git(root, "status", "--porcelain") or git(root, "diff", "--name-only", args.baseline, head, "--", "test/SharpLink.Benchmarks", "global.json", "Directory.Build.props", "Directory.Packages.props"):
        raise RuntimeError("benchmark inputs must match")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    report = {"baseline": args.baseline, "candidate": head, "status": "INCOMPLETE",
              "hostClass": args.host_class, "runnerEnvironment": os.environ.get("RUNNER_ENVIRONMENT"),
              "githubRunId": os.environ.get("GITHUB_RUN_ID"), "platform": platform.platform(),
              "tieredCompilation": env["DOTNET_TieredCompilation"], "arms": {}, "profiles": {}}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    if not hasattr(os, "sched_getaffinity"):
        raise RuntimeError("Linux affinity provenance required")
    allowed = sorted(os.sched_getaffinity(0))
    # Same predeclared physical-core selection rule as the current-dev M01 paired
    # runner: first four distinct (package, core) pairs, no selection by timing.
    cores = {}
    topology = {}
    for cpu in allowed:
        directory = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        topology[str(cpu)] = {name: (directory / name).read_text().strip()
                              for name in ("physical_package_id", "core_id", "thread_siblings_list")
                              if (directory / name).exists()}
        info = topology[str(cpu)]
        if "physical_package_id" in info and "core_id" in info:
            cores.setdefault((info["physical_package_id"], info["core_id"]), cpu)
    chosen = list(cores.values())[:4] if len(cores) >= 4 else allowed[:4]
    report["availablePhysicalCoreCount"] = len(cores)
    report["distinctPhysicalCoreSelection"] = len(cores) >= 4
    report["cpuTopology"] = topology
    report["affinity"] = {"available": allowed, "requested": chosen}
    if args.host_class == "dedicated" and len(cores) < 4:
        report["status"] = "INCONCLUSIVE_HOST_TOPOLOGY"
        save()
        raise RuntimeError("dedicated qualification requires four distinct physical cores")
    os.sched_setaffinity(0, chosen)
    report["affinity"]["used"] = sorted(os.sched_getaffinity(0))
    if report["affinity"]["used"] != sorted(chosen):
        raise RuntimeError("effective affinity differs from requested affinity")
    if args.host_class == "dedicated" and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted":
        raise RuntimeError("hosted runner must not be labeled dedicated")
    run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
    run(["lscpu"], root, out / "cpu.txt")
    report["hostFileSha256"] = {name: digest(out / name) for name in ("dotnet-info.txt", "cpu.txt")}

    def snapshot(name):
        directory = out / "host-snapshots"
        directory.mkdir(exist_ok=True)
        receipt = {"monotonicNs": time.monotonic_ns(), "effectiveAffinity": sorted(os.sched_getaffinity(0))}
        for key, path in (("proc-stat", "/proc/stat"), ("loadavg", "/proc/loadavg"),
                          ("cpu-max", "/sys/fs/cgroup/cpu.max"), ("cpu-stat", "/sys/fs/cgroup/cpu.stat")):
            source = Path(path)
            if source.exists():
                target = directory / f"{name}-{key}.txt"
                target.write_text(source.read_text())
                receipt[key] = {"path": str(target.relative_to(out)), "sha256": digest(target)}
        (directory / f"{name}.json").write_text(json.dumps(receipt, indent=2) + "\n")
        return receipt
    report["startHost"] = snapshot("start")
    save()

    def process_receipt(label, trial, mode, profile=None, concurrency=None):
        directory = roots[label]
        arm = out / label
        name = f"{mode}-{trial}" if profile is None else f"{profile}-c{concurrency}-{trial}"
        raw = arm / (name + ".json")
        log = raw.with_suffix(".log")
        cmd = (["dotnet", str(DLL), "--c03-generated-pool-probe", str(raw)] if mode == "layout"
               else ["dotnet", str(DLL), "--c03-review-probe", mode, str(raw)])
        if profile is not None:
            cmd.extend([profile, str(concurrency)])
        before = snapshot(name + "-before")
        try:
            run(cmd, directory, log, env)
        except subprocess.CalledProcessError:
            print(log.read_text()[-10000:], flush=True)
            raise
        finally:
            after = snapshot(name + "-after")
        data = json.loads(raw.read_text())
        receipt = {"arm": label, "trial": trial, "rawPath": str(raw.relative_to(out)),
                   "rawSha256": digest(raw), "beforeHost": before, "afterHost": after}
        return data, receipt

    def summarize_latency(data, profile, concurrency):
        expected_iterations = 512 if profile == "backpressure" else 16384
        if (data["Status"] != "LATENCY_DIAGNOSTIC_VALID" or data["Profile"] != profile or
                data["Concurrency"] != concurrency or data["IterationsPerWorker"] != expected_iterations or
                len(data["Windows"]) != 2 or data["Frequency"] <= 0):
            raise RuntimeError("invalid diagnostic profile receipt")
        samples = []
        windows = []
        for window in data["Windows"]:
            rows = window["RawTicks"]
            count = expected_iterations * concurrency
            if (len(rows) != concurrency or any(len(row) != expected_iterations for row in rows)
                    or window["Operations"] != count):
                raise RuntimeError("incomplete raw latency samples")
            values = [tick for row in rows for tick in row]
            if any(type(tick) is not int or tick <= 0 for tick in values):
                raise RuntimeError("invalid raw latency tick")
            values.sort()
            for key, q in (("P50Us", .5), ("P95Us", .95), ("P99Us", .99), ("P999Us", .999)):
                calculated = values[math.ceil(q * count) - 1] * 1e6 / data["Frequency"]
                if not math.isclose(window[key], calculated, rel_tol=1e-10, abs_tol=1e-8):
                    raise RuntimeError("reported quantile does not match raw latency ticks")
            windows.append({k: v for k, v in window.items() if k != "RawTicks"})
            samples.extend(values)
        samples.sort()
        total = len(samples)
        aggregate = {"Operations": total,
                     "Qps": total / sum(w["ElapsedSeconds"] for w in windows),
                     "CpuUsPerRpc": sum(w["CpuUsPerRpc"] * w["Operations"] for w in windows) / total,
                     "PeakActiveSampled": max(w["PeakActiveSampled"] for w in windows),
                     "PendingSendSamples": sum(w["PendingSendSamples"] for w in windows)}
        for key, q in (("P50Us", .5), ("P95Us", .95), ("P99Us", .99), ("P999Us", .999)):
            aggregate[key] = samples[math.ceil(q * total) - 1] * 1e6 / data["Frequency"]
        return {"runtime": data["Runtime"], "frequency": data["Frequency"],
                "windows": windows, "aggregate": aggregate}

    def ratios(a, b):
        a, b = a["aggregate"], b["aggregate"]
        return {key + "Ratio": b[key] / a[key] for key in
                ("Qps", "CpuUsPerRpc", "P50Us", "P95Us", "P99Us", "P999Us")}

    with tempfile.TemporaryDirectory(prefix="c03-review-") as temp:
        roots = {label: Path(temp) / label for label in ("A", "B")}
        try:
            for label, sha in (("A", args.baseline), ("B", head)):
                directory = roots[label]
                subprocess.run(["git", "worktree", "add", "--detach", str(directory), sha], cwd=root, check=True)
                overlay(directory)
                source = directory / PROJECT.parent / "C03ReviewProbe.cs"
                shutil.copy2(Path(__file__).resolve().parents[2] / "c03-ready-context/review/C03ReviewProbe.cs", source)
                pool_probe = directory / PROJECT.parent / "GeneratedOwnerPoolProbe.cs"
                shutil.copy2(Path(__file__).with_name("GeneratedOwnerPoolProbe.cs"), pool_probe)
                program = directory / PROJECT.parent / "Program.cs"
                c = program.read_text()
                c = edit_once(c, "    public static async Task Main(string[] args)\n    {", "    public static async Task Main(string[] args)\n    {\n        if (args.Length > 0 && args[0] == \"--c03-review-probe\")\n        {\n            await C03ReviewProbe.RunAsync(args[1..]);\n            return;\n        }")
                c = edit_once(c, "    public static async Task Main(string[] args)\n    {", "    public static async Task Main(string[] args)\n    {\n        if (args.Length == 2 && args[0] == \"--c03-generated-pool-probe\")\n        {\n            GeneratedOwnerPoolProbe.Run(args[1]);\n            return;\n        }")
                program.write_text(c)
                fixture = directory / FIXTURE
                c = fixture.read_text()
                c = edit_once(c, "    internal Guid PhysicalSession => _serverConnection.NStudyPhysicalIdentity;", "    internal Guid PhysicalSession => _serverConnection.NStudyPhysicalIdentity;\n    internal global::SharpLink.Runtime.RpcSession ReviewServerSession => _serverConnection.Session;")
                c = edit_once(c, "        var serverBuilder = SharpLinkServerBuilder.Create()\n            .UseTcp(0, IPAddress.Loopback)\n            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));", "        var serverBuilder = SharpLinkServerBuilder.Create();\n        if (C03ReviewProbe.Backpressure)\n            serverBuilder.UseTransport(new C03ReviewProbe.PressureListener())\n                .UseRuntime(options => options.FlowControl.MaxSendQueueBytes = 1);\n        else\n            serverBuilder.UseTcp(0, IPAddress.Loopback);\n        serverBuilder.UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));")
                fixture.write_text(c)
                arm = out / label
                arm.mkdir()
                report["arms"][label] = {"overlay": {str(f.relative_to(directory)): digest(f) for f in (source, pool_probe, program, fixture, directory / RUNNER)}}
                run(["dotnet", "build", str(PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"], directory, arm / "build.log", env)
                report["arms"][label]["binarySha256"] = {dll.name: digest(dll) for dll in (directory / DLL.parent).glob("SharpLink*.dll")}
                (arm / "overlay.diff").write_text(git(directory, "diff", "--", str(PROJECT.parent)) + "\n")
                save()
            if report["arms"]["A"]["overlay"] != report["arms"]["B"]["overlay"]:
                raise RuntimeError("diagnostic source overlays differ")
            # Predeclare the complete sequence; layout repeats and each latency
            # profile run on this same host, fresh process per arm. A/A is a
            # calibration receipt, not a new invented latency gate.
            order = (("AA1", "A"), ("AA2", "A"), ("AB-A", "A"), ("AB-B", "B"),
                     ("BA-B", "B"), ("BA-A", "A"))
            report["layoutOrder"] = ["AB-A", "AB-B", "BA-B", "BA-A"]
            report["latencyOrder"] = [trial for trial, _ in order]
            report["layouts"] = {}
            save()
            for trial, label in order[2:]:
                data, receipt = process_receipt(label, trial, "layout")
                if (data["Status"] != "GENERATED_POOL_CENSUS_VALID" or data["ClosedPools"] != 6 or
                        data["PeakLiveRequests"] != 576 or data["RequestReferencesAliveAfterDrain"] != 0 or
                        not data["PrivateOwnerPoolPresent"] or data["RetainedOwners"] != 384 or
                        data["ArmedBuilders"] != (384 if label == "B" else 0) or
                        data["CompletedOverflowBuilders"] != (192 if label == "B" else 0) or
                        data["CachedFallbackDelegates"] != (384 if label == "B" else 0)):
                    raise RuntimeError("generated pool saturation evidence invalid")
                report["layouts"][trial] = {**receipt, "data": data}
                print(label, trial, "layout", data, flush=True)
                save()
            for profile, concurrency in (("sync", 1), ("sync", 8), ("pending", 1), ("pending", 8)):
                name = f"{profile}-c{concurrency}"
                record = {"status": "INCOMPLETE", "trials": {}}
                report["profiles"][name] = record
                save()
                for trial, label in order:
                    data, receipt = process_receipt(label, trial, "latency", profile, concurrency)
                    result = summarize_latency(data, profile, concurrency)
                    record["trials"][trial] = {**receipt, **result}
                    print(label, trial, name, result["aggregate"], flush=True)
                    save()
                trials = record["trials"]
                record["AA"] = ratios(trials["AA1"], trials["AA2"])
                record["AB"] = ratios(trials["AB-A"], trials["AB-B"])
                record["BA"] = ratios(trials["BA-A"], trials["BA-B"])
                record["status"] = "DIRECTIONAL_DIAGNOSTIC_COMPLETE" if args.host_class == "hosted" else "DEDICATED_DIAGNOSTIC_REVIEW_REQUIRED"
                print(name, "AA", record["AA"], "AB", record["AB"], "BA", record["BA"], flush=True)
                save()
            report["endHost"] = snapshot("end")
            report["status"] = "HOSTED_DIRECTIONAL_COMPLETE_REVIEW_REQUIRED" if args.host_class == "hosted" else "DEDICATED_DIAGNOSTIC_COMPLETE_REVIEW_REQUIRED"
            save()
        finally:
            for directory in roots.values():
                subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)

if __name__ == "__main__":
    main()
