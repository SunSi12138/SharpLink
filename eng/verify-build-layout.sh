#!/usr/bin/env bash
# Linux CI trial. Own a fresh run root and a single disposable checkout.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
evidence="$(realpath -m "$1")"
mkdir -p "$evidence"
SharpLinkBuildRoot="$(python3 eng/build_layout.py init --parent "$RUNNER_TEMP")"
export SharpLinkBuildRoot
tree="$(python3 eng/build_layout.py tree)"
other="$SharpLinkBuildRoot/_sharplink/bin/parallel checkout"
project=src/SharpLink.Abstractions/SharpLink.Abstractions.csproj
solution=Sharplink.slnx

measure() {
  local stage="$1" start
  shift
  start="$(date +%s%N)"
  "$@"
  printf '%s\t%s\t%s\n' "$stage" "$((($(date +%s%N) - start) / 1000000))" \
    "$(du -sb "$tree" | cut -f1)" | tee -a "$evidence/stages.tsv"
}

check_source() {
  local checkout="$1"
  find "$checkout"/{demo,eng,samples,src,test} \
    \( -type d \( -name bin -o -name obj -o -name TestResults \) -o -name packages.lock.json \) \
    -print > "$evidence/residue.txt"
  cat "$evidence/residue.txt"
  test ! -s "$evidence/residue.txt"
  git -C "$checkout" diff --exit-code HEAD
}

printf 'stage\telapsed_ms\ttree_bytes\n' > "$evidence/stages.tsv"
git worktree add --detach "$other" HEAD
trap 'git worktree remove --force "$other"' EXIT
other_tree="$(python3 "$other/eng/build_layout.py" tree)"
test "$tree" != "$other_tree"
test ! -e "$tree"

# Observe distinct outputs even when two checkouts build the same commit concurrently.
(cd "$other" && dotnet build "$project" -c Release) &
parallel=$!
measure restore dotnet restore "$solution"
measure fresh dotnet build "$solution" -c Release --no-restore
wait "$parallel"
for tfm in net10.0 net11.0; do
  for directory in "$tree" "$other_tree"; do
    test -s "$directory/bin/$project/Release/$tfm/SharpLink.Abstractions.dll"
    test -s "$directory/obj/$project/Release/$tfm/SharpLink.Abstractions.dll"
  done
done
test -s "$tree/obj/$project/project.assets.json"
test -n "$(find "$tree/generated" -name '*.g.cs' -print -quit)"
# A previously built central DLL must not qualify a conflicting SDK layout.
for option in "ArtifactsPath=$SharpLinkBuildRoot/sdk" "UseArtifactsOutput=true"; do
  log="$evidence/conflict-${option%%=*}.log"
  if dotnet msbuild "$project" -nologo -t:ValidateSharpLinkBuildRoot "-p:$option" > "$log" 2>&1; then
    echo "Conflicting $option unexpectedly accepted" >&2
    exit 1
  fi
  grep -q 'SharpLinkBuildRoot conflicts' "$log"
done
measure incremental dotnet build "$solution" -c Release --no-restore
bash eng/verify-generated-assembly-dependencies.sh
for suite in UnitTests Generator.Tests; do
  measure "$suite" dotnet test --project "test/SharpLink.$suite/SharpLink.$suite.csproj" \
    -c Release --no-build --results-directory "$evidence/$suite"
done

feed="$tree/packages/feed"
measure pack dotnet pack "$solution" -c Release --no-restore --no-build -o "$feed"
bash eng/verify-packages.sh "$feed"
python3 -B eng/verify-public-api.py "$feed" --commit "$(git rev-parse HEAD)" --archive-build "$evidence/build.zip"
bash eng/verify-public-api.sh "$feed"
sha256sum "$feed"/* > "$evidence/packages.sha256"

# Keep restore graphs with different RID/lock policies away from the solution restore.
(
  cd "$other"
  for side in left right; do
    fixture="artifacts/$side/Collision.csproj"
    mkdir -p "$(dirname "$fixture")"
    echo '<Project Sdk="Microsoft.NET.Sdk" />' > "$fixture"
    printf 'public class %sFixture {}\n' "$side" > "artifacts/$side/Fixture.cs"
    dotnet build "$fixture" -c Debug -r linux-x64
    test -s "$other_tree/bin/$fixture/Debug/net10.0/linux-x64/Collision.dll"
    test -s "$other_tree/obj/$fixture/Debug/net10.0/linux-x64/Collision.dll"
  done
  dotnet restore "$project" --use-lock-file
  dotnet restore "$project" --locked-mode
  check_source "$other"
)
lock="$other_tree/locks/$project/packages.lock.json"
test -s "$lock"
sha256sum "$lock" > "$evidence/lock.sha256"
check_source "$PWD"
measure clean python3 eng/build_layout.py clean
for item in bin obj generated; do test ! -e "$tree/$item"; done
sha256sum --check "$evidence/packages.sha256"
test -s "$other_tree/obj/$project/project.assets.json"
python3 "$other/eng/build_layout.py" clean
sha256sum --check "$evidence/lock.sha256"
measure rebuild dotnet build "$solution" -c Release
bash eng/verify-generated-assembly-dependencies.sh

measure trim bash eng/run-project-reference-trim-smoke.sh
measure nativeaot dotnet publish test/SharpLink.AotSmoke -c Release -r linux-x64 -o "$tree/publish/aot"
"$tree/publish/aot/SharpLink.AotSmoke" | tee "$evidence/nativeaot.log"
grep -q 'STATIC_READINESS_PASS' "$evidence/nativeaot.log"
grep -q 'AOT_SMOKE_PASS transport=tcp' "$evidence/nativeaot.log"
check_source "$PWD"
du -sb "$tree"/* > "$evidence/disk.tsv"
