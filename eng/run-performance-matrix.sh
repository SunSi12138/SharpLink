#!/usr/bin/env bash
set -euo pipefail

SCRIPT_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ROOT="${SHARPLINK_MATRIX_ROOT:-$SCRIPT_ROOT}"
TIER="${SHARPLINK_MATRIX_TIER:-smoke}"
RUNTIMES="${SHARPLINK_MATRIX_RUNTIMES:-jit}"
REPETITIONS="${SHARPLINK_MATRIX_REPETITIONS:-}"
OUTPUT_ROOT="${SHARPLINK_MATRIX_OUTPUT:-$ROOT/artifacts/performance/current/matrix}"
PLAN_ONLY="${SHARPLINK_MATRIX_PLAN_ONLY:-0}"
if [[ "$PLAN_ONLY" != 0 && "$PLAN_ONLY" != 1 ]]; then
  echo "SHARPLINK_MATRIX_PLAN_ONLY must be 0 or 1." >&2; exit 2
fi
HOST_SYSTEM="$(uname -s)"
if [[ "$PLAN_ONLY" == 1 ]]; then
  HOST_SYSTEM="${SHARPLINK_MATRIX_PLAN_PLATFORM:-$HOST_SYSTEM}"
fi

if [[ "$TIER" == "full" ]]; then
  DEFAULT_TRANSPORTS="tcp,uds,namedpipe,anonymous,sharedmemory"
  case "$HOST_SYSTEM" in
    MINGW*|MSYS*|CYGWIN*) DEFAULT_TRANSPORTS="tcp,namedpipe,anonymous,sharedmemory" ;;
  esac
  DEFAULT_PROFILES="balanced,lowlatency,throughput"
  DEFAULT_PAYLOADS="0,32,256,4096,65536,1048576"
  DEFAULT_CONCURRENCY="1,8,32,128,256,512"
  DEFAULT_WARMUP=5
  DEFAULT_DURATION=20
  DEFAULT_STREAM_OPERATION=all
  DEFAULT_MAXIMUM_RECORDED_OPERATIONS=300000000
  REPETITIONS="${REPETITIONS:-5}"
else
  DEFAULT_TRANSPORTS="tcp,sharedmemory"
  DEFAULT_PROFILES="balanced"
  DEFAULT_PAYLOADS="0,256,65536"
  DEFAULT_CONCURRENCY="1,32,128"
  DEFAULT_WARMUP=1
  DEFAULT_DURATION=3
  DEFAULT_STREAM_OPERATION=s2c
  DEFAULT_MAXIMUM_RECORDED_OPERATIONS=30000000
  REPETITIONS="${REPETITIONS:-1}"
fi

