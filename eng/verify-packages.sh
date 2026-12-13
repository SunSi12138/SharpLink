#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ARTIFACT_DIR="${1:-$ROOT/artifacts/nuget}"
ARTIFACT_DIR="$(cd "$ARTIFACT_DIR" && pwd)"
EXPECTED_COMMIT="$(git -C "$ROOT" rev-parse HEAD)"
EXPECTED_VERSION="${2:-}"

if [[ "${SHARPLINK_ALLOW_DIRTY_PACKAGE_VERIFY:-false}" != "true" ]] &&
   [[ -n "$(git -C "$ROOT" status --short)" ]]; then
  echo "Package identity verification requires a clean worktree." >&2
  exit 1
fi

PACKAGES=(
  SharpLink.Abstractions
  SharpLink.Client
  SharpLink.Compression.Zstd
  SharpLink.Hosting
  SharpLink.Runtime
  SharpLink.Sdk
  SharpLink.Serializer.SharpPack
  SharpLink.Server
)

# Reject obsolete and stray packages as well as missing expected packages.
shopt -s nullglob dotglob
package_files=("$ARTIFACT_DIR/"*.nupkg "$ARTIFACT_DIR/"*.snupkg)
shopt -u nullglob dotglob
if (( ${#package_files[@]} != 2 * ${#PACKAGES[@]} )); then
  echo "Expected exactly ${#PACKAGES[@]} package and symbol pairs, with no extra archives." >&2
  exit 1
fi

for package_id in "${PACKAGES[@]}"; do
  nupkg_candidates=("$ARTIFACT_DIR/$package_id."*.nupkg)
  snupkg_candidates=("$ARTIFACT_DIR/$package_id."*.snupkg)
  if [[ ${#nupkg_candidates[@]} -ne 1 || ! -f "${nupkg_candidates[0]}" ]]; then
    echo "Expected exactly one $package_id nupkg in $ARTIFACT_DIR." >&2
    exit 1
  fi
  if [[ ${#snupkg_candidates[@]} -ne 1 || ! -f "${snupkg_candidates[0]}" ]]; then
    echo "Expected exactly one $package_id snupkg in $ARTIFACT_DIR." >&2
    exit 1
  fi

  nupkg="${nupkg_candidates[0]}"
  snupkg="${snupkg_candidates[0]}"
  version="${nupkg#"$ARTIFACT_DIR/$package_id."}"
  version="${version%.nupkg}"
  if [[ -z "$EXPECTED_VERSION" ]]; then
    EXPECTED_VERSION="$version"
  elif [[ "$version" != "$EXPECTED_VERSION" ]]; then
    echo "$package_id has version $version; expected $EXPECTED_VERSION." >&2
    exit 1
  fi

  for tfm in net10.0 net11.0; do
    unzip -Z1 "$nupkg" | grep -Fx "lib/$tfm/$package_id.dll" >/dev/null
    unzip -Z1 "$nupkg" | grep -Fx "lib/$tfm/$package_id.xml" >/dev/null
    unzip -Z1 "$snupkg" | grep -Fx "lib/$tfm/$package_id.pdb" >/dev/null
  done
  unzip -Z1 "$nupkg" | grep -Fx "sharplink-icon.png" >/dev/null
  python3 "$ROOT/eng/verify-package-identities.py" "$nupkg" "$snupkg" "$package_id" "$EXPECTED_VERSION" "$EXPECTED_COMMIT"
done

python3 - "$ARTIFACT_DIR/SharpLink.Sdk.$EXPECTED_VERSION.nupkg" \
  "$ROOT/src/SharpLink.Generator/SharpLink.Generator.AnalyzerDependencies.props" <<'PYTHON'
import sys
import xml.etree.ElementTree as ET
from zipfile import ZipFile

prefix = "analyzers/dotnet/cs/"
expected = {prefix + "SharpLink.Generator.dll"}
deps = ET.parse(sys.argv[2])
for item in deps.findall(".//_SharpLinkAnalyzerDependencyName"):
    expected.update(prefix + name + ".dll" for name in item.attrib["Include"].split(";"))
with ZipFile(sys.argv[1]) as sdk:
    actual = [name for name in sdk.namelist() if name.startswith(prefix) and name.endswith(".dll")]
    if set(actual) != expected or len(actual) != len(expected):
        raise SystemExit(f"Wrong analyzer closure: expected {sorted(expected)}, got {sorted(actual)}")
    required = {"build/SharpLink.Sdk.targets", "buildTransitive/SharpLink.Sdk.targets",
                "notices/SharpLink.Generator/MIT-LICENSE.TXT"}
    for item in deps.findall(".//_SharpLinkAnalyzerNoticePackage"):
        required.update(f"notices/SharpLink.Generator/{name}-THIRD-PARTY-NOTICES.TXT"
                        for name in item.attrib["Include"].split(";"))
    for name in sorted(required):
        if sdk.namelist().count(name) != 1:
            raise SystemExit(f"Expected exactly one {name} in SharpLink.Sdk.")
    spec = ET.fromstring(sdk.read("SharpLink.Sdk.nuspec"))
    private = {name[len(prefix):-4].casefold() for name in expected}
    if any(node.attrib["id"].casefold() in private for node in spec.findall(".//{*}dependency")):
        raise SystemExit("Compiler-private analyzer assemblies must not be SDK consumer dependencies.")
PYTHON
unzip -p "$ARTIFACT_DIR/SharpLink.Sdk.$EXPECTED_VERSION.nupkg" SharpLink.Sdk.nuspec |
  grep -F "<dependency id=\"SharpLink.Abstractions\" version=\"$EXPECTED_VERSION\"" >/dev/null
if unzip -p "$ARTIFACT_DIR/SharpLink.Sdk.$EXPECTED_VERSION.nupkg" SharpLink.Sdk.nuspec |
   grep -F '<dependency id="SharpLink.Runtime"' >/dev/null; then
  echo "SharpLink.Sdk must not depend on SharpLink.Runtime." >&2
  exit 1
fi

if unzip -p "$ARTIFACT_DIR/SharpLink.Abstractions.$EXPECTED_VERSION.nupkg" SharpLink.Abstractions.nuspec |
   grep -F '<dependency id="SharpLink.Sdk"' >/dev/null; then
  echo "SharpLink.Abstractions must not depend on SharpLink.Sdk." >&2
  exit 1
fi

if unzip -p "$ARTIFACT_DIR/SharpLink.Abstractions.$EXPECTED_VERSION.nupkg" SharpLink.Abstractions.nuspec |
   grep -F '<dependency id="Microsoft.Extensions.DependencyInjection.Abstractions"' >/dev/null; then
  echo "SharpLink.Abstractions must not depend on Microsoft.Extensions.DependencyInjection.Abstractions." >&2
  exit 1
fi

if ! unzip -p "$ARTIFACT_DIR/SharpLink.Hosting.$EXPECTED_VERSION.nupkg" SharpLink.Hosting.nuspec |
   grep -F "<dependency id=\"SharpLink.Runtime\" version=\"$EXPECTED_VERSION\"" >/dev/null; then
  echo "SharpLink.Hosting must directly depend on SharpLink.Runtime $EXPECTED_VERSION." >&2
  exit 1
fi

# Full public/protected signatures are checked by verify-public-api.sh against eng/public-api/3.0.0.
# Keep this independent packed XML documentation check for the documented Runtime configuration.
for tfm in net10.0 net11.0; do
  unzip -p "$ARTIFACT_DIR/SharpLink.Runtime.$EXPECTED_VERSION.nupkg" "lib/$tfm/SharpLink.Runtime.xml" |
    grep -F '<member name="P:SharpLink.Runtime.SharpLinkFlowControlOptions.MaxPreCreditSerializedBytes">' >/dev/null
done

runtime_package="$ARTIFACT_DIR/SharpLink.Runtime.$EXPECTED_VERSION.nupkg"
if unzip -Z1 "$runtime_package" | grep -E '^buildTransitive/SharpLink.Runtime.(targets|TrimSuppressions.xml)$'; then
  echo "Runtime must not ship the removed UnsafeBlit reflection feature switch or trim suppression." >&2
  exit 1
fi

echo "Verified ${#PACKAGES[@]} package and symbol pairs for $EXPECTED_VERSION at $EXPECTED_COMMIT."
