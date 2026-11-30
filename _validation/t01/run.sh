#!/usr/bin/env bash
set -euo pipefail
top=$(pwd)
p="$top/_validation/t01"
r="$top/t01-native-receipts"
tmp="${RUNNER_TEMP:?}/t01-verification"
mkdir -p "$tmp" "$r"
test "$(dotnet --version)" = 10.0.115
base=008489317b8e1744440845c32dc329176043d140
tree=1701bbce5854e4d4f776d2c210a9af8c7d786803
# A merge that changes the product tree is a DIFFERENT candidate. Never silently compare it.
head=
for sha in $(git rev-list --first-parent -n 6 HEAD); do
  if [[ $(git rev-parse "$sha^{tree}") == "$tree" ]]; then head=$sha; break; fi
done
test -n "$head"; test "$(git rev-parse "$head^")" = "$base"
git worktree add --detach "$tmp/A" "$base"; git worktree add --detach "$tmp/B" "$head"
{ echo "base=$base"; echo "head=$head"; echo "tree=$tree"; echo "runner=$RUNNER_NAME"; git diff --stat "$base" "$head"; uname -a; lscpu; dotnet --info; } > "$r/identity.txt"
for v in A B; do
  cp -r "$p/probe" "$tmp/probe-$v"
  # Resolve SDK in the checkout, not relative to runner's home.
  (
    cd "$tmp/$v"
    dotnet build "$tmp/probe-$v/T01.csproj" -p:SharpLinkRoot="$tmp/$v" -c Release -m:1 -v:q
    dotnet build test/SharpLink.LoadTest -c Release -m:1 -v:q
  ) > "$r/build-$v.log" 2>&1
done
(
cd "$tmp/B"
dotnet build test/SharpLink.UnitTests -c Release -m:1 -v:q
for suite in SharedMemoryAsyncPulseTests SharedMemoryControlChannelTests SharedMemoryPipelineLifecycleTests AllocationReadProbeTests; do
  dotnet exec test/SharpLink.UnitTests/bin/Release/net10.0/SharpLink.UnitTests.dll --treenode-filter "/*/*/$suite/*" --progress off | tee "$r/unit-$suite.log"
  grep -Eiq 'succeeded: [1-9][0-9]*' "$r/unit-$suite.log" || { echo "missing suite $suite"; exit 2; }
done
) > "$r/units.log" 2>&1
# No build server competing with timings.
dotnet build-server shutdown > "$r/build-server-shutdown.log" 2>&1
for v in A B; do 
  sha256sum "$tmp/probe-$v/bin/Release/net10.0/SharpLink.Runtime.dll" "$tmp/$v/test/SharpLink.LoadTest/bin/Release/net10.0/SharpLink.Runtime.dll" > "$r/sha-$v.txt"
  test "$(awk 'NR==1{print $1}' "$r/sha-$v.txt")" = "$(awk 'NR==2{print $1}' "$r/sha-$v.txt")"
done
for phase in aa ab; do
 case "$phase" in aa) rounds=2;; ab) rounds=4;; esac
 for ((k=1;k<=rounds;k++)); do
   if [[ $phase == aa ]]; then series=(A A); elif ((k%2)); then series=(A B); else series=(B A); fi
   for idx in 0 1; do
     v=${series[$idx]}; sha=$base; [[ $v == A ]] || sha=$head
     prefix="$r/$phase-$k-$((idx+1))-$v"
     (
       cd "$tmp/$v"
       for tok in false true; do
         timeout 100 dotnet "$tmp/probe-$v/bin/Release/net10.0/SharpLink.UnitTests.dll" native "$tok" 40000 12000 > "$prefix-alloc-$tok.json" 2> "$prefix-alloc-$tok.stderr"
       done
       SHARPLINK_COMMIT=$sha timeout 180 dotnet test/SharpLink.LoadTest/bin/Release/net10.0/SharpLink.LoadTest.dll --mode local --transport sharedmemory --profile balanced --operation add --concurrency 1,8 --min-connections 1 --max-connections 1 --warmup 10 --duration 20 --recording formal --maximum-recorded-operations 8000000 --request-timeout disabled --admission disabled --json-output "$prefix-macro.json" > "$prefix-macro.log" 2>&1
     )
   done
 done
 python3 "$p/gate.py" "$phase" "$r" "$base" "$head" | tee "$r/$phase-decision.json"
done
