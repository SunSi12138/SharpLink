"""Measure RFC-506 roles with private construction counters in a disposable build."""
import argparse
import asyncio
import hashlib
import os
from pathlib import Path
import re
import subprocess
import tempfile
from zipfile import ZipFile

from replay import MODES, decode, dump, replay

ROOT = Path(__file__).resolve().parents[4]
PROBE = Path("eng/perf/v5/roles")


def instrument(root):
    # Add only static storage, never an instance field or a per-message observer.
    # All listed types have exactly one constructor, also checked in the process.
    for source, name, implicit in (
        ("Server/Node/SharpLinkNodeBuilder", "SharpLinkNodeBuilder", True),
        ("Server/Node/SharpLinkNode", "SharpLinkNode", False),
        ("Server/Node/PeerSession", "PeerSession", False),
        ("Server/Node/PeerSession", "InboundDirection", True),
        ("Server/SharpLinkServerBuilder", "SharpLinkServerBuilder", False),
        ("Client/SharpLinkClientBuilder", "SharpLinkClientBuilder", False),
        ("Runtime/SharpLinkRuntimeContext", "SharpLinkRuntimeContext", False),
        ("Runtime/SharpLinkRuntimeContext", "SharpLinkRuntimeContextBuilder", True),
        ("Runtime/PeerRpc/ReversePeerTransport", "ReversePeerTransport", False),
    ):
        path = root / "src" / f"SharpLink.{source}.cs"
        text = path.read_text(encoding="utf-8")
        declaration = rf"\bclass {name}\b[^{{;]*\{{"
        increment = "global::System.Threading.Interlocked.Increment(ref RoleProbeCreated);"
        member = "\nprivate static int RoleProbeCreated;\n"
        if implicit:
            member += f"/// <summary>Count construction in this diagnostic build.</summary>\npublic {name}() {{ {increment} }}\n"
        else:
            constructor = rf"\b(?:private|internal) {name}\([^)]*\)\s*\{{"
            text, changes = re.subn(constructor, lambda m: m[0] + increment, text)
            if changes != 1:
                raise ValueError(f"Recheck constructor of {name}")
        text, changes = re.subn(declaration, lambda m: m[0] + member, text)
        if changes != 1:
            raise ValueError(f"Recheck declaration of {name}")
        path.write_text(text, encoding="utf-8")


def build(root, sha):
    archive = root / "source.zip"
    subprocess.run(["git", "archive", "--format=zip", "-o", archive, sha, "--", "src", PROBE,
                    "Directory.Build.props", "Directory.Packages.props", "global.json", ".editorconfig",
                    "README.md", "assets/sharplink-icon.png"], cwd=ROOT, check=True)
    with ZipFile(archive) as files:
        files.extractall(root)
    instrument(root)
    env = dict(os.environ)
    env.pop("SharpLinkBuildRoot", None)
    subprocess.run(["dotnet", "build", PROBE, "-c", "Release", "-m:1"], cwd=root, env=env, check=True)
    return root / PROBE / "bin/Release/net10.0/SharpLink.RoleProbe.dll"


async def pair(binary, mode, count):
    children = []

    async def spawn(port):
        process = await asyncio.create_subprocess_exec(
            "dotnet", str(binary), mode, str(count), str(port), cwd=binary.parent,
            stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)
        children.append(process)
        return process

    async def receive(child, expected):
        line = await child.stdout.readline()
        if line.strip() != expected:
            raise ValueError(f"{mode} {count}: expected {expected!r}, got {line!r}")

    async def collect(child):
        output, _ = await child.communicate()
        if child.returncode != 0:
            raise ValueError(f"Endpoint exited with status {child.returncode}")
        return decode(output)

    try:
        listener = await spawn(0)
        port = int(await listener.stdout.readline())
        if not 0 < port < 65536:
            raise ValueError("No listener port")
        dialer = await spawn(port)
        await receive(dialer, str(port).encode())
        for child in children:
            child.stdin.write(b"start\n")
        await receive(dialer, b"verified")
        for child in children:
            child.stdin.write(b"sample\n")
        for child in children:
            await receive(child, b"held")
        for child in children:
            child.stdin.write(b"stop\n")
        return await asyncio.gather(*(collect(child) for child in children))
    finally:
        for child in children:
            if child.returncode is None:
                try:
                    child.kill()
                except ProcessLookupError:
                    pass
            await child.wait()


async def measure(binary, counts):
    rows = []
    for count in counts:
        for mode in MODES:
            rows.extend(await asyncio.wait_for(pair(binary, mode, count), timeout=330))
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--sessions", nargs="+", type=int, default=[1, 1000])
    args = parser.parse_args()
    if args.output.exists() or sorted(set(args.sessions)) != args.sessions or args.sessions[0] < 1:
        parser.error("Use a new output file and increasing positive session counts.")
    sha = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    for file in ("run.py", "replay.py"):
        source = subprocess.check_output(["git", "show", f"{sha}:{PROBE.as_posix()}/{file}"], cwd=ROOT, text=True)
        if source != (ROOT / PROBE / file).read_text(encoding="utf-8"):
            parser.error(f"{file} must match the measured commit")
    with tempfile.TemporaryDirectory(prefix="sharplink-roles-") as directory:
        binary = build(Path(directory), sha)
        modules = {f.name: hashlib.sha256(f.read_bytes()).hexdigest() for f in binary.parent.glob("SharpLink.*.dll")}
        rows = asyncio.run(measure(binary, args.sessions))
    raw = dump(dict(commit=sha, modules=modules, sessions=args.sessions, rows=rows))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x", encoding="utf-8", newline="\n") as file:
        file.write(raw)
    print(dump(replay(raw, sha)), end="")


if __name__ == "__main__":
    main()
