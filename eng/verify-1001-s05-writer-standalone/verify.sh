#!/usr/bin/env bash
set -euo pipefail
a='1d9d518f6e00d35540e5b9d57db49e785f2ef255'
b='d13a923d39f924b42d958ce5ae5ecb5dbbf26d94'
tree_a='7bf8d275aaba6d104781af50d9a250e6e3737303'
tree_b='f362bd02af94ad627ece161a2c8895cf4d3854c6'
lane="$1"
[[ "$lane" == compatibility || "$lane" == multi ]]
candidate="$PWD"
fixture="$candidate/eng/verify-1001-s05-writer-standalone"
out="$RUNNER_TEMP/s05-writer-standalone-receipts"
stock="$RUNNER_TEMP/s05-stock"
malformed="$RUNNER_TEMP/s05-malformed"
[[ ! -e "$out" && ! -e "$stock" && ! -e "$malformed" ]]
mkdir "$out" "$stock"
[[ "$(git rev-parse "$a^{tree}")" == "$tree_a" ]]
[[ "$(git rev-parse "$b^{tree}")" == "$tree_b" ]]
git diff --quiet "$b" HEAD -- . ':!eng/verify-1001-s05-writer-standalone' ':!.github/workflows/verify-1001-s05-writer-standalone-20261208.yml'
git archive "$a" | tar -x -C "$stock"
printf 'lane=%s\nstock=%s\nstock-tree=%s\ncandidate=%s\ncandidate-tree=%s\nvalidator=%s\n' "$lane" "$a" "$tree_a" "$b" "$tree_b" "$(git rev-parse HEAD)" | tee "$out/pins.txt"
lscpu --json >"$out/cpu.json"
dotnet --info | tee "$out/dotnet.txt"
[[ "$(dotnet --version)" == '11.0.100' ]]

if [[ "$lane" == compatibility ]]; then
    generator='test/SharpLink.Generator.Tests/SharpLink.Generator.Tests.csproj'
    unit='test/SharpLink.UnitTests/SharpLink.UnitTests.csproj'
    integration='test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj'
    target='/*/*/RpcAnalyzerTests/Issue864StreamAndCodecFieldCollisionsMustCompileCompleteGeneratedContract'
    absproject='src/SharpLink.Abstractions/SharpLink.Abstractions.csproj'
    absbin='src/SharpLink.Abstractions/bin/Release/net10.0/SharpLink.Abstractions.dll'
    testsrc='test/SharpLink.Generator.Tests/RpcIssue864GeneratedCompilationTests.cs'

    dotnet build "$generator" -c Release -m:2 --nologo --disable-build-servers 2>&1 | tee "$out/new-generator-build.log"
    dotnet test --project "$generator" -c Release --no-build --treenode-filter "$target" 2>&1 | tee "$out/new-generator-new-abi.log"

    mkdir "$malformed"
    git archive "$b" | tar -x -C "$malformed"
    helper="$malformed/src/SharpLink.Abstractions/RpcGeneratedClientStream.cs"
    [[ "$(grep -c '^        long requestId,$' "$helper")" == 1 ]]
    sed -i 's/^        long requestId,$/        int requestId,/' "$helper"
    [[ "$(grep -c '^        int requestId,$' "$helper")" == 1 ]]
    (cd "$malformed"; dotnet build "$absproject" -c Release -m:2 --nologo --disable-build-servers) 2>&1 | tee "$out/wrong-shape-abi-build.log"
    SHARPLINK_TEST_FALLBACK_ABSTRACTIONS="$malformed/$absbin" dotnet test --project "$generator" -c Release --no-build --treenode-filter "$target" 2>&1 | tee "$out/new-generator-wrong-shape-abi.log"

    (cd "$stock"; dotnet build "$absproject" -c Release -m:2 --nologo --disable-build-servers) 2>&1 | tee "$out/old-abi-build.log"
    SHARPLINK_TEST_FALLBACK_ABSTRACTIONS="$stock/$absbin" dotnet test --project "$generator" -c Release --no-build --treenode-filter "$target" 2>&1 | tee "$out/new-generator-old-abi.log"

    cp "$testsrc" "$stock/$testsrc"
    (cd "$stock"
     dotnet build "$generator" -c Release -m:2 --nologo --disable-build-servers
     SHARPLINK_TEST_FALLBACK_ABSTRACTIONS="$candidate/$absbin" dotnet test --project "$generator" -c Release --no-build --treenode-filter "$target"
    ) 2>&1 | tee "$out/old-generator-new-abi.log"

    cp "$fixture/StandaloneInputWriterReceiptProbe.cs" test/SharpLink.UnitTests/Client/
    dotnet build "$unit" -c Release -m:2 --nologo --disable-build-servers 2>&1 | tee "$out/unit-build.log"
    for category in StandaloneInputWriterReceiptProbe ClientStreamPublicationDeadlineTests SharpLinkClientDeadlinePublicationTests; do
        dotnet test --project "$unit" -c Release --no-build --treenode-filter "/*/*/$category/*" 2>&1 | tee "$out/$category.log"
    done
    dotnet build "$integration" -c Release -m:2 --nologo --disable-build-servers 2>&1 | tee "$out/integration-build.log"
    for method in NStudyEarlyInputStreamsKeepExactBindingAndPhysicalOwners OneByteFlowWindowsShouldResumeBothStreamDirections ClientStreamingStopRaceShouldReleaseEveryServerInvocation ClientStreamProducerFailureShouldTerminateRemoteInvocationAndKeepConnectionHealthy; do
        dotnet test --project "$integration" -c Release --no-build --treenode-filter "/*/*/*/$method" 2>&1 | tee "$out/$method.log"
    done
    exit 0
fi

build_probe() {
    local root="$1" label="$2"
    (
      cd "$root"
      mkdir test/SharpLink.S04Allocation
      cp "$fixture/fixture/"* test/SharpLink.S04Allocation/
      dotnet build test/SharpLink.S04Allocation/SharpLink.S04Allocation.csproj -c Release -m:2 --nologo --disable-build-servers
    ) 2>&1 | tee "$out/$label-build.log"
}
build_probe "$stock" stock
build_probe "$candidate" candidate
bin='test/SharpLink.S04Allocation/bin/Release/net10.0/SharpLink.Benchmarks.dll'
for arm in "$stock" "$candidate"; do
    tag=stock
    if [[ "$arm" == "$candidate" ]]; then tag=candidate; fi
    dotnet "$arm/$bin" --proof upload 4 8 "$out/$tag-single-proof.json" 2>&1 | tee "$out/$tag-single-proof.log"
done
for label in A1 A2 B1 B2 A3; do
    arm="$stock"
    if [[ "$label" == B* ]]; then arm="$candidate"; fi
    dotnet "$arm/$bin" multi 4 8 "$out/$label-multi.json" 2>&1 | tee "$out/$label-multi.log"
done
python3 "$fixture/multi-summary.py" "$out" | tee "$out/multi-summary.json"
