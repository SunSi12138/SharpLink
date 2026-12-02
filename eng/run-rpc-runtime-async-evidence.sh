#!/usr/bin/env bash
set -euo pipefail

if (( $# < 2 || $# > 3 )) || [[ ${3:-} != "" && ${3:-} != --smoke && ${3:-} != --prepare-only ]]; then
  echo "Usage: DOTNET10=/path/to/dotnet DOTNET11=/path/to/dotnet $0 SOURCE_REF NEW_OUTPUT_DIR [--smoke|--prepare-only]" >&2
  exit 2
fi

root="$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
cd "$root"
[[ -z "$(git status --porcelain)" ]] || { echo "Use a clean evidence-tool checkout." >&2; exit 2; }
source_commit="$(git rev-parse --verify --end-of-options "$1^{commit}")"
source_tree="$(git rev-parse "$source_commit^{tree}")"
tool_commit="$(git rev-parse HEAD)"
output="$(realpath -m -- "$2")"
[[ "$output" != "$root" && "$output" != "$root/"* && ! -e "$output" ]] ||
  { echo "Use a new output directory outside the checkout: $output" >&2; exit 2; }
mode="${3:-}"
mkdir "$output"
scratch="$(mktemp -d)"
trap 'rm -rf -- "$scratch"' EXIT
{
  echo "source_commit=$source_commit"
  echo "source_tree=$source_tree"
  echo "tool_commit=$tool_commit"
  echo "mode=${mode:---build-and-verify}"
  echo "started_utc=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  uname -a
} > "$output/provenance.txt"

# The stock sources are never built/retargeted in place. Both net11 rows
# get the same four temporary TFM edits; only the third gets compiler opt-in.
git archive --format=tar "$source_commit" > "$scratch/source.tar"
rows=(net10 net11-default net11-feature)
for row in "${rows[@]}"; do
  work="$scratch/$row"
  mkdir "$work" "$output/$row"
  tar -xf "$scratch/source.tar" -C "$work"
  (
    cd "$work"
    python3 - "$row" <<'PY'
import hashlib
import pathlib
import sys

row = sys.argv[1]
if row == "net10":
    print("Stock target frameworks and global.json; no feature opt-in.")
    sys.exit(0)
files = [
    "Directory.Build.props",
    "src/SharpLink.Runtime/SharpLink.Runtime.csproj",
    "test/SharpLink.DynamicContracts/SharpLink.DynamicContracts.csproj",
    "test/SharpLink.DynamicServices/SharpLink.DynamicServices.csproj",
]
for file in files:
    path = pathlib.Path(file)
    original = path.read_bytes()
    if original.count(b">net10.0</TargetFramework>") != 1:
        sys.exit(f"Review changed target framework: {file}")
    result = original.replace(b">net10.0</TargetFramework>", b">net11.0</TargetFramework>")
    if row == "net11-feature" and file == "Directory.Build.props":
        anchor = b"        <Nullable>enable</Nullable>"
        if b"runtime-async" in result or result.count(anchor) != 1:
            sys.exit("Review changed evidence feature anchor")
        condition = b"'$(MSBuildProjectName)' != 'SharpLink.Generator'"
        setting = b'        <Features Condition="' + condition + b'">runtime-async=on</Features>'
        result = result.replace(anchor, setting + b"\n" + anchor)
    path.write_bytes(result)
    print(file, hashlib.sha256(original).hexdigest(), "->", hashlib.sha256(result).hexdigest())
pin = pathlib.Path("eng/net11/global.json").read_bytes()
pathlib.Path("global.json").write_bytes(pin)
print("global.json from eng/net11/global.json:", hashlib.sha256(pin).hexdigest())
PY
  ) > "$output/$row/source-overrides.txt"
done

if [[ "$mode" == --prepare-only ]]; then
  echo "PREPARED ONLY: source transform receipts written; no build, metadata verification, or smoke ran."
  exit 0
fi

dotnet10="$(realpath -- "$(command -v "${DOTNET10:-dotnet}")")"
dotnet11="$(realpath -- "$(command -v "${DOTNET11:-dotnet}")")"
project="test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj"
tool="$scratch/tool"
mkdir "$tool"
cp -- "$scratch/net10/global.json" "$tool/"
cp -- eng/net11/m02-evidence/{M02Evidence.csproj,Program.cs} "$tool/"
build_flags=(-c Release -m:1 /nodeReuse:false -p:UseSharedCompilation=false)

# Resolve the SDK in each source root (not from the invocation directory).
# The source's net10 roll-forward rules apply; net11 is exact by design.
for row in "${rows[@]}"; do
  work="$scratch/$row"
  host="$dotnet10"
  [[ "$row" == net10 ]] || host="$dotnet11"
  (
    cd "$work"
    actual="$("$host" --version)"
    if [[ "$row" == net10 ]]; then
      [[ "$actual" == 10.0.* ]] || { echo "Expected the source's .NET 10 SDK, found $actual"; exit 1; }
    else
      pinned="$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"])')"
      [[ "$pinned" == 11.0.* && "$actual" == "$pinned" ]] ||
        { echo "Expected the pinned .NET 11 SDK $pinned, found $actual"; exit 1; }
    fi
    echo "sdk=$actual"
    "$host" --info
  ) > "$output/$row/dotnet-info.txt" 2>&1
