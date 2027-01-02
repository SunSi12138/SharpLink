#!/usr/bin/env python3
"""Verify a separately packed SharpLink.Cli, then install it and round-trip a contract offline."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from zipfile import BadZipFile, ZipFile

ROOT = Path(__file__).resolve().parents[1]
TOOL = "SharpLink.Cli"
TFM = "net10.0"
PREFIX = f"tools/{TFM}/any/"
REPOSITORY = "https://github.com/SunSi12138/SharpLink"
RUNTIME_LIBS = {"SharpLink." + name for name in ("Client", "Runtime", "DynamicClient", "Schema", "Abstractions")}
def runtime_libraries(version):
    if int(version.split(".")[0]) < 5:
        return RUNTIME_LIBS
    return RUNTIME_LIBS | {"SharpLink.Server", "SharpLink.Sdk"}


def library_package(name, version):
    if int(version.split(".")[0]) >= 5 and name in {"SharpLink.Server", "SharpLink.Client"}:
        return "SharpLink.Core"
    return name


TOOL_LIBS = RUNTIME_LIBS | {TOOL}
FRAMEWORK_LIBS = {"Microsoft.Extensions.DependencyInjection.Abstractions", "Microsoft.Extensions.Logging.Abstractions"}
VERSION = ET.parse(ROOT / "Directory.Build.props").findtext(".//VersionPrefix")
MAX_PACKAGE = 64 * 1024 * 1024


def require(condition, message):
    if not condition:
        raise ValueError(message)


def check_inputs(version, commit):
    require(re.fullmatch(r"(?:0|[1-9]\d*)(?:\.(?:0|[1-9]\d*)){2}(?:-[a-zA-Z0-9-]+(?:\.[a-zA-Z0-9-]+)*)?",
                         version, re.ASCII), "Expected a normalized release or prerelease version")
    require(re.fullmatch("[a-f0-9]{40}", commit), "Expected the full lowercase Git commit SHA")


def candidate(directory, version):
    expected = directory / f"{TOOL}.{version}.nupkg"
    packages = [p for p in directory.iterdir() if p.suffix.lower() in {".nupkg", ".snupkg"}]
    require(packages == [expected] and expected.is_file() and not expected.is_symlink(),
            f"Expected only {expected.name} in the dedicated tool package directory")
    require(0 < expected.stat().st_size <= MAX_PACKAGE, "Tool package size out of bounds")
    return expected


def archive_files(archive):
    names = set()
    seen = set()
    total = 0
    require(len(archive.infolist()) <= 1024, "Too many archive entries")
    for entry in archive.infolist():
        name = entry.filename
        parts = name.removesuffix("/").split("/")
        require(not any(part in ("", ".", "..") or part.endswith((" ", ".")) for part in parts)
                and not re.search(r"[\\:%\x00-\x1f]", name)
                and entry.orig_filename == name, "Noncanonical package path")
        require((entry.external_attr >> 16) & 0o170000 in (0, 0o040000, 0o100000)
                and not entry.flag_bits & 1, "Unexpected link or encrypted archive entry")
        require(name.casefold() not in seen, "Duplicate package path")
        seen.add(name.casefold())
        total += entry.file_size
        require(total <= 128 * 1024 * 1024, "Expanded package size out of bounds")
        if not entry.is_dir():
            names.add(name)
    return names


def one(root, path):
    children = root.findall(path)
    require(len(children) == 1, f"Expected exactly one {path}")
    return children[0]


def identity(archive, package_id, version, commit):
    files = archive_files(archive)
    spec = f"{package_id}.nuspec"
    require({p for p in files if p.lower().endswith(".nuspec")} == {spec}, "Unexpected nuspec name")
    metadata = one(ET.fromstring(archive.read(spec)), "./{*}metadata")
    require(one(metadata, "./{*}id").text == package_id and one(metadata, "./{*}version").text == version,
            f"Unexpected {package_id} nuspec identity or version")
    repository = one(metadata, "./{*}repository")
    require(repository.get("type") == "git" and
            repository.get("url", "").removesuffix(".git").casefold() == REPOSITORY.casefold()
            and repository.get("commit") == commit, f"Unexpected {package_id} repository or commit")
    return files, metadata


def tool_payload(archive, files, version):
    settings = PREFIX + "DotnetToolSettings.xml"
    deps = PREFIX + TOOL + ".deps.json"
    config = PREFIX + TOOL + ".runtimeconfig.json"
    require({settings, deps, config}.issubset(files), "Missing tool settings, deps or runtime configuration")
    root = ET.fromstring(archive.read(settings))
    require(root.tag == "DotNetCliTool" and root.get("Version") == "1", "Expected portable .NET tool settings")
    command = one(one(root, "./Commands"), "./Command")
    require(command.get("Name") == "sharplink" and command.get("Runner") == "dotnet"
            and command.get("EntryPoint") == TOOL + ".dll", "Unexpected tool entry point")
    runtime = json.loads(archive.read(config))["runtimeOptions"]
    require(runtime.get("tfm") == TFM and runtime.get("framework", {}).get("name") == "Microsoft.NETCore.App"
            and runtime["framework"].get("version", "").startswith("10.0."), "Unexpected tool target framework")
    data = json.loads(archive.read(deps))
    target = data["runtimeTarget"]["name"]
    require(target == ".NETCoreApp,Version=v10.0", "Expected a portable net10.0 runtime target")
    assets = data["targets"][target]
    tool_libs = runtime_libraries(version) | {TOOL}
    required = {name + ".dll" for name in tool_libs | FRAMEWORK_LIBS}
    declared = set()
    identities = set()
    for key, library in assets.items():
        package, _, resolved = key.partition("/")
        if package == "SharpLink" or package.startswith("SharpLink."):
            if package == "SharpLink.Core" and "SharpLink.Server" in tool_libs:
                package = "SharpLink.Server"
            # The SDK may emit a reference for SharpLink.Server.dll under its
            # AssemblyVersion in addition to the unified project's PackageId.
            assembly = (key == f"SharpLink.Server/{version.partition('-')[0]}.0"
                        and "SharpLink.Server" in tool_libs
                        and set(library.get("runtime", {})) == {"SharpLink.Server.dll"})
            require(package in tool_libs and (resolved == version or assembly),
                    f"Unexpected SharpLink runtime identity {key}")
            identities.add(package)
        for asset in library.get("runtime", {}):
            if asset.endswith(".dll"):
                declared.add(asset.rsplit("/", 1)[-1])
    require(tool_libs <= identities and required <= declared,
            f"Missing required runtime dependencies: identities {tool_libs - identities} or DLLs {required - declared} in the tool manifest")
    actual = set()
    for name in files:
        if name in {f"{TOOL}.nuspec", "_rels/.rels", "[Content_Types].xml", ".signature.p7s",
                    "README.md", "sharplink-icon.png", settings, deps, config}:
            continue
        if re.fullmatch(r"package/services/metadata/core-properties/[\w-]+\.psmdcp", name):
            continue
        require(name.startswith(PREFIX), "Unexpected file outside the tool payload")
        relative = name[len(PREFIX):]
        require(re.fullmatch(r"[\w.-]+\.(dll|pdb|xml)", relative), f"Unexpected tool asset {name}")
        if relative.endswith(".dll"):
            require(not relative.casefold().startswith(("microsoft.codeanalysis", "sharplink.generator")),
                    "The CLI must not ship a compiler or generator")
            require(archive.getinfo(name).file_size > 0, f"Empty runtime asset {name}")
            actual.add(relative)
    require(actual == declared, f"Tool runtime file mismatch: missing={declared - actual}, extra={actual - declared}")
    return actual


def verify_package_readmes(root, version, paths):
    """Compare the packed quick start and links to the same checkout that produced the packages."""
    def published(match):
        url = match[1]
        if ":" in url or url.startswith("#"):
            return match[0]
        target = root / url.partition("#")[0]
        require(target.exists(), f"Missing README target: {url}")
        view = "tree" if target.is_dir() else "blob"
        return f"]({REPOSITORY}/{view}/v{version}/{url})"

    source = (root / "README.md").read_text(encoding="utf-8")
    expected = re.sub(r"\]\(([^)]+)\)", published, source)
    for path in paths:
        with ZipFile(path) as archive:
            require(archive.namelist().count("README.md") == 1, f"{path.name}: expected one README.md")
            actual = archive.read("README.md").decode("utf-8-sig").replace("\r\n", "\n")
            require(actual == expected, f"{path.name}: expected the quick start and links for v{version}")


def verify_package(path, version, commit, expected_sha256=None):
    check_inputs(version, commit)
    require(path.name == f"{TOOL}.{version}.nupkg", "Unexpected package filename")
    require(0 < path.stat().st_size <= MAX_PACKAGE, "Tool package size out of bounds")
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    if expected_sha256 is not None:
        require(digest == expected_sha256, "Candidate SHA-256 mismatch")
    with ZipFile(path) as archive:
        files, metadata = identity(archive, TOOL, version, commit)
        require(one(one(metadata, "./{*}packageTypes"), "./{*}packageType").get("name") == "DotnetTool",
                "Expected DotnetTool package type")
        require(metadata.find(".//{*}dependency") is None, "The tool must bundle all runtime dependencies")
        tool_payload(archive, files, version)
        require(archive.testzip() is None, "Tool archive checksum failed")
    return digest


def verify_libraries(path, directory, version, commit, work):
    """Bind every bundled SharpLink DLL to the matching library batch, and load only that SDK's analyzers."""
    refs = work / "refs"
    analyzers = work / "analyzers"
    refs.mkdir()
    analyzers.mkdir()
    with ZipFile(path) as tool:
        runtime = runtime_libraries(version)
        for name in sorted(runtime | {"SharpLink.Sdk"}):
            package_id = library_package(name, version)
            package = directory / f"{package_id}.{version}.nupkg"
            require(package.is_file() and not package.is_symlink(), f"Missing library package {name}")
            with ZipFile(package) as library:
                files, _ = identity(library, package_id, version, commit)
                dll = name + ".dll"
                data = library.read(f"lib/{TFM}/{dll}")
                if name in runtime:
                    require(tool.read(PREFIX + dll) == data, f"Bundled {dll} differs from the library batch")
                if name in {"SharpLink.Abstractions", "SharpLink.Sdk"}:
                    (refs / dll).write_bytes(data)
                if name == "SharpLink.Sdk":
                    prefix = "analyzers/dotnet/cs/"
                    expected = {"SharpLink.Generator.dll"}
                    props = ET.parse(ROOT / "src/SharpLink.Generator/SharpLink.Generator.AnalyzerDependencies.props")
                    for item in props.findall(".//_SharpLinkAnalyzerDependencyName"):
                        expected.update(part + ".dll" for part in item.attrib["Include"].split(";"))
                    actual = {file[len(prefix):] for file in files if file.startswith(prefix) and file.endswith(".dll")}
                    require(expected == actual, "The SDK is missing its exact analyzer dependency closure")
                    for analyzer in expected:
                        (analyzers / analyzer).write_bytes(library.read(prefix + analyzer))
        for name in FRAMEWORK_LIBS:
            (refs / (name + ".dll")).write_bytes(tool.read(PREFIX + name + ".dll"))


