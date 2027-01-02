#!/usr/bin/env bash
# Run after the Release build. Reuse the same node and generated dependencies.
set -euo pipefail
out="${1:?Specify the output directory}"
project=eng/perf/v5/telemetry
sha="$(git rev-parse HEAD)"
test "$sha" = "${GITHUB_SHA:-$sha}"
mkdir -p "$out"
test ! -e "$out/telemetry.json"
test ! -e "$out/telemetry-replay.json"
python3 -B -m unittest discover -s eng/tests -p test_v5_telemetry.py
dotnet build "$project" -c Release --no-dependencies
dotnet run --project "$project" -c Release --no-build -- --test-observer-guard
dotnet run --project "$project" -c Release --no-build -- "$out/telemetry.json"
python3 -B "$project/replay.py" "$out/telemetry.json" --sha "$sha" > "$out/telemetry-replay.json"