done

(
  cd "$tool"
  "$dotnet10" build M02Evidence.csproj "${build_flags[@]}"
) 2>&1 | tee "$output/metadata-tool-build.log"
checker="$tool/bin/Release/net10.0/M02Evidence.dll"

for row in "${rows[@]}"; do
  work="$scratch/$row"
  host="$dotnet10"
  tfm=net10.0
  extra=()
  if [[ "$row" != net10 ]]; then
    host="$dotnet11"
    tfm=net11.0
    # Keep NU1510 visible in this retarget experiment only.
    extra=(-p:WarningsNotAsErrors=NU1510)
  fi
  (cd "$work"; "$host" build "$project" "${build_flags[@]}" "${extra[@]}")     2>&1 | tee "$output/$row/build.log"
  binary_dir="$work/test/SharpLink.Benchmarks/bin/Release/$tfm"
  "$dotnet10" "$checker" verify "$binary_dir" "$row" 2>&1 | tee "$output/$row/lowering.tsv"

  # Verify rejects even a well-formed DLL set used with the wrong lowering label.
  if [[ "$row" == net11-default ]]; then
    if "$dotnet10" "$checker" verify "$binary_dir" net11-feature       > "$output/$row/wrong-label.log" 2>&1; then
      echo "The metadata verifier accepted net11-default binaries as feature-enabled." >&2
      exit 1
    fi
    grep -Fq 'unexpected lowering' "$output/$row/wrong-label.log"
  fi

  (cd "$work"; python3 - <<'PY'
import json
import pathlib

for file in sorted(pathlib.Path().glob("**/obj/project.assets.json")):
    assets = json.loads(file.read_text())
    for target, libraries in sorted(assets["targets"].items()):
        for library, entry in sorted(libraries.items()):
            if entry["type"] == "package":
                print(file.parent.parent, target, library, sep="\t")
PY
  ) > "$output/$row/packages.tsv"
done

diff -u "$output/net11-default/packages.tsv" "$output/net11-feature/packages.tsv"   > "$output/net11-package-difference.txt"

if [[ "$mode" == --smoke ]]; then
  for row in "${rows[@]}"; do
    host="$dotnet10"
    tfm=net10.0
    if [[ "$row" != net10 ]]; then host="$dotnet11"; tfm=net11.0; fi
    binary_dir="$scratch/$row/test/SharpLink.Benchmarks/bin/Release/$tfm"
    timeout 45s "$host" exec --runtimeconfig "$binary_dir/SharpLink.Benchmarks.runtimeconfig.json"        "$checker" smoke "$binary_dir" "$row" 2>&1 | tee "$output/$row/smoke.log"
  done
fi

printf 'M02 lowering evidence complete (%s). No performance or allocation qualification.\n' "${mode:-build-and-verify}"
