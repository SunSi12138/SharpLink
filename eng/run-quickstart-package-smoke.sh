#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARTIFACT_DIR="${1:-$ROOT/artifacts/nuget}"
ARTIFACT_DIR="$(cd "$ARTIFACT_DIR" && pwd)"

shopt -s nullglob
sdk_packages=("$ARTIFACT_DIR"/SharpLink.Sdk.*.nupkg)
if [[ ${#sdk_packages[@]} -ne 1 ]]; then
  echo "Expected exactly one SharpLink.Sdk nupkg in $ARTIFACT_DIR." >&2
  exit 1
fi
package_name="$(basename "${sdk_packages[0]}")"
package_version="${package_name#SharpLink.Sdk.}"
package_version="${package_version%.nupkg}"

work_dir="$(mktemp -d "${TMPDIR:-/tmp}/sharplink-quickstart-package-smoke.XXXXXX")"
server_pid=""
cleanup() {
  if [[ -n "$server_pid" ]] && kill -0 "$server_pid" 2>/dev/null; then
    kill -TERM "$server_pid" 2>/dev/null || true
    wait "$server_pid" 2>/dev/null || true
  fi
  rm -rf "$work_dir"
}
trap cleanup EXIT

cp -R "$ROOT/samples/QuickStart.Contracts" "$work_dir/QuickStart.Contracts"
cp -R "$ROOT/samples/QuickStart.Server" "$work_dir/QuickStart.Server"
cp -R "$ROOT/samples/QuickStart.Client" "$work_dir/QuickStart.Client"
cp -R "$ROOT/samples/ProductionTemplate.Contracts" "$work_dir/ProductionTemplate.Contracts"
cp -R "$ROOT/samples/ProductionTemplate.Server" "$work_dir/ProductionTemplate.Server"
cp -R "$ROOT/samples/ProductionTemplate.Client" "$work_dir/ProductionTemplate.Client"

# Additional external-consumer lanes pin the compiler independently of the SDK
# used to build the package. These projects are outside the repository.
consumer_sdk="${SHARPLINK_CONSUMER_SDK_VERSION:-}"
consumer_tfm="${SHARPLINK_CONSUMER_TFM:-}"
consumer_json="${SHARPLINK_CONSUMER_JSON11:-false}"
case "$consumer_tfm" in ""|net10.0|net11.0) ;; *) echo "Invalid consumer TFM" >&2; exit 1 ;; esac
case "$consumer_json" in true|false) ;; *) echo "Invalid JSON 11 control flag" >&2; exit 1 ;; esac
if [[ -n "$consumer_sdk" ]]; then
  [[ $consumer_sdk =~ ^(10|11)\.[0-9]+\.[0-9]+$ ]] || exit 1
  printf '{"sdk":{"version":"%s","rollForward":"disable","allowPrerelease":false}}\n' "$consumer_sdk" > "$work_dir/global.json"
fi
# Set the copied projects' own TFM so restore, ProjectReference negotiation,
# build and run all agree. A global -p:TargetFramework does not retarget a
# referenced project when MSBuild selects that project's compatible framework.
if [[ -n "$consumer_tfm" ]]; then
  python3 - "$work_dir" "$consumer_tfm" <<'PYTHON'
from pathlib import Path
import sys

root, framework = sys.argv[1:]
for name in ("QuickStart.Contracts", "QuickStart.Server", "QuickStart.Client"):
    project = Path(root, name, name + ".csproj")
    source = project.read_text()
    original = "<TargetFramework>net10.0</TargetFramework>"
    if source.count(original) != 1:
        raise SystemExit(f"Expected one net10.0 target in {project}")
    project.write_text(source.replace(original, f"<TargetFramework>{framework}</TargetFramework>"))
PYTHON
fi
if [[ -n "$consumer_sdk" || "$consumer_json" == true ]]; then cd "$work_dir"; fi
if [[ -n "$consumer_sdk" && $(dotnet --version) != "$consumer_sdk" ]]; then
  echo "Unexpected external consumer SDK." >&2
  exit 1
fi
if [[ "$consumer_json" == true ]]; then
  # This is a real application PackageReference, independent of the compiler plug-in.
  python3 - <<'PYTHON'
from pathlib import Path

