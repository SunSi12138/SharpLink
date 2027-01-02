#!/usr/bin/env python3
"""Publish or reuse the gateway and exercise local registration and remote TCP mounting."""
import argparse
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parent
PROJECT = ROOT / "JsonRpc.Gateway.csproj"


def publish(output, aot, no_restore):
    command = ["dotnet", "publish", str(PROJECT), "-c", "Release", "-o", str(output)]
    if no_restore:
        command.append("--no-restore")
    if aot:
        command.extend(["--use-current-runtime", "--self-contained", "true", "-p:PublishAot=true",
                        "-p:ILLinkTreatWarningsAsErrors=true", "-p:TrimmerSingleWarn=false"])
    else:
        command.extend(["--no-self-contained", "-p:UseAppHost=false"])
    subprocess.run(command, cwd=ROOT, check=True)
    extension = (".exe" if os.name == "nt" else "") if aot else ".dll"
    return output / (PROJECT.stem + extension)


def ready_port(server, log):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        if server.poll() is not None:
            raise RuntimeError(f"Gateway exited with code {server.returncode} before startup")
        text = log.read_text(encoding="utf-8", errors="replace")
        match = re.search(r"^JSONRPC_READY http://127\.0\.0\.1:(\d+)/?\r?$", text, re.MULTILINE)
        if match and 0 < int(match[1]) <= 65535:
            return match[1]
        time.sleep(0.05)
    raise TimeoutError("Gateway did not announce its loopback address")


def exercise(gateway, log, node, *, mount=False, require_aot=False):
    if not gateway.is_file():
        raise FileNotFoundError(gateway)
    command = (["dotnet"] if gateway.suffix.lower() == ".dll" else []) + [str(gateway)]
    token = secrets.token_urlsafe(32)
    env = dict(os.environ, SHARPLINK_SAMPLE_PORT="0", SHARPLINK_SAMPLE_TOKEN=token)
    with log.open("wb") as output:
        server = subprocess.Popen([*command, "--mount"] if mount else command, cwd=gateway.parent,
                                  stdout=output, stderr=subprocess.STDOUT, env=env)
    try:
        env["SHARPLINK_SAMPLE_PORT"] = ready_port(server, log)
        if require_aot and "JSONRPC_MOUNT DynamicCodeSupported=False" not in log.read_text(encoding="utf-8"):
            raise RuntimeError("Expected the mounted gateway to run without dynamic code")
        clients = [[sys.executable, "-B", "python/mounted.py"]] if mount else [
            [sys.executable, "-B", "python/quickstart.py"],
            [sys.executable, "-B", "python/reentry.py"],
            [node, "--test", "node/json.test.mjs"],
            [node, "node/quickstart.mjs"],
            [sys.executable, "-B", "python/peer.py"],
            [node, "node/peer.mjs"],
            [sys.executable, "-B", "python/client.py"],
            [node, "node/client.mjs"],
            [sys.executable, "-B", "python/streams.py", *command],
            [node, "node/streams.mjs", *command],
            [sys.executable, "-B", "python/lifecycle.py", *command],
            [node, "node/lifecycle.mjs", *command],
            [sys.executable, "-B", "python/stdio.py", *command],
            [node, "node/stdio.mjs", "--stdio", *command],
            [node, "node/stdio.mjs", "--stdio-content-length", *command],
        ]
        for client in clients:
            subprocess.run(client, check=True, cwd=ROOT, env=env, timeout=45)
        if server.poll() is not None:
            raise RuntimeError("Gateway stopped unexpectedly")
    except Exception:
        # Keep the random sample credential out of failure reports.
        text = log.read_text(encoding="utf-8", errors="replace")
        print(text.replace(token, "[redacted]"), file=sys.stderr)
        raise
    finally:
        if server.poll() is None:
            server.terminate()
            try:
                server.wait(timeout=10)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()
                raise
    if os.name != "nt" and server.returncode:
        raise RuntimeError(f"Gateway shutdown failed with code {server.returncode}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--aot", action="store_true", help="publish and exercise a NativeAOT executable")
    mode.add_argument("--gateway", type=Path, help="use an existing sample .dll or native executable")
    parser.add_argument("--no-restore", action="store_true", help="pass --no-restore to dotnet publish")
    args = parser.parse_args()
    node = shutil.which("node")
    if not node:
        parser.error("Install Node.js 20 or newer")
    with tempfile.TemporaryDirectory(prefix="sharplink-jsonrpc-") as folder:
        root = Path(folder)
        gateway = args.gateway.resolve() if args.gateway else publish(root / "publish", args.aot, args.no_restore)
        exercise(gateway, root / "gateway.log", node)
        exercise(gateway, root / "mount.log", node, mount=True, require_aot=args.aot)
    print("JSONRPC_SMOKE_OK")


if __name__ == "__main__":
    main()
