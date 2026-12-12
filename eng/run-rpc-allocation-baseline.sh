#!/usr/bin/env bash
set -euo pipefail

if (( $# < 1 )); then
  printf 'Usage: %s OUTPUT_DIR [--profile sync-timed|pending-timed|sync-untimed] [runner options]\n' "$0" >&2
  exit 2
fi
output="$(realpath -m -- "$1")"
shift
root="$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
cd "$root"
if [[ -n "$(git status --porcelain)" ]]; then
  echo "The M01 evidence runner requires a clean Git checkout." >&2
  exit 2
fi
if [[ -e "$output" ]]; then
  echo "Use a new evidence directory: $output" >&2
  exit 2
fi
mkdir -p "$output"
commit="$(git rev-parse HEAD)"
tree="$(git rev-parse "$commit^{tree}")"
dotnet_host="${DOTNET:-dotnet}"
project="test/SharpLink.Benchmarks/SharpLink.Benchmarks.csproj"
binary="test/SharpLink.Benchmarks/bin/Release/net10.0/SharpLink.Benchmarks.dll"
{
  echo "commit=$commit"
  echo "tree=$tree"
  echo "started_utc=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  printf 'arguments='
  printf '%q ' "$@"
  printf '\n\n'
  "$dotnet_host" --version
  "$dotnet_host" --info
  uname -a
  if command -v lscpu > /dev/null && LC_ALL=C lscpu 2>/dev/null; then
    :
  elif [[ -r /proc/cpuinfo ]]; then
    sed -n '1,30p' /proc/cpuinfo
  else
    echo "CPU details unavailable"
  fi
} > "$output/provenance.txt"

"$dotnet_host" build "$project" -c Release -m:1 /nodeReuse:false 2>&1 | tee "$output/build.log"
if [[ "$(git rev-parse HEAD)" != "$commit" || -n "$(git status --porcelain)" ]]; then
  echo "The checkout changed during the build; do not qualify its evidence." >&2
  exit 2
fi
sha256sum "$binary" >> "$output/provenance.txt"
"$dotnet_host" "$binary" --rpc-allocation-baseline "$@" --output "$output/samples.json" \
  2>&1 | tee "$output/run.log"
