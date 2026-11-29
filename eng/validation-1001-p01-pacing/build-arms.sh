#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 ]]
here="$(cd "$(dirname "$0")" && pwd)"
dev="$(realpath "$1")"
candidate="$(realpath "$2")"
base=2bc6e9f76e4990b7bafbee9196f69deb79bfe409
base_tree=4778934708fb32429087652b299a1c205bf9a055
candidate_tree=c13129ed7922b1757cafbb36df0e79eb5e3076e3
cd "$here"
test "$(git -C "$dev" rev-parse HEAD)" = "$base"
test "$(git -C "$dev" rev-parse 'HEAD^{tree}')" = "$base_tree"
test -z "$(git -C "$dev" status --porcelain)"
test "$(git -C "$candidate" rev-parse HEAD)" = "$base"
test -z "$(git -C "$candidate" status --porcelain)"
git -C "$candidate" apply --index --unidiff-zero "$here/p01-candidate.patch"
test "$(git -C "$candidate" write-tree)" = "$candidate_tree"
git -C "$candidate" diff --cached --name-only > candidate-files.txt
printf '%s\n' src/SharpLink.Server/ServerCallCancellationState.cs \
  test/SharpLink.UnitTests/Server/ServerCallCancellationStatePoolTests.cs > expected-candidate-files.txt
cmp expected-candidate-files.txt candidate-files.txt
(
  cd "$dev"
  taskset -c 1-3 dotnet build "$here/probe/P01Pace.csproj" -c Release -m:1 /nodeReuse:false \
    -p:UseSharedCompilation=false -o "$here/bin"
) 2>&1 | tee build.log
(
  cd "$dev"
  taskset -c 1-3 dotnet build "$here/tcp-probe/TcpTracking.csproj" -c Release -m:1 /nodeReuse:false \
    -p:UseSharedCompilation=false -p:SharpLinkTree="$dev" -o "$here/tcp-bin"
) 2>&1 | tee tcp-build.log
(
  cd "$candidate"
  taskset -c 1-3 dotnet build src/SharpLink.Server/SharpLink.Server.csproj -c Release -m:1 /nodeReuse:false \
    -p:UseSharedCompilation=false -o "$here/candidate-product"
) 2>&1 | tee candidate-server-build.log
test "$(git -C "$dev" rev-parse HEAD)" = "$base"
test -z "$(git -C "$dev" status --porcelain)"
test "$(git -C "$candidate" write-tree)" = "$candidate_tree"
test -z "$(git -C "$candidate" diff --name-only)"
test -z "$(git -C "$candidate" ls-files --others --exclude-standard)"
# Same exact generated harness and same dependencies; only the reviewed Server DLL is exchanged.
cmp tcp-bin/SharpLink.Server.deps.json candidate-product/SharpLink.Server.deps.json
cp -a tcp-bin candidate-bin
cp candidate-product/SharpLink.Server.dll candidate-bin/SharpLink.Server.dll
cmp tcp-bin/SharpLink.Benchmarks.dll candidate-bin/SharpLink.Benchmarks.dll
status=0
diff --brief --recursive tcp-bin candidate-bin > arm-file-delta.txt || status=$?
test "$status" = 1
test "$(wc -l < arm-file-delta.txt)" = 1
grep -F 'tcp-bin/SharpLink.Server.dll and candidate-bin/SharpLink.Server.dll differ' arm-file-delta.txt
sha256sum bin/P01Pace.{dll,runtimeconfig.json} tcp-bin/SharpLink.{Benchmarks,Server}.dll \
  candidate-bin/SharpLink.{Benchmarks,Server}.dll candidate-product/SharpLink.Server.dll > binary.sha256
stub="$(find tcp-probe/obj/Generated -type f -name 'IP01TrackingService*Stub.g.cs' -print -quit)"
test -n "$stub"
grep -F 'SupportsCancellation = true' "$stub" | tee generated-tracking.txt
grep -F 'impl.TrackedAsync' "$stub" | tee -a generated-tracking.txt
python3 - "$base" "$base_tree" "$candidate_tree" <<'PY'
from pathlib import Path
import hashlib,json,sys
def sha(path): return hashlib.sha256(Path(path).read_bytes()).hexdigest()
doc=dict(zip(("baseCommit","baseTree","candidateTree"),sys.argv[1:],strict=True))
doc["arms"]={arm:{"fixture":sha(dir+"/SharpLink.Benchmarks.dll"),"server":sha(dir+"/SharpLink.Server.dll")}
             for arm,dir in (("reference","tcp-bin"),("candidate","candidate-bin"))}
doc["patchSha256"]=sha("p01-candidate.patch")
assert doc["arms"]["reference"]["server"]!=doc["arms"]["candidate"]["server"]
with open("exact-arms.json","x") as f:json.dump(doc,f,indent=2,sort_keys=True);f.write("\n")
PY
