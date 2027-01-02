#!/usr/bin/env python3
"""Measure RFC-527/529 consumers during tag validation and replay against the frozen libraries."""

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import subprocess
import tempfile
from zipfile import ZipFile

ENG = Path(__file__).resolve().parent
INVENTORY = runpy.run_path(str(ENG / "package_inventory.py"))
COMPRESSION = runpy.run_path(str(ENG / "perf/v5/compression/replay.py"))
STEP = "Measure packaged compression and Node footprint"
JOB = "v5-package-measurements"
ROLES = ("outbound", "inbound", "bidirectional")
MODES = ("untrimmed", "aot")
CALLS = ("forwardUnary", "withCallback")
CORE = ("SharpLink.Core", *INVENTORY["DEPENDENCIES"]["SharpLink.Core"])
integer = COMPRESSION["integer"]


def require(ok, where):
    if not ok:
        raise ValueError(f"Invalid packaged measurements: {where}")


def decode(raw):
    def unique(pairs):
        values = dict(pairs)
        require(len(values) == len(pairs), "duplicate JSON key")
        return values

    return json.loads(raw, object_pairs_hook=unique)


def check_graph(graph, version, framework, mode):
    require(type(graph) is dict, "dependency graph")
    is_product = INVENTORY["is_product"]
    actual, resolved_versions = set(), {}
    for identity, deps in graph.items():
        name, _, resolved = identity.partition("/")
        require(name and resolved and "/" not in resolved and type(deps) is dict
                and all(k and type(v) is str and v for k, v in deps.items()), "dependency identity")
        require(name.casefold() not in resolved_versions, "duplicate dependency")
        resolved_versions[name.casefold()] = resolved
        require(not name.lower().startswith(("microsoft.aspnetcore.", "microsoft.codeanalysis.", "sharppack.", "zstdsharp."))
                and name.lower() not in ("sharppack", "microsoft.extensions.dependencyinjection"), "optional dependency")
        if is_product(name):
            actual.add(identity)
            product = {key: value for key, value in deps.items() if is_product(key)}
            require(name in CORE and set(product) == set(INVENTORY["DEPENDENCIES"][name])
                    and all(v in (version, f"[{version}]", f"[{version}, {version}]", f"[{version}, )")
                            for v in product.values()), "product dependency edges")
    require(actual == {f"{name}/{version}" for name in CORE}, "Core package closure")
    require(all(key.casefold() in resolved_versions for deps in graph.values() for key in deps), "dangling dependency")
    # SDK 11 can publish either TFM. The compiler package follows the target runtime.
    compiler = resolved_versions.get("microsoft.dotnet.ilcompiler")
    require((compiler is not None and compiler.startswith(framework[3:] + ".")) if mode == "aot"
            else compiler is None, "NativeAOT compiler target")


def packaged_dlls(feed, version, framework):
    result = {}
    for name in CORE:
        with ZipFile(feed / f"{name}.{version}.nupkg") as package:
            for assembly in INVENTORY["assemblies"](name):
                dll = f"{assembly}.dll"
                asset = f"lib/{framework}/{dll}"
                require(package.namelist().count(asset) == 1, f"missing or duplicate {asset}")
                binary = package.read(asset)
                result[dll] = len(binary), hashlib.sha256(binary).hexdigest()
    return result