project = Path("QuickStart.Client/QuickStart.Client.csproj")
contents = project.read_text()
assert contents.count("</Project>") == 1
project.write_text(contents.replace("</Project>", """  <ItemGroup>
    <PackageReference Include="System.Text.Json" Version="11.0.1" />
  </ItemGroup>
</Project>"""))
program = Path("QuickStart.Client/Program.cs")
program.write_text(program.read_text() + """
if (typeof(System.Text.Json.JsonSerializer).Assembly.GetName().Version?.Major != 11 ||
    System.Text.Json.JsonSerializer.Deserialize<string>(
        System.Text.Json.JsonSerializer.Serialize(reply.Message)) != reply.Message)
    throw new InvalidOperationException("The application did not use JSON 11 for its own serialization.");
Console.WriteLine("QUICKSTART_APPLICATION_JSON11_PASS");
""")
PYTHON
fi

python3 -B "$ROOT/eng/package_inventory.py" --consumer-config "$ARTIFACT_DIR" "$work_dir/NuGet.config"

export NUGET_PACKAGES="$work_dir/.nuget-packages"
package_args=(
  -p:UseSharpLinkPackages=true
  -p:SharpLinkPackageVersion="$package_version"
)
if [[ -n "$consumer_sdk" ]]; then package_args+=("-p:EmitCompilerGeneratedFiles=true"); fi

restore_and_build() {
  local project="$1"
  dotnet restore "$project" \
    --force \
    --no-cache \
    --configfile "$work_dir/NuGet.config" \
    "${package_args[@]}"
  dotnet build "$project" \
    -c Release \
    --no-restore \
    -v minimal \
    "${package_args[@]}"
}

verify_consumer_dlls() {
  python3 - "$ARTIFACT_DIR" "$package_version" "$@" <<'PYTHON'
import json
from pathlib import Path
import sys
from zipfile import ZipFile

feed, version, project, tfm, *names = sys.argv[1:]
project = Path(project)
assets = json.loads((project / "obj/project.assets.json").read_text(encoding="utf-8-sig"))["targets"][tfm]
expected = {f"SharpLink.{name}/{version}" for name in names}
if int(version.split(".")[0]) >= 5 and "Client" in names:
    expected -= {f"SharpLink.Client/{version}", f"SharpLink.Server/{version}"}
    expected |= {f"SharpLink.Core/{version}", f"SharpLink.Sdk/{version}"}
actual = {identity for identity in assets if identity.casefold().startswith(("sharplink.", "sharplink/"))}
if expected != actual:
    raise SystemExit(f"Wrong {project.name} dependencies: {sorted(actual ^ expected)}")
for identity in sorted(expected):
    package = identity.split("/")[0]
    with ZipFile(Path(feed) / f"{package}.{version}.nupkg") as candidate:
        for assembly in (("SharpLink.Client", "SharpLink.Server") if package == "SharpLink.Core" else (package,)):
            asset = f"lib/{tfm}/{assembly}.dll"
            binary = project / f"bin/Release/{tfm}/{assembly}.dll"
            if asset not in assets[identity]["runtime"] or binary.read_bytes() != candidate.read(asset):
                raise SystemExit(f"Wrong {project.name} assembly: {identity} ({tfm})")
PYTHON
}

# Restore the 4.0 leaf packages without Emit. The consumer must get the matching
# Schema, Client, Server and ASP.NET Core references transitively on either TFM.
if [[ -n "$consumer_tfm" && "${package_version%%.*}" -ge 4 ]]; then
  consumer="$work_dir/InteropConsumer"
  mkdir "$consumer"
  cat > "$consumer/InteropConsumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>$consumer_tfm</TargetFramework>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SharpLink.DynamicClient" Version="[$package_version]" />
    <PackageReference Include="SharpLink.Interop.JsonRpc" Version="[$package_version]" />
  </ItemGroup>
</Project>
EOF
  cat > "$consumer/Program.cs" <<'CS'
using Microsoft.AspNetCore.Http;
using SharpLink.Client;
using SharpLink.DynamicClient;
using SharpLink.Interop.JsonRpc;
using SharpLink.Schema;
using SharpLink.Server;

