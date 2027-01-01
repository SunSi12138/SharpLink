#!/usr/bin/env python3
"""Rebuild, deploy and restore two applications from the same local SharpLink 5.0 batch."""

import argparse
import asyncio
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import subprocess
import sys
import tempfile
from zipfile import ZipFile

HERE = Path(__file__).resolve().parent
ENG = HERE.parent
sys.path.insert(0, str(ENG))
from package_inventory import TARGETS, assemblies, consumer_config
from rollout.exercise import exercise, require

CONSUMER = runpy.run_path(str(ENG / "verify-v5-consumers.py"))
METADATA = runpy.run_path(str(ENG / "verify-package-identities.py"))["metadata"]
PROJECTS = (("Contracts", "SharpLink.Sdk", ()), ("Plugin", "SharpLink.Sdk", ("Contracts",)),
            ("Host", "SharpLink.Core", ("Contracts", "Plugin")))


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def inventory(folder):
    return {p.name: digest(p) for p in sorted(folder.iterdir()) if p.is_file()}


def package_batch(feed, version, commit):
    packages = {}
    for name in sorted(CONSUMER["closure"](("SharpLink.Core",))):
        path = feed / f"{name}.{version}.nupkg"
        require(METADATA(path, name) == (name, version, commit), f"Wrong identity for {name}")
        packages[path.name] = digest(path)
    return packages


def offline_config(root, feed, dependencies):
    config = consumer_config(feed)
    source = config.find("./packageSources/add[@key='nuget.org']")
    source.attrib.clear()
    source.attrib.update(key="dependencies", value=str(dependencies))
    config.find("./packageSourceMapping/packageSource[@key='nuget.org']").set("key", "dependencies")
    require(all(Path(s.get("value")).is_dir() for s in config.findall("./packageSources/add")),
            "Restore requires local package directories")
    config.write(root / "NuGet.config", encoding="utf-8")