def isolation(work):
    env = os.environ.copy()
    for key in ("NUGET_FALLBACK_PACKAGES", "NUGET_PLUGIN_PATHS", "RestoreSources", "RestoreAdditionalProjectSources",
                "RestoreFallbackFolders", "DOTNET_ADDITIONAL_DEPS", "DOTNET_STARTUP_HOOKS", "DOTNET_SHARED_STORE"):
        env.pop(key, None)
    env.update(DOTNET_CLI_HOME=str(work / "home"), DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1",
               NUGET_PACKAGES=str(work / "packages"), NUGET_HTTP_CACHE_PATH=str(work / "http"),
               NUGET_SCRATCH=str(work / "scratch"), NUGET_PLUGINS_CACHE_PATH=str(work / "plugins"))
    config = ET.Element("configuration")
    for section in ("packageSources", "fallbackPackageFolders", "auditSources"):
        ET.SubElement(ET.SubElement(config, section), "clear")
    ET.SubElement(config.find("packageSources"), "add", key="candidate", value=str(work / "feed"))
    ET.ElementTree(config).write(work / "NuGet.Config", encoding="utf-8", xml_declaration=True)
    shutil.copyfile(ROOT / "global.json", work / "global.json")
    return env


PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AssemblyName>Offline.Contracts</AssemblyName>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <UseAppHost>false</UseAppHost>
    <UseSharedCompilation>false</UseSharedCompilation>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="../refs/*.dll" />
    <Analyzer Include="../analyzers/*.dll" />
  </ItemGroup>
