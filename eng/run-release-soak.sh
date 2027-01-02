#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DURATION="${SHARPLINK_SOAK_DURATION:-${SHARPLINK_SOAK_DURATION_SECONDS:+${SHARPLINK_SOAK_DURATION_SECONDS}s}}"
DURATION="${DURATION:-10m}"
CONCURRENCY="${SHARPLINK_SOAK_CONCURRENCY:-32}"
RESTART_SECONDS="${SHARPLINK_SOAK_RESTART_SECONDS:-60}"
CHECKPOINT_INTERVAL="${SHARPLINK_SOAK_CHECKPOINT_INTERVAL:-2m}"
DUMP_ON_FAILURE="${SHARPLINK_SOAK_DUMP_ON_FAILURE:-true}"
STOP_ON_UNEXPECTED="${SHARPLINK_SOAK_STOP_ON_UNEXPECTED:-true}"
OUTPUT="${SHARPLINK_SOAK_OUTPUT:-$ROOT/artifacts/chaos/release-soak.json}"
TRANSPORT="${SHARPLINK_SOAK_TRANSPORT:-tcp}"
SHM_NAME="${SHARPLINK_SOAK_SHM_NAME:-sharplink-release-soak}"

cd "$ROOT"
dotnet build test/SharpLink.ChaosTests/SharpLink.ChaosTests.csproj -c Release -v minimal
dotnet run -c Release --no-build \
  --project test/SharpLink.ChaosTests \
  -- \
  --duration "$DURATION" \
  --require-full-workload "${SHARPLINK_SOAK_REQUIRE_FULL_WORKLOAD:-false}" \
  --transport "$TRANSPORT" \
  --shm-name "$SHM_NAME" \
  --concurrency "$CONCURRENCY" \
  --restart-interval-seconds "$RESTART_SECONDS" \
  --checkpoint-interval "$CHECKPOINT_INTERVAL" \
  --dump-on-failure "$DUMP_ON_FAILURE" \
  --stop-on-unexpected "$STOP_ON_UNEXPECTED" \
  --json-output "$OUTPUT"

if [[ "${SHARPLINK_SOAK_REQUIRE_FULL_WORKLOAD:-false}" == "true" ]]; then
  python3 -B eng/check_chaos_memory.py "$OUTPUT"
fi

echo "SharpLink release soak passed: $OUTPUT"
