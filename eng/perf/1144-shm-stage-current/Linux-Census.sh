#!/usr/bin/env bash
set -euo pipefail
out="$RUNNER_TEMP/shm-1144-linux-census"
mkdir -p "$out"
base='51f28babbeb6eb5c05eed40e3f1c1dbab640fab9'
product='aa1eb03594acabd866020e61349d1ac7481483c6'
[[ "$(git rev-parse "$base^{tree}")" == '8014d3a27eaca2b3574d3451c6bba543143cb84d' ]]
[[ "$(git rev-parse "$product^{tree}")" == 'befafa3bb92e48034e9edcb7dcaaee7a9a1e6c54' ]]
[[ "$(git show -s --format=%P "$product")" == 'c413b8addd33ce8be2d4ff975970e860a9881a3c 51f28babbeb6eb5c05eed40e3f1c1dbab640fab9' ]]
git diff --quiet "$product" HEAD -- . ':!eng/perf/1144-shm-stage-current' ':!.github/workflows/verify-1144-shm-stage-20261208.yml' ':!test/SharpLink.LocalAllocation'
export TUNIT_MAX_PARALLEL_TESTS=8
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export NO_COLOR=1
printf "stock=%s candidate=%s validator=%s\n" "$base" "$product" "$GITHUB_SHA" | tee "$out/inputs.txt"
python3 eng/tests/test_regression_full_suite_counts.py 2>&1 | tee "$out/census-test.log"
unit=test/SharpLink.UnitTests/SharpLink.UnitTests.csproj
integration=test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj
for project in "$unit" "$integration"; do
  name="$(basename "$project" .csproj)"
  dotnet build "$project" -c Release -m:2 --nologo --disable-build-servers 2>&1 | tee "$out/$name-build.log"
done
dotnet test --project "$unit" -c Release --no-build 2>&1 | tee "$out/full-unit.log"
python3 eng/perf/1144-shm-stage-current/Verify-TestCount.py "$out/full-unit.log" 2428 | tee "$out/full-unit-count.json"
dotnet test --project "$integration" -c Release --no-build 2>&1 | tee "$out/full-integration.log"
python3 eng/perf/1144-shm-stage-current/Verify-TestCount.py "$out/full-integration.log" 774 | tee "$out/full-integration-count.json"