def build(root, options, group, framework, env, receipt):
    stage = root / f"build-{group}"
    for name, package, references in PROJECTS:
        project = stage / name
        project.mkdir(parents=True)
        source = (HERE / f"{name}.cs").read_text(encoding="utf-8")
        (project / f"{name}.cs").write_text(source.replace("__GROUP__", group), encoding="utf-8")
        items = f'    <PackageReference Include="{package}" Version="[{options.version}]" />'
        for ref in references:
            items += f'\n    <Reference Include="{ref}" HintPath="../{ref}/bin/Release/{framework}/{ref}.dll" />'
        template = CONSUMER["PROJECT"]
        if name != "Host":
            template = template.replace("<OutputType>Exe", "<OutputType>Library")
        (project / f"{name}.csproj").write_text(template.format(
            framework=framework, case=name.upper(), references=items), encoding="utf-8")
        for cmd in (["restore", "--configfile", "../../NuGet.config", "--no-http-cache", "-p:NuGetAudit=false"],
                    ["build", "--no-restore", "-c", "Release", "--disable-build-servers", "-p:DebugType=none"]):
            argv = ["dotnet", *cmd, "-p:UseAppHost=false"]
            receipt["commands"].append({"project": f"{group}/{name}", "argv": argv})
            result = subprocess.run(argv, cwd=project, env=env, timeout=180, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, text=True, errors="replace")
            codes = sorted(set(re.findall(r"\b(?:CS|NU|NETSDK|MSB|SHARPLINK)\d{3,5}\b", result.stdout)))
            receipt["commands"][-1].update(exitCode=result.returncode, diagnostics=codes)
            require(result.returncode == 0, f"{group}/{name} {cmd[0]} failed {codes}")
            if cmd[0] == "restore":
                assets = json.loads((project / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
                CONSUMER["verify_assets"](assets, framework, (package,), options.version, options.feed,
                                          root / "packages")
    live = root / group
    shutil.copytree(stage / "Host/bin/Release" / framework, live)
    (live / "settings.json").write_text(json.dumps({"Group": group, "Scope": "deliver"}), encoding="utf-8")
    for name, _, _ in PROJECTS:
        dll = f"{name}.dll"
        require(digest(live / dll) == digest(stage / name / "bin/Release" / framework / dll),
                f"Wrong deployed {dll}")
    for name in CONSUMER["closure"](("SharpLink.Core",)):
        with ZipFile(options.feed / f"{name}.{options.version}.nupkg") as package:
            for assembly in assemblies(name):
                dll = f"{assembly}.dll"
                require((live / dll).read_bytes() == package.read(f"lib/{framework}/{dll}"),
                        f"Deployed {dll} differs from its package")
    shutil.rmtree(stage)
    return live


def archive(live, output):
    path = output / f"{live.name}.zip"
    with ZipFile(path, "x") as bundle:
        for file in sorted(live.iterdir()):
            require(file.is_file(), "Unexpected nested deployment")
            bundle.write(file, file.name)
    return {"archive": path.name, "sha256": digest(path), "files": inventory(live)}


def restore(live, output, record):
    path = output / record["archive"]
    require(digest(path) == record["sha256"], "Archive changed")
    shutil.rmtree(live)
    live.mkdir()
    with ZipFile(path) as bundle:
        require(sorted(bundle.namelist()) == sorted(record["files"]), "Unexpected archive layout")
        for name in record["files"]:
            (live / name).write_bytes(bundle.read(name))
    files = inventory(live)
    require(files == record["files"], "Restored deployment differs from the archive")
    return files


def run(options, framework, packages):
    output = options.output / framework
    output.mkdir()
    receipt = dict(framework=framework, commit=options.commit, version=options.version, packages=packages,
                   run=os.getenv("GITHUB_RUN_ID"), attempt=os.getenv("GITHUB_RUN_ATTEMPT"),
                   tools={file.name: digest(file) for file in sorted(HERE.glob("*.py"))},
                   sources={file.name: digest(file) for file in sorted(HERE.glob("*.cs"))},
                   commands=[], deployments={}, events=[], status="failed")
    try:
        with tempfile.TemporaryDirectory(prefix="sharplink-rollout-") as temp:
            root = Path(temp)
            shutil.copyfile(ENG.parent / "global.json", root / "global.json")
            offline_config(root, options.feed, options.dependencies)
            env = {**os.environ, "NUGET_PACKAGES": str(root / "packages"), "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                   "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "1", "DOTNET_NOLOGO": "1"}
            version = subprocess.check_output(["dotnet", "--version"], env=env, cwd=root, text=True).strip()
            require(re.fullmatch(r"\d+\.\d+\.\d+", version), "Unexpected SDK version")
            receipt["sdk"] = version
            for group in ("A", "B"):
                live = build(root, options, group, framework, env, receipt)
                receipt["deployments"][group] = archive(live, output)
            a, b = receipt["deployments"]["A"], receipt["deployments"]["B"]
            for name in ("Host.dll", "Contracts.dll", "Plugin.dll", "settings.json"):
                require(a["files"][name] != b["files"][name], f"Indistinguishable deployments for {name}")

            def recover():
                receipt["restored"] = restore(root / "A", output, a)

            asyncio.run(exercise(root, framework, env, receipt["events"], recover))
            require(package_batch(options.feed, options.version, options.commit) == packages, "Package batch changed")
        receipt["status"] = "passed"
    finally:
        (output / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n", encoding="utf-8")
    print(f"{framework} A -> B -> A passed")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--dependencies", type=Path, default=os.getenv("NUGET_PACKAGES") or Path.home() / ".nuget/packages")
    parser.add_argument("--version", default=json.loads((ENG / "release-versions.json").read_text())["release"])
    parser.add_argument("--commit")
    parser.add_argument("--framework", choices=TARGETS)
    args = parser.parse_args()
    if not args.commit:
        args.commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ENG, text=True).strip()
    require(re.fullmatch(r"[0-9a-f]{40}", args.commit) and re.fullmatch(r"5\.0\.\d+(-[0-9A-Za-z.-]+)?", args.version),
            "Expected a full candidate SHA and 5.0 package version")
    args.feed = args.feed.resolve(strict=True)
    args.dependencies = args.dependencies.resolve(strict=True)
    args.output.mkdir(parents=True, exist_ok=True)
    require(not any(args.output.iterdir()), "Expected an empty output directory")
    packages = package_batch(args.feed, args.version, args.commit)
    for framework in ([args.framework] if args.framework else TARGETS):
        run(args, framework, packages)


if __name__ == "__main__":
    main()
