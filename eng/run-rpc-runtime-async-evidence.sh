#!/usr/bin/env bash
set -euo pipefail

# These isolated fixtures compare the original project-local layout, including obj.
unset SharpLinkBuildRoot

if (( $# < 2 || $# > 3 )) || [[ ${3:-} != "" && ${3:-} != --smoke && ${3:-} != --prepare-only ]]; then
  echo "Usage: DOTNET10=/path/to/dotnet DOTNET11=/path/to/dotnet $0 SOURCE_REF NEW_OUTPUT_DIR [--smoke|--prepare-only]" >&2
  exit 2
fi

cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
root="$(pwd -P)"
[[ -z "$(git status --porcelain)" ]] || { echo "Use a clean evidence-tool checkout." >&2; exit 2; }
source_commit="$(git rev-parse --verify --end-of-options "$1^{commit}")"
source_tree="$(git rev-parse "$source_commit^{tree}")"
tool_commit="$(git rev-parse HEAD)"
output="$(realpath -m -- "$2")"
reject_output() { echo "Use a new output directory outside the checkout: $output" >&2; exit 2; }
[[ ! -e "$output" ]] || reject_output
# Compare directory identity rather than spelling (e.g. NTFS case aliases).
ancestor="$output"
while :; do
  [[ ! "$ancestor" -ef "$root" ]] || reject_output
  parent="$(dirname -- "$ancestor")"
  [[ "$parent" != "$ancestor" ]] || break
  ancestor="$parent"
done
mode="${3:-}"
mkdir "$output"
scratch="$(mktemp -d -- "$output/.build.XXXXXX")"
trap 'rm -rf -- "$scratch"' EXIT
{
  echo "source_commit=$source_commit"
  echo "source_tree=$source_tree"
  echo "tool_commit=$tool_commit"
  echo "mode=${mode:---build-and-verify}"
  echo "started_utc=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  uname -a
} > "$output/provenance.txt"

python="${PYTHON:-python3}"
# Detect the source's build contract, not the SDK that happens to be on PATH.
sdk_major="$(git show "$source_commit:global.json" | "$python" -c 'import json,sys; print(json.load(sys.stdin)["sdk"]["version"].split(".")[0])' | tr -d '\r')"
case "$sdk_major" in
  10) profile=historical ;;
  11) profile=shipping ;;
  *) echo "Review the SDK $sdk_major source graph before collecting M02 evidence." >&2; exit 2 ;;
esac
echo "source_profile=$profile" >> "$output/provenance.txt"
git archive --format=tar "$source_commit" > "$scratch/source.tar"
rows=(net10 net11-default net11-feature)
for row in "${rows[@]}"; do
  work="$scratch/$row"
  mkdir "$work" "$output/$row"
  tar -xf "$scratch/source.tar" -C "$work"
  (
    cd "$work"
    "$python" - "$row" "$profile" <<'PY'
import pathlib
import sys

row, profile = sys.argv[1:]
pin = pathlib.Path("eng/net11/global.json").read_bytes()
if profile == "shipping" or row != "net10":
    pathlib.Path("global.json").write_bytes(pin)
    print("Use the source's exact eng/net11/global.json SDK pin.")
if row == "net10":
    print("Stock target frameworks; no feature opt-in.")
    sys.exit(0)

if profile == "shipping":
    # Shipping ProjectReferences already select their matching inner TFM. Only retarget the
    # four non-shipping projects that build the executable and its local plugin fixture.
    files = ["test/SharpLink." + name + "/SharpLink." + name + ".csproj"
             for name in ("Benchmarks", "LoadTestBase", "DynamicContracts", "DynamicServices")]
    for file in files:
        path = pathlib.Path(file)
        original = path.read_bytes()
        if b">net10.0</TargetFramework>" in original:
            anchor = b">net10.0</TargetFramework>"
            replacement = b">net11.0</TargetFramework>"
        else:
            if b"<TargetFramework" in original:
                sys.exit(f"Review changed consumer framework: {file}")
            anchor = b"<PropertyGroup>"
            replacement = b"<PropertyGroup>\n    <TargetFramework>net11.0</TargetFramework>"
        if original.count(anchor) != 1:
            sys.exit(f"Review changed consumer framework: {file}")
        path.write_bytes(original.replace(anchor, replacement))
        print(file, "=> net11.0")
    # Directory.Build.targets is imported after the project declares its final TFM.
    with pathlib.Path("Directory.Build.targets").open("x", encoding="utf-8") as overlay:
        overlay.write("""<Project>
  <PropertyGroup Condition="'$(M02RuntimeAsync)' == 'true' and '$(TargetFramework)' == 'net11.0'">
    <Features>$(Features);runtime-async=on</Features>
  </PropertyGroup>
</Project>
""")
    print("Both net11 rows use the same Directory.Build.targets; only net11-feature sets M02RuntimeAsync=true.")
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
    print(file, "=> net11.0")
PY
  ) > "$output/$row/source-overrides.txt"
