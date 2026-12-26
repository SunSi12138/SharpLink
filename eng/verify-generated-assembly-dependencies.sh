#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIGURATION="${SHARPLINK_CONFIGURATION:-Release}"
TARGET_FRAMEWORK="${SHARPLINK_TARGET_FRAMEWORK:-net10.0}"
SCANNER="$ROOT/test/SharpLink.GeneratedAssemblyScanner/SharpLink.GeneratedAssemblyScanner.csproj"

output_dir() {
  python3 "$ROOT/eng/build_layout.py" bin "$1" --configuration "$CONFIGURATION" --tfm "$TARGET_FRAMEWORK"
}

assemblies=(
  "$(output_dir demo/MultiCluster.Orders.Contracts)/MultiCluster.Orders.Contracts.dll"
  "$(output_dir demo/MultiCluster.Payments.Contracts)/MultiCluster.Payments.Contracts.dll"
  "$(output_dir demo/SeparatedContracts)/SeparatedContracts.dll"
  "$(output_dir test/SharpLink.AotContracts)/SharpLink.AotContracts.dll"
  "$(output_dir test/SharpLink.AotServices)/SharpLink.AotServices.dll"
  "$(output_dir test/SharpLink.DynamicContracts)/SharpLink.DynamicPlugin.Contracts.dll"
  "$(output_dir test/SharpLink.DynamicServices)/SharpLink.DynamicPlugin.Services.dll"
  "$(output_dir test/SharpLink.ReplacementContracts)/SharpLink.DynamicPlugin.Contracts.dll"
  "$(output_dir test/SharpLink.ReplacementServices)/SharpLink.DynamicPlugin.Services.dll"
)

for assembly in "${assemblies[@]}"; do
  if [[ ! -f "$assembly" ]]; then
    echo "Generated assembly dependency gate could not find '$assembly'." >&2
    echo "Build Sharplink.slnx in $CONFIGURATION before running this gate." >&2
    exit 2
  fi
done

dotnet run \
  --project "$SCANNER" \
  -c "$CONFIGURATION" \
  --no-build \
  --no-restore \
  -- \
  --verify-clean \
  "${assemblies[@]}"
