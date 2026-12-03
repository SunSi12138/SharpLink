#!/usr/bin/env python3
"""Independent layout/saturation and latency diagnostics; never substitute for paired gates."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from run import git, run, digest, overlay, edit_once, PROJECT, DLL, RUNNER, FIXTURE

def main():
    p = argparse.ArgumentParser()
    p.add_argument("--baseline", required=True)
    p.add_argument("--output", type=Path, required=True)
    args = p.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if args.baseline != git(root, "rev-parse", "refs/remotes/origin/dev") or git(root, "merge-base", args.baseline, head) != args.baseline:
        raise RuntimeError("explicit latest dev ancestor required")
    if git(root, "status", "--porcelain") or git(root, "diff", "--name-only", args.baseline, head, "--", "test/SharpLink.Benchmarks", "global.json", "Directory.Build.props", "Directory.Packages.props"):
        raise RuntimeError("benchmark inputs must match")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    if hasattr(os, "sched_getaffinity"):
        allowed = sorted(os.sched_getaffinity(0))
        os.sched_setaffinity(0, allowed[:4])
    report = {"baseline": args.baseline, "candidate": head, "status": "INCOMPLETE", "arms": {}}
    def save():
        (out / "summary.json").write_text(json.dumps(report, indent=2) + "\n")
    save()
    with tempfile.TemporaryDirectory(prefix="c03-review-") as temp:
        roots = {label: Path(temp) / label for label in ("A", "B")}
        try:
            for label, sha in (("A", args.baseline), ("B", head)):
                directory = roots[label]
                subprocess.run(["git", "worktree", "add", "--detach", str(directory), sha], cwd=root, check=True)
                overlay(directory)
                source = directory / PROJECT.parent / "C03ReviewProbe.cs"
                shutil.copy2(Path(__file__).with_name("C03ReviewProbe.cs"), source)
                program = directory / PROJECT.parent / "Program.cs"
                c = program.read_text()
                c = edit_once(c, "    public static async Task Main(string[] args)\n    {", "    public static async Task Main(string[] args)\n    {\n        if (args.Length > 0 && args[0] == \"--c03-review-probe\")\n        {\n            await C03ReviewProbe.RunAsync(args[1..]);\n            return;\n        }")
                program.write_text(c)
                fixture = directory / FIXTURE
                c = fixture.read_text()
                c = edit_once(c, "    internal Guid PhysicalSession => _serverConnection.NStudyPhysicalIdentity;", "    internal Guid PhysicalSession => _serverConnection.NStudyPhysicalIdentity;\n    internal global::SharpLink.Runtime.RpcSession ReviewServerSession => _serverConnection.Session;")
                c = edit_once(c, "        var serverBuilder = SharpLinkServerBuilder.Create()\n            .UseTcp(0, IPAddress.Loopback)\n            .UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));", "        var serverBuilder = SharpLinkServerBuilder.Create();\n        if (C03ReviewProbe.Backpressure)\n            serverBuilder.UseTransport(new C03ReviewProbe.PressureListener())\n                .UseRuntime(options => options.FlowControl.MaxSendQueueBytes = 1);\n        else\n            serverBuilder.UseTcp(0, IPAddress.Loopback);\n        serverBuilder.UseHeartbeat(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20));")
                fixture.write_text(c)
                arm = out / label
                arm.mkdir()
                report["arms"][label] = {"overlay": {str(f.relative_to(directory)): digest(f) for f in (source, program, fixture, directory / RUNNER)}}
                run(["dotnet", "build", str(PROJECT), "-c", "Release", "-m:1", "/nodeReuse:false"], directory, arm / "build.log", env)
                report["arms"][label]["binarySha256"] = digest(directory / DLL)
                save()
            if report["arms"]["A"]["overlay"] != report["arms"]["B"]["overlay"]:
                raise RuntimeError("diagnostic source overlays differ")
            for label, directory in roots.items():
                arm = out / label
                run(["dotnet", str(DLL), "--c03-review-probe", "layout", str(arm / "layout.json")], directory, arm / "layout.log", env)
                result = json.loads((arm / "layout.json").read_text())
                report["arms"][label]["layout"] = result
                print(label, "layout", result, flush=True)
                save()
            # Same fixed arm order and profile list; no selecting windows. Diagnostics
            # are not the uninstrumented qualification and have no invented latency budget.
            for profile, concurrency in (("sync", 1), ("sync", 8), ("pending", 1), ("pending", 8), ("backpressure", 8)):
                for label, directory in roots.items():
                    arm = out / label
                    name = f"{profile}-c{concurrency}"
                    run(["dotnet", str(DLL), "--c03-review-probe", "latency", str(arm / (name + ".json")), profile, str(concurrency)], directory, arm / (name + ".log"), env)
                    data = json.loads((arm / (name + ".json")).read_text())
                    for window in data["Windows"]:
                        del window["RawTicks"]
                    report["arms"][label][name] = data
                    print(label, name, data, flush=True)
                    save()
            report["status"] = "DIAGNOSTIC_COMPLETE_REVIEW_REQUIRED"
            save()
        finally:
            for directory in roots.values():
                subprocess.run(["git", "worktree", "remove", "--force", str(directory)], cwd=root, check=False)

if __name__ == "__main__":
    main()