done

if [[ "$mode" == --prepare-only ]]; then
  echo "PREPARED ONLY: source transform receipts written; no build, metadata verification, or smoke ran."
  exit 0
fi

dotnet11="$(realpath -- "$(command -v "${DOTNET11:-dotnet}")")"
dotnet10="$dotnet11"
if [[ "$profile" == historical ]]; then
  dotnet10="$(realpath -- "$(command -v "${DOTNET10:-dotnet}")")"
fi
project="test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj"
tool="$scratch/tool"
mkdir "$tool"
cp -- "$scratch/net10/global.json" "$tool/"
cp -- eng/net11/m02-evidence/{M02Evidence.csproj,Program.cs} "$tool/"
build_flags=(-c Release -m:1 -nr:false -p:UseSharedCompilation=false)

# Resolve the SDK in each source root (not from the invocation directory).
# The source's net10 roll-forward rules apply; net11 is exact by design.
for row in "${rows[@]}"; do
  work="$scratch/$row"
  host="$dotnet10"
  [[ "$row" == net10 ]] || host="$dotnet11"
  (
    cd "$work"
    actual="$("$host" --version | tr -d '\r')"
    if [[ "$row" == net10 && "$profile" == historical ]]; then
      [[ "$actual" == 10.0.* ]] || { echo "Expected the source's .NET 10 SDK, found $actual"; exit 1; }
    else
      pinned="$("$python" -c 'import json; print(json.load(open("global.json"))["sdk"]["version"])' | tr -d '\r')"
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
    # The historical net11 package graph emits a prune warning under the newer SDK.
    [[ "$profile" != historical ]] || extra=(-p:WarningsNotAsErrors=NU1510)
    if [[ "$profile" == shipping && "$row" == net11-feature ]]; then extra+=(-p:M02RuntimeAsync=true); fi
  fi
  (cd "$work"; "$host" build "$project" "${build_flags[@]}" "${extra[@]}")     2>&1 | tee "$output/$row/build.log"
  binary_dir="$work/test/SharpLink.Benchmarks/bin/Release/$tfm"
  verify_args=()
  [[ "$profile" != shipping ]] || verify_args=(--shipping)
  "$dotnet10" "$checker" verify "$binary_dir" "$row" "${verify_args[@]}" 2>&1 | tee "$output/$row/lowering.tsv"

  # Verify rejects even a well-formed DLL set used with the wrong lowering label.
  if [[ "$row" == net11-default ]]; then
    if "$dotnet10" "$checker" verify "$binary_dir" net11-feature "${verify_args[@]}" > "$output/$row/wrong-label.log" 2>&1; then
      echo "The metadata verifier accepted net11-default binaries as feature-enabled." >&2
      exit 1
    fi
    grep -Fq 'unexpected lowering' "$output/$row/wrong-label.log"
  fi

  cp "$binary_dir/SharpLink.Benchmarks.deps.json" "$binary_dir/SharpLink.Benchmarks.runtimeconfig.json" "$output/$row/"
  cp "$work"/test/SharpLink.Benchmarks/obj/Generated/*/*/SharpLink_Benchmarks_IClientBridgeRpc_00FD15F4541AF223_Stub.g.cs "$output/$row/"
  (cd "$work"; "$python" - <<'PY'
import json
import pathlib

for file in sorted(pathlib.Path().glob("**/obj/project.assets.json")):
    assets = json.loads(file.read_text())
    for target, libraries in sorted(assets["targets"].items()):
        for library, entry in sorted(libraries.items()):
            if entry["type"] == "package":
                print(file.parent.parent.as_posix(), target, library, json.dumps(entry, sort_keys=True), sep="\t")
PY
  ) > "$output/$row/packages.tsv"
done

diff -u "$output/net11-default/packages.tsv" "$output/net11-feature/packages.tsv"   > "$output/net11-package-difference.txt"
diff -u "$output"/net11-{default,feature}/SharpLink_Benchmarks_IClientBridgeRpc_00FD15F4541AF223_Stub.g.cs > "$output/net11-generated-stub-difference.txt"

if [[ "$mode" == --smoke ]]; then
  for row in "${rows[@]}"; do
    host="$dotnet10"
    tfm=net10.0
    if [[ "$row" != net10 ]]; then host="$dotnet11"; tfm=net11.0; fi
    binary_dir="$scratch/$row/test/SharpLink.Benchmarks/bin/Release/$tfm"
    cp "$checker" "$binary_dir/M02Evidence.dll"
    timeout 45s "$host" exec --runtimeconfig "$binary_dir/SharpLink.Benchmarks.runtimeconfig.json" \
      --depsfile "$binary_dir/SharpLink.Benchmarks.deps.json" \
      "$binary_dir/M02Evidence.dll" smoke "$binary_dir" "$row" 2>&1 | tee "$output/$row/smoke.log"
  done
fi

printf 'M02 lowering evidence complete (%s). No performance or allocation qualification.\n' "${mode:-build-and-verify}"
