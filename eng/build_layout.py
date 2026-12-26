#!/usr/bin/env python3
"""Resolve ordinary SharpLink project builds, including older comparison checkouts."""

import argparse
import os
from pathlib import Path
import shutil
import tempfile

ROOT = Path(__file__).resolve().parents[1]
MARKER = ".sharplink-build-root"


def tree_root(checkout):
    checkout = checkout.resolve()
    base = os.environ.get("SharpLinkBuildRoot")
    # Choose by the subject's build policy. Never fall back to a stale DLL on disk.
    if not base or not (checkout / "eng/build_layout.py").is_file():
        return None
    root = Path(base)
    if not root.is_absolute():
        raise ValueError("SharpLinkBuildRoot must be absolute")
    key = checkout.as_posix().lstrip("/")
    if os.name == "nt":
        key = key.replace(":", "")
    return root / "trees" / key / "_sharplink"


def build_dir(checkout, project, configuration="Release", tfm="net10.0", rid="", kind="bin"):
    project = Path(project)
    if project.is_absolute() or ".." in project.parts:
        raise ValueError("Use a repository-relative project")
    if project.suffix != ".csproj":
        project /= project.name + ".csproj"
    tree = tree_root(checkout)
    directory = tree / kind / project if tree else checkout / project.parent / kind
    return directory if kind == "obj" else directory / configuration / tfm / rid


def create(parent):
    root = Path(tempfile.mkdtemp(prefix="sharplink-", dir=parent)).resolve()
    (root / MARKER).write_text(str(root), encoding="utf-8")
    return root


def clean(checkout):
    tree = tree_root(checkout)
    if tree is None:
        raise ValueError("No central build selected")
    root = Path(os.environ["SharpLinkBuildRoot"])
    marker = root / MARKER
    if (not root.name.startswith("sharplink-") or marker.resolve() != marker
            or not marker.is_file() or marker.read_text(encoding="utf-8") != str(root)):
        raise ValueError("Only a root created by build_layout.py init can be cleaned")
    paths = [tree / name for name in ("bin", "obj", "generated")]
    if any(path.resolve() != path or path.is_symlink() for path in paths):
        raise ValueError("Refusing to follow a redirected output directory")
    for path in paths:
        if path.is_dir():
            shutil.rmtree(path)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("init").add_argument("--parent", type=Path)
    commands.add_parser("clean")
    commands.add_parser("tree")
    for kind in ("bin", "obj"):
        command = commands.add_parser(kind)
        command.add_argument("project")
        command.add_argument("--checkout", type=Path, default=ROOT)
        command.add_argument("--configuration", default="Release")
        command.add_argument("--tfm", default="net10.0")
        command.add_argument("--rid", default="")
    args = parser.parse_args()
    if args.command == "init":
        print(create(args.parent))
    elif args.command == "clean":
        clean(ROOT)
    elif args.command == "tree":
        tree = tree_root(ROOT)
        if tree is None:
            parser.error("No central build selected")
        print(tree)
    else:
        print(build_dir(args.checkout, args.project, args.configuration, args.tfm, args.rid, args.command))


if __name__ == "__main__":
    main()
