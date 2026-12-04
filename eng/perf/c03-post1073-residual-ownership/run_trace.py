#!/usr/bin/env python3
"""Independent sampled allocation stacks; absence of a tick is not proof of zero."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
from run import BASE, HERE, REPEATS, stable, git, run, digest, edit_once

READER = Path("eng/perf/c03-output-rendezvous/trace-reader")
TRACE_TOOL = "10.0.750501"


def configure_reader(reader):
    p = reader / "Program.cs"
    text = p.read_text()
    text = edit_once(text, 'root.GetProperty("profile").GetString() != "pending-timed" ||',
                     'root.GetProperty("profile").GetString() is not ("pending-timed" or "sync-timed") ||')
    text = edit_once(text, 'var requestedWindows = root.GetProperty("samples").EnumerateArray().Select(s =>',
                     'var pending = root.GetProperty("profile").GetString() == "pending-timed";\n\n'
                     'var requestedWindows = root.GetProperty("samples").EnumerateArray().Select(s =>')
    text = edit_once(text, 'if (new[] { "calls", "registered", "published", "consumed" }\n'
                     '        .Any(name => handler.GetProperty(name).GetInt32() != expected))',
                     'if (handler.GetProperty("calls").GetInt32() != expected ||\n'
                     '        new[] { "registered", "published", "consumed" }\n'
                     '        .Any(name => handler.GetProperty(name).GetInt32() != (pending ? expected : 0)))')
    text = edit_once(text, '    // The allocated type is stronger evidence than a distant caller on the stack.',
                     '''    if (frames.Any(f => f.Contains("ReadOwnershipPipeReader", StringComparison.Ordinal) ||
                        f.Contains("StreamPipeReader", StringComparison.Ordinal)))
        return "transport-read-stack";
    if (frames.Any(f => f.Contains("SharpLinkBufferWriterPool", StringComparison.Ordinal) ||
                        f.Contains("PooledByteBufferWriter", StringComparison.Ordinal)))
        return "packet-writer-stack";
    // The allocated type is stronger evidence than a distant caller on the stack.''')
    p.write_text(text)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--profile", required=True, choices=("pending-timed", "sync-timed"))
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    root = Path(git(Path.cwd(), "rev-parse", "--show-toplevel"))
    head = git(root, "rev-parse", "HEAD")
    if git(root, "status", "--porcelain") or git(root, "merge-base", BASE, head) != BASE:
        raise RuntimeError("expected clean pinned evidence checkout")
    for path in ("src", "test", "Directory.Build.props", "Directory.Packages.props", "global.json", str(READER)):
        if git(root, "rev-parse", f"{BASE}:{path}") != git(root, "rev-parse", f"{head}:{path}"):
            raise RuntimeError("unexpected product, benchmark or reader drift")
    out = args.output.resolve()
    out.mkdir(parents=True, exist_ok=False)
    env = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    (out / "provenance.json").write_text(json.dumps({"baseline": BASE, "head": head, "profile": args.profile,
        "repeats": REPEATS, "perWorker": stable.PER_WORKER, "toolVersion": TRACE_TOOL,
        "traceReaderSource": git(root, "rev-parse", f"{BASE}:{READER}")}, indent=2) + "\n")
    with tempfile.TemporaryDirectory(prefix="c03-residual-trace-") as tmp:
        source = Path(tmp) / "source"
        reader = Path(tmp) / "reader"
        tools = Path(tmp) / "tools"
        try:
            subprocess.run(["git", "worktree", "add", "--detach", str(source), BASE], cwd=root, check=True)
            # Use the existing trace-only path with the same fixed long window
            # sizes and physical drain; never load a census overlay in this process.
            stable.overlay_original(source, review_warmup=True)
            p = source / stable.RUNNER
            c = edit_once(p.read_text(), "perWorker is < 128 or > 32768", "perWorker is < 128 or > 65536")
            c = edit_once(c, "per-worker 128–32768", "per-worker 128–65536")
            p.write_text(c)
            if set(git(source, "diff", "--name-only").splitlines()) != {str(f) for f in stable.HARNESS_FILES}:
                raise RuntimeError("unexpected trace overlay")
            (out / "harness.diff").write_text(git(source, "diff") + "\n")
            shutil.copytree(root / READER, reader)
            shutil.copyfile(root / "global.json", reader / "global.json")
            configure_reader(reader)
            shutil.copyfile(reader / "Program.cs", out / "TraceReader.Program.cs")
            run(["dotnet", "--info"], root, out / "dotnet-info.txt", env)
            run(["lscpu"], root, out / "cpu.txt", env)
            run(["dotnet", "tool", "install", "dotnet-trace", "--tool-path", str(tools),
                 "--version", TRACE_TOOL], root, out / "install-trace.log", env)
            for directory, project, log in (
                (reader, "TraceReader.csproj", "build-reader.log"),
                (source, str(stable.PROJECT), "build-product.log"),
            ):
                try:
                    run(["dotnet", "build", project, "-c", "Release", "-m:1", "/nodeReuse:false"],
                        directory, out / log, env)
                except subprocess.CalledProcessError:
                    print((out / log).read_text(errors="replace")[-20000:], flush=True)
                    raise
            reader_bin = reader / "bin/Release/net10.0/TraceReader.dll"
            binaries = {f.name: digest(f) for f in (source / stable.BIN).glob("SharpLink*.dll")}
            binaries["TraceReader.dll"] = digest(reader_bin)
            (out / "binaries.json").write_text(json.dumps(binaries, indent=2) + "\n")
            receipt = out / "trace-receipt.json"
            trace = out / "allocation.nettrace"
            trace_env = dict(env, DOTNET_ROLL_FORWARD="Major")
            run([str(tools / "dotnet-trace"), "collect", "--profile", "gc-verbose",
                 "--providers", "SharpLink-M01-Allocation:0xffffffffffffffff:5",
                 "--buffersize", "256", "--show-child-io", "--output", str(trace), "--",
                 "dotnet", str(source / stable.DLL), "--rpc-allocation-baseline",
                 "--profile", args.profile, "--concurrency", "8", "--per-worker", str(stable.PER_WORKER),
                 "--repeats", str(REPEATS), "--meter", "off", "--trace-only", "--output", str(receipt)],
                source, out / "collect.log", trace_env)
            try:
                run(["dotnet", str(reader_bin), str(trace), str(receipt), str(out)],
                    reader, out / "reader.log", env)
            except subprocess.CalledProcessError:
                print((out / "reader.log").read_text(errors="replace")[-20000:], flush=True)
                raise
            summary = json.loads((out / "summary.json").read_text())
            if (summary["measuredRpcOperations"] != REPEATS * stable.PER_WORKER * 5 * 8
                    or summary["eventsLost"] or summary["rpcTicksWithoutStack"] or not summary["markerComplete"]):
                raise RuntimeError("invalid sampled trace receipt")
            windows = {w["index"]: w for w in summary["windows"]}
            ticks = [t for t in json.loads((out / "ticks.json").read_text())
                     if not windows[t["windowIndex"]]["warmup"] and windows[t["windowIndex"]]["kind"] == "rpc"]
            focused = [t for t in ticks if t["category"] in ("transport-read-stack", "packet-writer-stack",
                                                            "call-state-object-or-retained-array")]
            print("TraceSummary", json.dumps(summary), flush=True)
            print("FocusedTypesAndStacks", json.dumps(focused), flush=True)
            print("ReadTypeEvidence", "SAMPLED_STACK_PRESENT" if any(
                t["category"] == "transport-read-stack" for t in focused)
                else "UNRESOLVED_NO_SAMPLED_READ_STACK", flush=True)
            return 0
        finally:
            if source.exists():
                subprocess.run(["git", "worktree", "remove", "--force", str(source)], cwd=root, check=False)


if __name__ == "__main__":
    raise SystemExit(main())