await using var dispatcher = new JsonRpcBridgeDispatcher();
System.Type[] types = [typeof(HttpContext), typeof(SharpLinkSchemaCodec), typeof(SharpLinkDynamicClient),
                       typeof(SharpLinkClientBuilder), typeof(SharpLinkServerBuilder)];
System.Console.WriteLine("INTEROP_CONSUMER_PASS " + string.Join<System.Type>(", ", types));
CS
  restore_and_build "$consumer/InteropConsumer.csproj"
  verify_consumer_dlls "$consumer" "$consumer_tfm" Abstractions Client Runtime Server DynamicClient Interop.JsonRpc Schema
  dotnet "$consumer/bin/Release/$consumer_tfm/InteropConsumer.dll"
fi

# Install the JIT-only leaf in isolation, with no SDK, server, gateway or framework reference.
if [[ "$package_version" != 4.0.* && "${package_version%%.*}" -ge 4 ]]; then
  consumer="$work_dir/EmitConsumer"
  emit_tfm="${consumer_tfm:-net10.0}"
  mkdir "$consumer"
  cat > "$consumer/EmitConsumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>$emit_tfm</TargetFramework>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SharpLink.DynamicClient.Emit" Version="[$package_version]" />
  </ItemGroup>
</Project>
EOF
  cat > "$consumer/Program.cs" <<'CS'
using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using SharpLink.Abstractions;
using SharpLink.Client;
using SharpLink.DynamicClient;
using SharpLink.DynamicClient.Emit;
using SharpLink.Schema;

var schema = new SharpLinkContractSchema("Echo", "1", 42,
    [new("int", SchemaTypeKind.Int32), new("Args", SchemaTypeKind.Arguments, Fields: [new(0, "value", 0)])],
    [new("Value", 101, 123UL, 1, 0)]);
var document = new SharpLinkSchemaDocument(new(42, "Echo", new(1, 2)), SharpLinkSchemaCodec.Encode(schema));
await using var client = SharpLinkClientBuilder.Create().UseRequestTimeout().UseTcp("127.0.0.1", 1).BuildSchemaOnlyClient();
using var emit = new SharpLinkEmitClient(SharpLinkDynamicClient.Create(client, document));
var codec = emit.GetCodec(1);
var output = new ArrayBufferWriter<byte>();
codec.Serialize(emit.Create(1, 42), output);
if (codec.Deserialize(new ReadOnlySequence<byte>(output.WrittenMemory)) is not ITuple dto ||
    dto.Length != 1 || dto[0] is not 42 || !dto.GetType().Assembly.IsCollectible)
    throw new InvalidOperationException("Unexpected emitted DTO or binary round trip.");
Console.WriteLine("EMIT_CONSUMER_PASS");
CS
  restore_and_build "$consumer/EmitConsumer.csproj"
  verify_consumer_dlls "$consumer" "$emit_tfm" Abstractions Client Runtime DynamicClient DynamicClient.Emit Schema
  dotnet "$consumer/bin/Release/$emit_tfm/EmitConsumer.dll"
fi

restore_and_build "$work_dir/QuickStart.Contracts/QuickStart.Contracts.csproj"
restore_and_build "$work_dir/QuickStart.Server/QuickStart.Server.csproj"
restore_and_build "$work_dir/QuickStart.Client/QuickStart.Client.csproj"
if [[ -z "$consumer_sdk" ]]; then
  restore_and_build "$work_dir/ProductionTemplate.Contracts/ProductionTemplate.Contracts.csproj"
  restore_and_build "$work_dir/ProductionTemplate.Server/ProductionTemplate.Server.csproj"
  restore_and_build "$work_dir/ProductionTemplate.Client/ProductionTemplate.Client.csproj"
