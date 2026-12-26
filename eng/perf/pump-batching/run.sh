#!/usr/bin/env bash
# Linux, repository root. Only build trusted local revisions.
set -euo pipefail
if [[ $# -lt 3 || $# -gt 4 ]]; then
    echo "usage: bash eng/perf/pump-batching/run.sh OUTPUT BASELINE CANDIDATE [FRAMES]" >&2
    exit 2
fi
frames=${4:-65536}
[[ $frames =~ ^[1-9][0-9]*$ ]] && ((frames % 64 == 0)) || { echo 'Frames must be a positive multiple of 64.' >&2; exit 2; }
declare -A rev
rev[A]=$(git rev-parse --verify --end-of-options "$2^{commit}")
rev[B]=$(git rev-parse --verify --end-of-options "$3^{commit}")
mkdir -p -- "$(dirname -- "$1")"
mkdir -- "$1"
out=$(realpath -- "$1")
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
bench=test/SharpLink.Benchmarks
probe=eng/perf/pump-batching/Program.cs
export DOTNET_TieredCompilation=0 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
{
    printf 'A=%s\nB=%s\nframes=%s\ntrace=%s\n' "${rev[A]}" "${rev[B]}" "$frames" "${TRACE_SOCKET:-0}"
    uname -smr
    sha256sum "$probe" "$0"
} > "$out/manifest.txt"
for label in A B; do
    dir="$work/$label"
    mkdir "$dir"
    git archive "${rev[$label]}" src test assets global.json Directory.Build.props Directory.Packages.props .editorconfig README.md |
        tar -x -C "$dir"
    cp "$probe" "$dir/$bench/Program.cs"
    (
        cd "$dir"
        dotnet --version > "$out/sdk-$label.txt"
        timeout 600 dotnet build "$bench/SharpLink.Benchmarks.csproj" -c Release -f net10.0 --disable-build-servers \
            -p:SharpLinkBuildRoot= -p:EnableSourceLink=false -p:EnableSourceControlManagerQueries=false \
            -p:ContinuousIntegrationBuild=false
    ) > "$out/build-$label.log" 2>&1
done
cmp "$out/sdk-A.txt" "$out/sdk-B.txt"
while read -r profile burst payload; do
    for order in AB BA; do
        for label in "${order:0:1}" "${order:1:1}"; do
            name="$profile-b$burst-p$payload-$order-$label"
            echo "$name"
            trace=()
            if [[ ${TRACE_SOCKET:-0} == 1 ]]; then
                trace=(strace -f -c -e trace=sendto,sendmsg,sendmmsg,recvfrom,recvmsg,recvmmsg -o "$out/$name.strace")
            fi
            (
                cd "$work/$label"
                timeout 180 "${trace[@]}" dotnet "$bench/bin/Release/net10.0/SharpLink.Benchmarks.dll" \
                    "$profile" "$burst" "$payload" "$frames"
            ) < /dev/null > "$out/$name.json" 2> "$out/$name.log"
        done
    done
done <<'MATRIX'
Balanced 1 0
LowLatency 64 0
Balanced 64 0
Balanced 64 1024
Throughput 64 1024
MATRIX
echo 'complete' >> "$out/manifest.txt"