if [[ ! "$REPETITIONS" =~ ^[1-9][0-9]*$ ]] ||
   (( ${#REPETITIONS} > 9 )); then
  echo "SHARPLINK_MATRIX_REPETITIONS must be a positive integer (1..999999999)." >&2
  exit 2
fi

TRANSPORTS_CSV="${SHARPLINK_MATRIX_TRANSPORTS:-$DEFAULT_TRANSPORTS}"
PROFILES_CSV="${SHARPLINK_MATRIX_PROFILES:-$DEFAULT_PROFILES}"
PAYLOADS_CSV="${SHARPLINK_MATRIX_PAYLOADS:-$DEFAULT_PAYLOADS}"
CONCURRENCY_OVERRIDE="${SHARPLINK_MATRIX_CONCURRENCY:-}"
CONCURRENCY="${CONCURRENCY_OVERRIDE:-$DEFAULT_CONCURRENCY}"
MAX_SEND_QUEUE_BYTES="${SHARPLINK_MATRIX_MAX_SEND_QUEUE_BYTES:-67108864}"
MAXIMUM_RECORDED_OPERATIONS="${SHARPLINK_MATRIX_MAXIMUM_RECORDED_OPERATIONS:-$DEFAULT_MAXIMUM_RECORDED_OPERATIONS}"
WARMUP="${SHARPLINK_MATRIX_WARMUP:-$DEFAULT_WARMUP}"
DURATION="${SHARPLINK_MATRIX_DURATION:-$DEFAULT_DURATION}"
STREAM_OPERATION="${SHARPLINK_MATRIX_STREAM_OPERATION:-$DEFAULT_STREAM_OPERATION}"
WORKLOADS=",${SHARPLINK_MATRIX_WORKLOADS:-unary,oneway,oneway-backpressure,async,streams},"
IFS=',' read -r -a TRANSPORTS <<< "$TRANSPORTS_CSV"
IFS=',' read -r -a PROFILES <<< "$PROFILES_CSV"
IFS=',' read -r -a PAYLOADS <<< "$PAYLOADS_CSV"
IFS=',' read -r -a RUNTIME_LIST <<< "$RUNTIMES"

# Independently calculate the requested report count before any build or work.
# A non-empty environment-info artifact is not workload evidence.
EXPECTED_WORKLOAD_COUNT=0
for runtime in "${RUNTIME_LIST[@]}"; do
  expected_per_pool=0
  [[ "$WORKLOADS" == *,unary,* ]] && expected_per_pool=$((expected_per_pool + ${#PAYLOADS[@]}))
  [[ "$WORKLOADS" == *,oneway,* ]] && expected_per_pool=$((expected_per_pool + 1))
  [[ "$WORKLOADS" == *,async,* ]] && expected_per_pool=$((expected_per_pool + 2))
  [[ "$WORKLOADS" == *,streams,* ]] && expected_per_pool=$((expected_per_pool + 1))
  [[ "$runtime" == jit && "$WORKLOADS" == *,oneway-backpressure,* ]] &&
    expected_per_pool=$((expected_per_pool + 1))
  for transport in "${TRANSPORTS[@]}"; do
    pool_count=2
    [[ "$transport" == anonymous ]] && pool_count=1
    EXPECTED_WORKLOAD_COUNT=$((EXPECTED_WORKLOAD_COUNT +
        REPETITIONS * pool_count * ${#PROFILES[@]} * expected_per_pool))
  done
done
if (( EXPECTED_WORKLOAD_COUNT == 0 )); then
  echo "SharpLink performance matrix configuration schedules no workloads." >&2
  exit 2
fi

if [[ ! "$MAX_SEND_QUEUE_BYTES" =~ ^[1-9][0-9]*$ ]]; then
  echo "SHARPLINK_MATRIX_MAX_SEND_QUEUE_BYTES must be a positive integer." >&2
  exit 2
fi

if [[ ! "$MAXIMUM_RECORDED_OPERATIONS" =~ ^[1-9][0-9]*$ ]] \
  || (( ${#MAXIMUM_RECORDED_OPERATIONS} > 10 )) \
  || (( MAXIMUM_RECORDED_OPERATIONS > 2147483647 )); then
  echo "SHARPLINK_MATRIX_MAXIMUM_RECORDED_OPERATIONS must be an integer between 1 and 2147483647." >&2
  exit 2
fi

concurrency_for_payload() {
  local payload="$1"
  if [[ -n "$CONCURRENCY_OVERRIDE" || "$TIER" != "full" ]]; then
    echo "$CONCURRENCY"
  elif (( payload >= 1048576 )); then
    echo "1,8,32"
  elif (( payload >= 65536 )); then
    echo "1,8,32,128"
  else
    echo "$CONCURRENCY"
  fi
}

if [[ ! -d "$ROOT/test/SharpLink.LoadTest" || ! -d "$ROOT/test/SharpLink.StreamLoadTest" ]]; then
  echo "SharpLink matrix root is invalid: $ROOT" >&2
  exit 2
fi

cd "$ROOT"
if [[ "$PLAN_ONLY" == 0 ]]; then
  mkdir -p "$OUTPUT_ROOT"
  dotnet build test/SharpLink.LoadTest/SharpLink.LoadTest.csproj -c Release -v minimal
  dotnet build test/SharpLink.StreamLoadTest/SharpLink.StreamLoadTest.csproj -c Release -v minimal
fi

RID=""
case "$(uname -s)-$(uname -m)" in
  Linux-x86_64) RID=linux-x64 ;;
  Linux-aarch64|Linux-arm64) RID=linux-arm64 ;;
  Darwin-x86_64) RID=osx-x64 ;;
  Darwin-arm64) RID=osx-arm64 ;;
  MINGW*-x86_64|MSYS*-x86_64|CYGWIN*-x86_64) RID=win-x64 ;;
esac

# This invocation publishes each AOT project once. Scalars are deliberate:
# the system /bin/bash on macOS is Bash 3.2 (no associative arrays).
AOT_LOADTEST_PUBLISHED=0
AOT_STREAMLOADTEST_PUBLISHED=0
RECORDED_BINARIES=","

record_binary() {
  local runtime="$1" project="$2" binary="$3"
  local key="$runtime-$(basename "$project")"
  if [[ -n "${SHARPLINK_MATRIX_PROVENANCE:-}" && "$RECORDED_BINARIES" != *",$key,"* ]]; then
    if [[ "$runtime" == "jit" ]]; then
      local directory
      directory="$(python3 "$SCRIPT_ROOT/eng/build_layout.py" bin "$project" --checkout "$ROOT")"
      binary="$directory/$(basename "$project").dll"
    fi
    python3 "$SCRIPT_ROOT/eng/performance-matrix.py" capture \
      --output "$SHARPLINK_MATRIX_PROVENANCE" --runtime "$runtime" \
      --project "$(basename "$project")" --binary "$binary" --root "$ROOT"
    RECORDED_BINARIES="$RECORDED_BINARIES$key,"
  fi
}

run_project() {
  local runtime="$1"
  local project="$2"
  shift 2
  set -- "$@" --maximum-recorded-operations "$MAXIMUM_RECORDED_OPERATIONS"
  if [[ "$runtime" == "jit" ]]; then
    record_binary "$runtime" "$project" ""
    dotnet run -c Release --no-build --project "$project" -- "$@"
    return
  fi
  if [[ -z "$RID" ]]; then
    echo "NativeAOT is unsupported for this host architecture." >&2
    exit 2
  fi
  local name
  name="$(basename "$project")"
  local publish="$OUTPUT_ROOT/aot/$name"
  local executable="$publish/$name"
  if [[ "$RID" == win-* ]]; then
    executable="$executable.exe"
  fi
  local already_published
  case "$name" in
    SharpLink.LoadTest) already_published="$AOT_LOADTEST_PUBLISHED" ;;
    SharpLink.StreamLoadTest) already_published="$AOT_STREAMLOADTEST_PUBLISHED" ;;
    *)
      echo "Unexpected NativeAOT performance project: $project" >&2
      exit 2
      ;;
  esac
  if [[ "$already_published" == "0" ]]; then
    # A stale executable cannot attest to the current source/build inputs.
    # Remove it first, then fail closed if this publish fails or omits output.
    rm -f "$executable"
    dotnet publish "$project" -c Release -r "$RID" /p:PublishAot=true -o "$publish" -v minimal
    if [[ ! -x "$executable" ]]; then
      echo "NativeAOT publish did not produce an executable: $executable" >&2
      exit 1
    fi
    case "$name" in
      SharpLink.LoadTest) AOT_LOADTEST_PUBLISHED=1 ;;
      SharpLink.StreamLoadTest) AOT_STREAMLOADTEST_PUBLISHED=1 ;;
    esac
  fi
  record_binary "$runtime" "$project" "$executable"
  "$executable" "$@"
}

COMPLETED_WORKLOAD_COUNT=0
invoke_matrix_workload() {
  if [[ "$PLAN_ONLY" == 1 ]]; then
    printf '%s\0' "$@" --maximum-recorded-operations "$MAXIMUM_RECORDED_OPERATIONS"
    printf '\0'
    COMPLETED_WORKLOAD_COUNT=$((COMPLETED_WORKLOAD_COUNT + 1))
    return
  fi
  local report_path=""
  local previous=""
  for argument in "$@"; do
    if [[ "$previous" == "--json-output" ]]; then
      report_path="$argument"
      break
    fi
    previous="$argument"
  done
  if [[ -z "$report_path" ]]; then
    echo "Performance matrix workload has no JSON report target." >&2
    exit 2
  fi
  # A stale file from an earlier run must not satisfy the current workload.
  rm -f "$report_path"
  run_project "$@"
  if [[ ! -s "$report_path" ]]; then
    echo "Performance matrix workload produced no report: $report_path" >&2
    exit 1
  fi
  COMPLETED_WORKLOAD_COUNT=$((COMPLETED_WORKLOAD_COUNT + 1))
}

for runtime in "${RUNTIME_LIST[@]}"; do
  for repetition in $(seq 1 "$REPETITIONS"); do
    ordered_transports=("${TRANSPORTS[@]}")
    if (( repetition % 2 == 0 )); then
      ordered_transports=()
      for ((index=${#TRANSPORTS[@]}-1; index>=0; index--)); do
        ordered_transports+=("${TRANSPORTS[index]}")
      done
    fi
    for transport in "${ordered_transports[@]}"; do
      for profile in "${PROFILES[@]}"; do
        POOLS=("1 1" "1 4")
        if [[ "$transport" == "anonymous" ]]; then
          POOLS=("1 1")
        fi
        for pool in "${POOLS[@]}"; do
          read -r min_connections max_connections <<< "$pool"
          prefix="$OUTPUT_ROOT/$runtime-r$repetition-$transport-$profile-p$min_connections-$max_connections"

          if [[ "$WORKLOADS" == *,unary,* ]]; then
            for payload in "${PAYLOADS[@]}"; do
              operation=echo
              payload_concurrency="$(concurrency_for_payload "$payload")"
              if [[ "$payload" == "0" ]]; then
                operation=empty
              fi
              invoke_matrix_workload "$runtime" test/SharpLink.LoadTest \
                --mode local --transport "$transport" --operation "$operation" \
                --payload-size "$payload" --concurrency "$payload_concurrency" \
                --warmup "$WARMUP" --duration "$DURATION" --metrics-port 0 \
                --profile "$profile" --min-connections "$min_connections" \
                --max-connections "$max_connections" --max-send-queue-bytes "$MAX_SEND_QUEUE_BYTES" \
                --json-output "$prefix-unary-$payload.json"
            done
          fi

          # OneWay completes when the bounded local SendPump accepts the frame. The
          # fixed-queue throughput sample retries and records transient local queue
          # backpressure as part of logical-send latency. The profile-default
          # many-producer workload below records raw saturation separately.
          if [[ "$WORKLOADS" == *,oneway,* ]]; then
            invoke_matrix_workload "$runtime" test/SharpLink.LoadTest \
              --mode local --transport "$transport" --operation oneway \
              --payload-size 0 --concurrency 1 \
              --warmup "$WARMUP" --duration "$DURATION" --metrics-port 0 \
              --profile "$profile" --min-connections "$min_connections" \
              --max-connections "$max_connections" --max-send-queue-bytes "$MAX_SEND_QUEUE_BYTES" \
              --json-output "$prefix-oneway.json"
          fi

          if [[ "$runtime" == "jit" && "$WORKLOADS" == *,oneway-backpressure,* ]]; then
            invoke_matrix_workload "$runtime" test/SharpLink.LoadTest \
              --mode local --transport "$transport" --operation oneway \
              --payload-size 0 --concurrency "$CONCURRENCY" \
              --warmup "$WARMUP" --duration "$DURATION" --metrics-port 0 \
              --profile "$profile" --min-connections "$min_connections" \
              --max-connections "$max_connections" \
              --json-output "$prefix-oneway-backpressure.json"
          fi

          if [[ "$WORKLOADS" == *,async,* ]]; then
            for operation in yield delay; do
              invoke_matrix_workload "$runtime" test/SharpLink.LoadTest \
                --mode local --transport "$transport" --operation "$operation" \
                --payload-size 0 --concurrency "$CONCURRENCY" \
                --warmup "$WARMUP" --duration "$DURATION" --metrics-port 0 \
                --profile "$profile" --min-connections "$min_connections" \
                --max-connections "$max_connections" --max-send-queue-bytes "$MAX_SEND_QUEUE_BYTES" \
                --json-output "$prefix-$operation.json"
            done
          fi

          if [[ "$WORKLOADS" == *,streams,* ]]; then
            invoke_matrix_workload "$runtime" test/SharpLink.StreamLoadTest \
              --mode local --transport "$transport" --operation "$STREAM_OPERATION" --stream-size 256 \
              --concurrency "$CONCURRENCY" --warmup "$WARMUP" --duration "$DURATION" \
              --profile "$profile" --min-connections "$min_connections" \
              --max-connections "$max_connections" --max-send-queue-bytes "$MAX_SEND_QUEUE_BYTES" \
              --json-output "$prefix-streams.json"
          fi
        done
      done
    done
  done
done

if (( COMPLETED_WORKLOAD_COUNT != EXPECTED_WORKLOAD_COUNT )); then
  echo "Performance matrix report coverage mismatch: expected $EXPECTED_WORKLOAD_COUNT, completed $COMPLETED_WORKLOAD_COUNT." >&2
  exit 1
fi
if [[ "$PLAN_ONLY" == 0 ]]; then
  echo "SharpLink performance matrix complete: $OUTPUT_ROOT (reports=$COMPLETED_WORKLOAD_COUNT)"
fi