</Project>
"""

CONTRACT = """using SharpLink.Abstractions;
using SharpLink.Sdk;
namespace Offline;

public enum State : ulong { Ready = 1, Legacy = 1, Complete = ulong.MaxValue }

public sealed class TinyDto
{
    [RpcMember(1)] public int A { get; set; }
    [RpcMember(2)] public int B { get; set; }
    [RpcMember(3)] public long Timestamp { get; set; }
}

public sealed class OrderDto
{
    [RpcMember(1)] public long Id { get; set; }
    [RpcMember(2)] public string Customer { get; set; } = "";
    [RpcMember(3)] public double Total { get; set; }
    [RpcMember(4)] public string[] Items { get; set; } = [];
}

public sealed class BulkDto
{
    [RpcMember(1)] public long Seq { get; set; }
    [RpcMember(2)] public string Tag { get; set; } = "";
    [RpcMember(3)] public byte[] Payload { get; set; } = [];
}

public sealed class Product
{
    [RpcMember(3)] public int? Count { get; set; }
    [RpcMember(9), RpcRequired] public string Label { get; set; } = "";
    [RpcMember(12)] public byte[]? Data { get; set; }
    [RpcMember(15)] public Dictionary<string, string?>? Tags { get; set; }
    [RpcMember(16)] public State State { get; set; }
}

