#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
a=$(realpath "$1"); b=$(realpath "$2"); out=$(realpath -m "$3"); mkdir -p "$out"
[[ $(git -C "$a" rev-parse HEAD) == 008489317b8e1744440845c32dc329176043d140 ]]
[[ $(git -C "$b" rev-parse HEAD) == bc87dfe2038f9b21f9eef45caf12c920247b728a ]]
[[ $(git -C "$b" rev-parse 'HEAD^{tree}') == aac6b6a838166d5a833154f36c3a702b7c614be8 ]]
[[ $(cd "$a"; dotnet --version) == 10.0.115 ]]
[[ $(cd "$b"; dotnet --version) == 10.0.115 ]]
[[ $(git -C "$a" rev-parse 'HEAD^{tree}') == 5de476220a23f7a9261956c94f536eca640a3785 ]]
dotnet --info >"$out/dotnet.txt"
for label in A B; do
 arm=$a; [[ "$label" = A ]] || arm=$b
 [[ -z $(git -C "$arm" status --porcelain) ]]
 python3 "$here/install.py" "$arm"
 (cd "$arm"; dotnet build test/SharpLink.Benchmarks -c Release -m:1 -p:UseSharedCompilation=false -v:q) >"$out/build-$label.log" 2>&1
done
sha256sum "$here"/{C03Timing.cs,install.py,study.py,build.sh} > "$out/driver.sha256"