def footprint(raw, feed, packages, framework, version, commit):
    data = decode(raw)
    fields = {"commit", "version", "framework", "rid", "packages", "sdk", "run", "attempt",
              "startedMs", "completedMs", *MODES}
    require(type(data) is dict and set(data) == fields and data["commit"] == commit
            and data["version"] == version and data["framework"] == framework and data["rid"] == "linux-x64"
            and type(data["sdk"]) is str and re.fullmatch(r"11\.0\.1[0-9]{2}", data["sdk"]), "footprint header")
    names = {f"{name}.{version}.nupkg" for name in CORE}
    require(type(data["packages"]) is dict and set(data["packages"]) == names, "footprint packages")
    for name in names:
        record = data["packages"][name]
        require(record == dict(bytes=(feed / name).stat().st_size, sha256=packages[name])
                and integer(record["bytes"], 1), f"package size or digest {name}")
    packaged = packaged_dlls(feed, version, framework)
    result = dict(rawSha256=hashlib.sha256(raw).hexdigest())
    for mode in MODES:
        row = data[mode]
        require(type(row) is dict and set(row) == {"applications", *CALLS}
                and type(row["applications"]) is dict and set(row["applications"]) == set(ROLES), f"{mode} roles")
        sizes, programs = {}, set()
        for role, app in row["applications"].items():
            require(type(app) is dict and set(app) == {"files", "deployedBytesExcludingSymbols", "dependencies",
                                                       "managedSha256", "executableSha256"}, f"{mode}/{role} fields")
            check_graph(app["dependencies"], version, framework, mode)
            files = app["files"]
            require(type(files) is dict and integer(files.get("Consumer"), 1)
                    and (integer(files.get("Consumer.dll"), 1) if mode == "untrimmed" else "Consumer.dll" not in files)
                    and all(path and path != "." and Path(path).as_posix() == path and not Path(path).is_absolute()
                            and ".." not in Path(path).parts and not path.endswith((".pdb", ".dbg"))
                            and not any(p.endswith(".dSYM") for p in Path(path).parts)
                            and integer(size) for path, size in files.items()), f"{mode}/{role} layout")
            managed = app["managedSha256"]
            require(type(managed) is dict, "managed assembly digests")
            if mode == "untrimmed":
                # All three apphosts can be byte-identical. Their programs are in Consumer.dll.
                product = {path for path in files if path.lower().endswith(".dll")
                           and INVENTORY["is_product"](Path(path).stem)}
                require(product == packaged.keys() and set(managed) == product | {"Consumer.dll"}
                        and all((files[dll], managed[dll]) == expected for dll, expected in packaged.items()),
                        f"{role} packaged assemblies")
                require(type(managed["Consumer.dll"]) is str and re.fullmatch("[0-9a-f]{64}", managed["Consumer.dll"]),
                        f"{role} managed program")
                programs.add(managed["Consumer.dll"])
            else:
                require(not managed and not any(path.lower().endswith(".dll") for path in files), f"{role} native layout")
            sizes[role] = sum(files.values())
            require(integer(app["deployedBytesExcludingSymbols"], 1)
                    and app["deployedBytesExcludingSymbols"] == sizes[role]
                    and type(app["executableSha256"]) is str and re.fullmatch("[0-9a-f]{64}", app["executableSha256"]),
                    f"{mode}/{role} deployment")
            if mode == "aot":
                programs.add(app["executableSha256"])
        require(len(programs) == len(ROLES), f"{mode} duplicate role program")
        for key in CALLS:
            call = row[key]
            require(type(call) is dict and set(call) == {"firstRoundTripUs", "dialerWorkingSetBytes", "listenerWorkingSetBytes"}
                    and COMPRESSION["nonnegative"](call["firstRoundTripUs"]) and call["firstRoundTripUs"] > 0
                    and integer(call["dialerWorkingSetBytes"], 1) and integer(call["listenerWorkingSetBytes"], 1),
                    f"{mode}/{key} call")
        result[mode] = dict(deployedBytesExcludingSymbols=sizes, **{key: row[key] for key in CALLS})
    return data, result


def replay(folder, feed, packages, framework, version, commit, run, attempt, step=None):
    raw = (folder / "compression.json").read_bytes()
    compression = COMPRESSION["replay"](raw, commit, framework=framework)
    probe = decode(raw)
    require("serverCommit" in probe, "missing compression provenance")
    for field, package, assembly in (("serverSha256", "SharpLink.Core", "SharpLink.Server"),
                                     ("providerSha256", "SharpLink.Compression.Zstd", "SharpLink.Compression.Zstd")):
        with ZipFile(feed / f"{package}.{version}.nupkg") as archive:
            binary = archive.read(f"lib/{framework}/{assembly}.dll")
        require(hashlib.sha256(binary).hexdigest() == probe[field], f"different packaged DLL {assembly}")
    data, summary = footprint((folder / "footprint.json").read_bytes(), feed, packages, framework, version, commit)
    for record in (probe, data):
        require(record["run"] == str(run) and record["attempt"] == str(attempt), "validation run or attempt")
    require(integer(data["startedMs"], probe["completedMs"]) and integer(data["completedMs"], data["startedMs"] + 1),
            "measurement windows")
    if step is not None:
        start, end = (datetime.fromisoformat(step[key].replace("Z", "+00:00")).timestamp() * 1000
                      for key in ("started_at", "completed_at"))
        require(start <= probe["startedMs"] and data["completedMs"] < end + 1000, "stale measurement")
    return dict(commit=commit, version=version, framework=framework, run=str(run), attempt=str(attempt),
                packages=packages, compression=compression, footprint=summary)


