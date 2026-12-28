#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
smoke="$root/test/SharpLink.PackageSmoke"
version="$(python3 -c 'import sys, xml.etree.ElementTree as E; print(E.parse(sys.argv[1]).findtext(".//VersionPrefix"))' "$root/Directory.Build.props")"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
export DOTNET_CLI_UI_LANGUAGE=en-US
project="$work/SizedCodecBoundary.csproj"

cat > "$project" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="SharpLink.Sdk" Version="[$version]" />
    <PackageReference Include="SharpLink.Runtime" Version="[$version]" />
  </ItemGroup>
</Project>
EOF
# The standalone consumer needs the same ABI 6 imports as the packaged smoke project.
cp "$smoke/GlobalUsings.cs" "$smoke/SizedCodecPackageProbe.cs" "$work/"
printf 'SharpLink.PackageSmoke.SizedCodecPackageProbe.Run();\n' > "$work/Program.cs"
dotnet restore "$project" --configfile "$smoke/NuGet.config"

for tfm in net10.0 net11.0; do
    dotnet run --project "$project" -c Release -f "$tfm" --no-restore | tee "$work/positive-$tfm.log"
    grep -Fx 'SIZED_CODEC_PACKAGE_PASS size+snapshot+round-trip' "$work/positive-$tfm.log" >/dev/null

    cat > "$work/RemovedSizingSwitch.cs" <<'EOF'
internal static class RemovedSizingSwitch
{
    internal static void Use()
    {
        _ = global::SharpLink.Abstractions.RpcGeneratedCodecSizing.IsSuppressed;
        global::SharpLink.Abstractions.RpcGeneratedCodecSizing.Enter();
        global::SharpLink.Abstractions.RpcGeneratedCodecSizing.Exit();
        _ = global::SharpLink.Abstractions.Generated.RpcGeneratedCodecSizing.IsSuppressed;
        global::SharpLink.Abstractions.Generated.RpcGeneratedCodecSizing.Enter();
        global::SharpLink.Abstractions.Generated.RpcGeneratedCodecSizing.Exit();
    }
}
EOF
    log="$work/negative-$tfm.log"
    if dotnet build "$project" -c Release -f "$tfm" --no-restore > "$log" 2>&1; then
        echo "$tfm unexpectedly compiles the removed sizing switch." >&2
        exit 1
    fi
    python3 - "$log" <<'PY'
import re
import sys
from pathlib import Path

log = Path(sys.argv[1]).read_text()
errors = [line for line in log.splitlines() if re.search(r"\berror [A-Z]+\d+:", line)]
locations = set()
for line in errors:
    match = re.search(r"RemovedSizingSwitch\.cs\((\d+),\d+\): error CS0234:.*'RpcGeneratedCodecSizing'", line)
    if match is None:
        sys.exit(log)
    locations.add(int(match[1]))
if locations != {5, 6, 7, 8, 9, 10}:
    sys.exit(log)
PY
    rm "$work/RemovedSizingSwitch.cs"
    echo "$tfm SIZING_SWITCH_REMOVAL_PASS CS0234 x6"
done
