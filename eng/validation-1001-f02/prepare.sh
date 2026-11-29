#!/usr/bin/env bash
set -euo pipefail

dotnet="$1"
evidence="$2"
trees="$3"
harness="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
mkdir -p "$evidence"/{allocation,timing} "$trees"
mapfile -t commits < <(python3 - "$harness" <<'PY'
import json
from pathlib import Path
import sys

root = Path(sys.argv[1])
allocation = json.loads((root / "allocation/plan.json").read_text())
timing = json.loads((root / "timing/plan.json").read_text())
for key in ("base", "candidate", "runtime", "sdk"):
    if allocation[key] != timing[key]:
        raise SystemExit(f"Unexpected plan mismatch at {key}.")
print(timing["base"])
print(timing["candidate"])
print(timing["sdk"])
PY
)
[[ "${#commits[@]}" -eq 3 ]]
[[ "$(git rev-parse HEAD^)" == "${commits[1]}" ]]
[[ "$(git rev-parse HEAD^^)" == "${commits[0]}" ]]
for arm in base candidate; do
    source="${commits[0]}"
    if [[ "$arm" == candidate ]]; then source="${commits[1]}"; fi
    tree="$trees/$arm"
    git worktree add --detach "$tree" "$source"
    for lane in allocation timing; do
        cell="$evidence/$lane/$arm"
        mkdir -p "$cell"
        cp "$harness/$lane/"{MetricStatus.csproj,Program.cs} "$cell/"
        dependency_flags=()
        if [[ "$lane" == timing ]]; then dependency_flags+=(--no-dependencies); fi
        (
            cd "$tree"
            [[ "$("$dotnet" --version)" == "${commits[2]}" ]]
            "$dotnet" --info > "$cell/dotnet-info.txt"
            "$dotnet" build "$cell/MetricStatus.csproj" -c Release "${dependency_flags[@]}" \
                -m:1 -nodeReuse:false -p:UseSharedCompilation=false -p:NuGetAudit=true \
                -p:NuGetAuditMode=all -p:"SharpLinkTree=$tree" -o "$cell/bin"
        ) 2>&1 | tee "$cell/build.log"
        if [[ "$lane" == timing ]]; then
            cp "$evidence/allocation/$arm/bin/SharpLink.Abstractions.dll" "$cell/bin/"
            cmp "$evidence/allocation/$arm/bin/SharpLink.Abstractions.dll" "$cell/bin/SharpLink.Abstractions.dll"
        fi
    done
done