else
  # Exercise analyzer-private JSON reading, not just generated output. First
  # produce a real baseline, then force the same compiler to read it on rebuild.
  manifest="$(find "$work_dir/QuickStart.Contracts" -type f -name 'SharpLink.Contracts.sharplink.json' -print -quit)"
  if [[ -z "$manifest" ]]; then
    echo "The external contracts did not emit their JSON manifest." >&2
    exit 1
  fi
  cp "$manifest" "$work_dir/contract-baseline.json"
  dotnet build "$work_dir/QuickStart.Contracts/QuickStart.Contracts.csproj" -t:Rebuild -c Release --no-restore \
    "-p:SharpLinkContractBaseline=$work_dir/contract-baseline.json" "${package_args[@]}"
  for consumer in QuickStart.Client QuickStart.Server; do
    generated="$(find "$work_dir/$consumer/obj" -type f -path '*/SharpLink.Generator/*' -name '*.g.cs' -print -quit)"
    if [[ -z "$generated" ]]; then
      echo "$consumer did not produce SharpLink RPC source." >&2
      exit 1
    fi
  done
  if [[ -n "$consumer_tfm" ]]; then
    python3 - "$consumer_tfm" "$consumer_json" <<'PYTHON'
import json
from pathlib import Path
import sys

tfm, with_json = sys.argv[1:]
project = Path("QuickStart.Client")
targets = json.loads((project / "obj/project.assets.json").read_text())["targets"][tfm]
runtime = next(v for k, v in targets.items() if k.startswith(("SharpLink.Core/", "SharpLink.Client/")))
assert f"lib/{tfm}/SharpLink.Client.dll" in runtime["runtime"], runtime
deps = json.loads((project / f"bin/Release/{tfm}/QuickStart.Client.deps.json").read_text())
assert not any(name.startswith("SharpLink.Generator/") for name in deps["libraries"])
assert not any("analyzers/" in path for group in deps["targets"].values()
               for package in group.values() for path in package.get("runtime", {}))
if with_json == "true":
    assert "System.Text.Json/11.0.1" in deps["libraries"]
else:
    assert not any(name.startswith("System.Text.Json/") for name in deps["libraries"])
PYTHON
  fi
fi

if grep -F '"SharpLink.Runtime/' "$work_dir/QuickStart.Contracts/obj/project.assets.json" >/dev/null; then
  echo "QuickStart.Contracts unexpectedly restored SharpLink.Runtime." >&2
  exit 1
fi

if [[ -z "$(find "$NUGET_PACKAGES/sharplink.sdk" -path '*/analyzers/dotnet/cs/SharpLink.Generator.dll' -print -quit 2>/dev/null)" ]]; then
  echo "SharpLink.Sdk package did not provide SharpLink.Generator.dll as an analyzer." >&2
  exit 1
fi

server_log="$work_dir/server.log"
dotnet run \
  -c Release \
  --no-build \
  --no-restore \
  --project "$work_dir/QuickStart.Server/QuickStart.Server.csproj" \
  "${package_args[@]}" \
  -- --once >"$server_log" 2>&1 &
server_pid=$!

ready=false
for _ in {1..100}; do
  if grep -F 'QUICKSTART_SERVER_READY' "$server_log" >/dev/null 2>&1; then
    ready=true
    break
  fi
  if ! kill -0 "$server_pid" 2>/dev/null; then
    cat "$server_log" >&2
    echo "Quick Start server exited before becoming ready." >&2
    exit 1
  fi
  sleep 0.1
done
if [[ "$ready" != true ]]; then
  cat "$server_log" >&2
  echo "Timed out waiting for Quick Start server readiness." >&2
  exit 1
fi

client_output="$(dotnet run \
  -c Release \
  --no-build \
  --no-restore \
  --project "$work_dir/QuickStart.Client/QuickStart.Client.csproj" \
  "${package_args[@]}")"
printf '%s\n' "$client_output"
printf '%s\n' "$client_output" | grep -F 'QUICKSTART_CLIENT_PASS response=Hello, SharpLink!' >/dev/null
if [[ "$consumer_json" == true ]]; then
  printf '%s\n' "$client_output" | grep -F 'QUICKSTART_APPLICATION_JSON11_PASS' >/dev/null
fi

stopped=false
for _ in {1..100}; do
  if ! kill -0 "$server_pid" 2>/dev/null; then
    stopped=true
    break
  fi
  sleep 0.1
done
if [[ "$stopped" != true ]]; then
  cat "$server_log" >&2
  echo "Quick Start server did not complete graceful shutdown after the smoke RPC." >&2
  exit 1
fi
wait "$server_pid"
server_pid=""
cat "$server_log"
grep -F 'QUICKSTART_SERVER_STOPPED' "$server_log" >/dev/null

echo "QUICKSTART_PACKAGE_SMOKE_PASS version=$package_version"
