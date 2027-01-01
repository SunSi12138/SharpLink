#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj"
DURATION_SECONDS="${SHARPLINK_P3_DYNAMIC_SOAK_DURATION_SECONDS:-7200}"
OUTPUT="${SHARPLINK_P3_DYNAMIC_SOAK_OUTPUT:-$ROOT/artifacts/p3-generated-abi/dynamic-module-soak}"

if ! [[ "$DURATION_SECONDS" =~ ^[1-9][0-9]*$ ]]; then
  echo "SHARPLINK_P3_DYNAMIC_SOAK_DURATION_SECONDS must be a positive integer." >&2
  exit 2
fi
if ! command -v jq >/dev/null 2>&1; then
  echo "The generated ABI dynamic-module soak requires jq." >&2
  exit 2
fi

mkdir -p "$OUTPUT"
# A failed discovery or interrupted rotation must not retain a previous pass.
rm -f "$OUTPUT/summary.txt"
dotnet build "$PROJECT" -c Release -m:1 -p:UseSharedCompilation=false -nodeReuse:false -v minimal
dotnet run -c Release --no-build --no-restore --project "$PROJECT" -- \
  --list-tests json >"$OUTPUT/tests.json"

replacement_uid="$(jq -r '.tests[] | select(.type.methodName == "OneHundredClientReplacementsShouldLeaveOneReusableRegistration") | .uid' "$OUTPUT/tests.json")"
route_drain_uid="$(jq -r '.tests[] | select(.type.methodName == "MultiClusterReplacementShouldPublishCoordinatorRoutesBeforeOldDrainAndAfterCallerCancellation") | .uid' "$OUTPUT/tests.json")"
rejection_uid="$(jq -r '.tests[] | select(.type.methodName == "RejectedApi4DynamicRegistrationShouldReleaseItsCollectibleContext") | .uid' "$OUTPUT/tests.json")"
mapfile -t framework_unload_uids < <(jq -r '
  [.tests[] |
   select(.type.methodName == "CollectibleContextShouldUnloadAfterFrameworkReferencesAreReleased") |
   .uid] |
  select(length == 2 and (unique | length) == 2) |
  select(all(.[]; type == "string" and . != "null" and test("^[^[:space:][:cntrl:]]+$"))) |
  .[]' "$OUTPUT/tests.json")
mapfile -t stream_uids < <(jq -r '
  .tests[] |
  select(.type.methodName == "Api4DynamicStreamExitShouldReleaseItsCollectibleContext") |
  .uid' "$OUTPUT/tests.json")
if [[ -z "$replacement_uid" || "$replacement_uid" == "null" ||
      -z "$route_drain_uid" || "$route_drain_uid" == "null" ||
      -z "$rejection_uid" || "$rejection_uid" == "null" ||
      ${#framework_unload_uids[@]} -ne 2 ||
      ${#stream_uids[@]} -ne 5 ]]; then
  echo "Required generated ABI dynamic-module tests were not discovered." >&2
  exit 2
fi

# One continuous clock across serial invocations, including dotnet startup.
monotonic_ns() {
  python3 -S -c 'import time; print(time.monotonic_ns())'
}

run_test() {
  local uid="$1"
  printf 'round=%s uid=%s\n' "$((rounds + 1))" "$uid" >>"$OUTPUT/test.log"
  dotnet run -c Release --no-build --no-restore --project "$PROJECT" -- \
    --maximum-parallel-tests 1 --timeout 120s --fail-on-unobserved-task-exceptions --filter-uid "$uid" \
    >>"$OUTPUT/test.log" 2>&1
  ended_ns="$(monotonic_ns)"
  printf 'ended_ns=%s\n' "$ended_ns" >>"$OUTPUT/test.log"
}

commit="$(git -C "$ROOT" rev-parse HEAD)"
rounds=0
started_ns="$(monotonic_ns)"
ended_ns="$started_ns"
printf 'commit=%s run=%s attempt=%s started_ns=%s\n' \
  "$commit" "${GITHUB_RUN_ID:-}" "${GITHUB_RUN_ATTEMPT:-}" "$started_ns" >"$OUTPUT/test.log"
while (( (ended_ns - started_ns) / 1000000000 < DURATION_SECONDS )); do
  run_test "$replacement_uid"
  run_test "$route_drain_uid"
  for stream_uid in "${stream_uids[@]}"; do
    run_test "$stream_uid"
  done
  run_test "$rejection_uid"
  for framework_unload_uid in "${framework_unload_uids[@]}"; do
    run_test "$framework_unload_uid"
  done
  rounds=$((rounds + 1))
done

elapsed_seconds=$(((ended_ns - started_ns) / 1000000000))
if (( rounds == 0 || elapsed_seconds < DURATION_SECONDS )); then
  echo "Dynamic-module soak ended without the requested coverage." >&2
  exit 3
fi

printf 'commit=%s\nduration_seconds=%s\nrounds=%s\ntest_processes=%s\nclient_registration_replacements=%s\nroute_publication_before_old_drain=%s\napi4_stream_exits=%s\napi4_stream_exit_modes=%s\nregistration_rejections=%s\nframework_reference_unloads=%s\n' \
  "$commit" \
  "$elapsed_seconds" \
  "$rounds" \
  "$((rounds * (3 + ${#stream_uids[@]} + ${#framework_unload_uids[@]})))" \
  "$((rounds * 100))" \
  "$rounds" \
  "$((rounds * ${#stream_uids[@]}))" \
  'normal,cancellation-before-first,cancellation-mid-stream,consumer-break,service-exception' \
  "$rounds" \
  "$((rounds * ${#framework_unload_uids[@]}))" \
  >"$OUTPUT/summary.txt"
printf 'run=%s\nattempt=%s\n' "${GITHUB_RUN_ID:-}" "${GITHUB_RUN_ATTEMPT:-}" >>"$OUTPUT/summary.txt"
cat "$OUTPUT/summary.txt"
check_mode=()
if [[ -z "${GITHUB_ACTIONS:-}${GITHUB_RUN_ID:-}${GITHUB_RUN_ATTEMPT:-}" ]]; then
  check_mode=(--local)
fi
python3 "$ROOT/eng/check_abi_churn.py" "$OUTPUT" "$commit" "${GITHUB_RUN_ID:-}" "${GITHUB_RUN_ATTEMPT:-}" \
  "$DURATION_SECONDS" "${check_mode[@]}"