def verify_release(root, batch, jobs):
    """Called only after the original manifest and all library and symbol bytes have been verified."""
    packages = {item["file"]: item["sha256"] for item in batch["files"] if item["kind"] != "tool"}
    for framework in INVENTORY["TARGETS"]:
        (job,) = (j for j in jobs if j["name"] == f"{JOB} ({framework})")
        (step,) = (s for s in job["steps"] if s["name"] == STEP)
        require(job["conclusion"] == step["conclusion"] == "success", f"{framework} measurement step")
        folder = root / "measurements" / framework
        require({p.name for p in folder.iterdir()} == {"compression.json", "footprint.json", "replay.json"},
                "artifact file list")
        result = replay(folder, root / "nuget", packages, framework, batch["version"], batch["commit"],
                        batch["run"], batch["attempt"], step)
        archived = decode((folder / "replay.json").read_bytes())
        require(json.dumps(archived, sort_keys=True) == json.dumps(result, sort_keys=True), f"{framework} archived replay")


def measure_compression(consumer, feed, version, framework, output):
    references = ("SharpLink.Core", "SharpLink.Compression.Zstd")
    with tempfile.TemporaryDirectory(prefix="sharplink-zstd-") as temporary:
        root = Path(temporary)
        shutil.copyfile(ENG.parent / "global.json", root / "global.json")
        shutil.copyfile(ENG / "perf/v5/compression/Program.cs", root / "Program.cs")
        items = "\n".join(f'    <PackageReference Include="{name}" Version="[{version}]" />' for name in references)
        (root / "Consumer.csproj").write_text(consumer["PROJECT"].format(
            framework=framework, case="COMPRESSION", references=items))
        INVENTORY["consumer_config"](feed).write(root / "NuGet.config", encoding="utf-8")
        cache = root / "packages"
        env = {**os.environ, "NUGET_PACKAGES": str(cache)}
        subprocess.run(["dotnet", "restore", "--configfile", root / "NuGet.config", "--no-http-cache"],
                       cwd=root, env=env, check=True)
        assets = json.loads((root / "obj/project.assets.json").read_bytes())
        consumer["verify_assets"](assets, framework, references, version, feed, cache)
        subprocess.run(["dotnet", "run", "-c", "Release", "--no-restore", "--", output.resolve()],
                       cwd=root, env=env, check=True, timeout=360)


def capture(feed, framework, output):
    measure = runpy.run_path(str(ENG / "measure-v5-consumers.py"))
    version = json.loads((ENG / "release-versions.json").read_bytes())["release"]
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    require(commit == os.environ["GITHUB_SHA"], "checkout revision")
    manifest = measure["TRIM"]["package_manifest"]
    original = manifest(feed, version, commit)
    output.mkdir(parents=True)
    measure_compression(measure["CONSUMER"], feed, version, framework, output / "compression.json")
    measure["measure"](feed, version, framework, output / "footprint.json")
    require(original == manifest(feed, version, commit), "changed package batch")
    packages = {name: record["sha256"] for name, record in original.items()}
    result = replay(output, feed, packages, framework, version, commit,
                    os.environ["GITHUB_RUN_ID"], os.environ["GITHUB_RUN_ATTEMPT"])
    with (output / "replay.json").open("x", encoding="utf-8") as stream:
        json.dump(result, stream, indent=2, allow_nan=False)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("--framework", required=True, choices=INVENTORY["TARGETS"])
    parser.add_argument("--output", required=True, type=Path)
    options = parser.parse_args()
    capture(options.feed.resolve(strict=True), options.framework, options.output)