[RpcContract, SharpLinkDiscoverable]
public interface IStore : IService
{
    [NonCancellable] ValueTask<TinyDto> TinyAsync(TinyDto data);
    [NonCancellable] ValueTask<OrderDto> OrderAsync(OrderDto data);
    [NonCancellable] ValueTask<BulkDto> BulkAsync(BulkDto data);
    [NonCancellable] ValueTask<State> EchoAsync(State state);
    [Idempotent, SharpLink.Sdk.Timeout(1.25)]
    Task<Product?> GetAsync(int id, CancellationToken cancellationToken);
    [Oneway, NonCancellable] ValueTask NotifyAsync(Product product);
    IAsyncEnumerable<int> MapAsync(IAsyncEnumerable<int> rows, int offset, CancellationToken cancellationToken);
}
"""

PROBE = """using Offline;
using SharpLink.Abstractions.Generated;
using SharpLink.Abstractions;

var manifest = SharpLinkGeneratedAssemblyCatalog.CreateSnapshot()
    .Single(x => x.OwnerAssembly == typeof(IStore).Assembly);
var contract = manifest.Contracts.Single(c => c.ContractType == typeof(IStore));
if (manifest.RpcAssemblyHash.IsEmpty || contract.Methods.Count != 7)
    throw new InvalidOperationException("No complete generated manifest");
Console.WriteLine(manifest.RpcAssemblyHash.ToString());
if (args.Length != 0)
    File.WriteAllBytes(args[0], SharpLinkGeneratedSchemas.Get<IStore>().ToArray());
"""


def offline_roundtrip(work, path, version):
    env = isolation(work)
    config = work / "NuGet.Config"
    tools = work / "tool"
    schema = work / "contract.json"
    consumer = work / "consumer"
    consumer.mkdir()

    def run(*args, expect=0, diagnostic=None):
        result = subprocess.run([str(arg) for arg in args], cwd=work, env=env, text=True, encoding="utf-8",
                                errors="replace", capture_output=True, timeout=120, check=False)
        if result.returncode != expect:
            raise RuntimeError(f"{args[0]} {args[1]} returned {result.returncode}, expected {expect}\n"
                               f"{result.stdout}\n{result.stderr}")
        if expect:
            require(not result.stdout and result.stderr.strip(), "Expected an error on stderr alone")
        if diagnostic:
            require(diagnostic in result.stderr, f"Missing CLI diagnostic {diagnostic!r}: {result.stderr}")
        return result.stdout.strip()

    run("dotnet", "tool", "install", TOOL, "--tool-path", tools, "--configfile", config, "--version", version)
    listing = run("dotnet", "tool", "list", "--tool-path", tools)
    require(any(line.lower().split() == [TOOL.lower(), version.lower(), "sharplink"] for line in listing.splitlines()),
            "Installed command or tool version differs from the candidate")
    installed = list(tools.rglob(f"{TOOL}.dll"))
    with ZipFile(path) as archive:
        require(len(installed) == 1 and installed[0].read_bytes() == archive.read(PREFIX + TOOL + ".dll"),
                "Installed entry assembly does not match the verified package")
    cli = tools / ("sharplink.exe" if os.name == "nt" else "sharplink")
    help_text = run(cli, "--help")
    require(all("sharplink " + cmd in help_text for cmd in ("pull", "list", "get", "call")), "Incomplete CLI help")

    def build(directory, *args):
        project = directory / "Probe.csproj"
        project.write_text(PROJECT, encoding="utf-8")
        (directory / "Program.cs").write_text(PROBE, encoding="utf-8")
        run("dotnet", "restore", project, "--configfile", config)
        run("dotnet", "build", project, "-c", "Release", "--no-restore")
        output = run("dotnet", directory / "bin/Release" / TFM / "Offline.Contracts.dll", *args)
        require(re.fullmatch("[0-9a-f]{32}", output), "Missing generated assembly identity")
        return output

    producer = work / "producer"
    producer.mkdir()
    (producer / "Contract.cs").write_text(CONTRACT, encoding="utf-8")
    original = build(producer, schema)
    source = consumer / "Contract.cs"
    pull = (cli, "pull", "--schema", schema, "--output", source)
    require(not run(*pull), "File output unexpectedly wrote to stdout")
    text = source.read_text(encoding="utf-8")
    require("public interface IStore " in text and "public sealed class Product" in text, "No pulled declarations")
    require(all(token in text for token in ("class TinyDto", "class OrderDto", "class BulkDto", "enum State : ulong",
                                            "Complete = 18446744073709551615,")), "Incomplete generated DTOs or enum")
    require(build(consumer) == original, "Pulled contract changed the generated assembly identity")
    previous = b"// Existing user edits\r\n"
    source.write_bytes(previous)
    entries = set(consumer.iterdir())

    def preserved():
        require(source.read_bytes() == previous and set(consumer.iterdir()) == entries,
                "A rejected pull replaced the old output or leaked its temporary file")

    run(*pull, expect=5)
    preserved()
    require(not run(*pull, "--force") and source.read_text(encoding="utf-8") == text,
            "An authorized replacement did not regenerate the expected source")
    source.write_bytes(previous)
    invalid = json.loads(schema.read_bytes())
    missing_enum = dict(invalid)
    del missing_enum["enums"]
    schema.write_text(json.dumps(missing_enum), encoding="utf-8")
    run(*pull, "--force", expect=2, diagnostic="Check types[")
    preserved()
    schema.write_bytes(b" " * (256 * 1024 + 1))
    run(*pull, "--force", expect=2, diagnostic="Check $.")
    preserved()
    malformed = json.loads(json.dumps(invalid))
    index, owner = next((i, t) for i, t in enumerate(malformed["types"]) if len(t.get("fields", ())) >= 2)
    owner["fields"][1]["name"] = owner["fields"][0]["name"]
    schema.write_text(json.dumps(malformed), encoding="utf-8")
    run(*pull, "--force", expect=2, diagnostic=f"Check types[{index}].fields[1].")
    preserved()
    stale = json.loads(json.dumps(invalid))
    stale["methods"][0]["signatureHash"] ^= 1
    schema.write_text(json.dumps(stale), encoding="utf-8")
    run(*pull, "--force", expect=2, diagnostic="Check methods[0].")
    preserved()
    invalid["assemblyName"] = "Offline.Contracts\n#error invalid"
    schema.write_text(json.dumps(invalid), encoding="utf-8")
    run(*pull, "--force", expect=2)
    preserved()
    return original


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("packages", type=Path, help="Dedicated tool output directory")
    parser.add_argument("--commit", required=True, help="Expected full Git commit SHA")
    parser.add_argument("--version", default=VERSION)
    parser.add_argument("--libraries", type=Path, default=ROOT / "artifacts/nuget")
    parser.add_argument("--sha256", help="Expected digest from a trusted, separate build inventory")
    parser.add_argument("--inspect-only", action="store_true", help="Only inspect metadata and payload. Never run .NET.")
    args = parser.parse_args()
    try:
        check_inputs(args.version, args.commit)
        original = candidate(args.packages, args.version)
        with tempfile.TemporaryDirectory(prefix="sharplink-cli-") as temp:
            work = Path(temp).resolve()
            feed = work / "feed"
            feed.mkdir()
            path = feed / original.name
            shutil.copyfile(original, path)
            digest = verify_package(path, args.version, args.commit, args.sha256)
            print(f"Verified {TOOL} {args.version} commit={args.commit} sha256={digest}", flush=True)
            if not args.inspect_only:
                verify_libraries(path, args.libraries, args.version, args.commit, work)
                verify_package_readmes(ROOT, args.version, [path, *args.libraries.glob("*.nupkg")])
                identity_hash = offline_roundtrip(work, path, args.version)
                print(f"CLI_PACKAGE_OFFLINE_PASS assembly={identity_hash}")
    except (OSError, ValueError, KeyError, AttributeError, TypeError, BadZipFile, ET.ParseError,
            RuntimeError, subprocess.TimeoutExpired) as exc:
        print(f"CLI verification failed: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
