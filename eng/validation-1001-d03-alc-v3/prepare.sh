#!/usr/bin/env bash
# Diagnostic fixture only. Do not execute while F02 or another owner has this host.
set -euo pipefail
source_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
dotnet="$(realpath -- "$1")"
exact="$(realpath -- "$2")"
work="$(realpath -m -- "$3")"
[[ ! -e "$work" ]]
export PYTHONPATH="$source_root"
build_timeout="$(python3 - "$source_root" <<'PY'
from pathlib import Path
import sys
from provenance import read, require
value = read(Path(sys.argv[1])/'plan.json')['buildTimeoutSeconds']
require(type(value) is int and 0 < value <= 300, 'Invalid bounded build timeout.')
print(value)
PY
)"
mkdir -p "$work"/{common,base,candidate,host}
python3 - "$source_root" "$exact" "$dotnet" <<'PY'
import pathlib, sys
from provenance import read, require, sha
source, exact, dotnet = map(pathlib.Path, sys.argv[1:])
plan = read(source/'plan.json')
manifest = read(exact/'manifest.json')
require(sha(dotnet) == manifest['dotnet']['sha256'], 'Different SDK executable from exact source builds.')
for arm in ('base','candidate'):
    require(manifest['sourceCommits'][arm] == plan[arm], f'Wrong exact source for {arm}.')
    for name, digest in manifest['binaries'][arm].items():
        require(sha(exact/arm/'bin'/name) == digest, f'Wrong binary {arm}/{name}.')
for name, digest in manifest['payloads'].items():
    require(sha(exact/'wire'/name) == digest, f'Wrong wire payload {name}.')
PY
copy_names=(SharpLink.Abstractions.dll SharpLink.Runtime.dll SharpLink.Sdk.dll
    Microsoft.Extensions.DependencyInjection.Abstractions.dll Microsoft.Extensions.Logging.Abstractions.dll)
for name in "${copy_names[@]}"; do
    cmp "$exact/base/bin/$name" "$exact/candidate/bin/$name"
    cp "$exact/base/bin/$name" "$work/common/$name"
done
for arm in base candidate; do
    cp "$source_root/probe/"{Probe.csproj,Fixture.cs,ExactProbe.cs} "$work/$arm/"
    (
        cd "$exact/$arm/source"
        [[ "$(timeout --kill-after=5s 20s "$dotnet" --version)" == "10.0.115" ]]
        timeout --kill-after=10s "${build_timeout}s" "$dotnet" build "$work/$arm/Probe.csproj"             -c Release -m:1 -nodeReuse:false -p:UseSharedCompilation=false -p:NuGetAudit=true -p:NuGetAuditMode=all \
            -p:CommonBin="$work/common" -p:ExactGenerator="$exact/$arm/bin/SharpLink.Generator.dll" \
            -p:PathMap="$work/$arm=/_/d03-probe" \
            -p:EmitCompilerGeneratedFiles=true -p:CompilerGeneratedFilesOutputPath="$work/$arm/generated" \
            -o "$work/$arm/bin"
    ) 2>&1 | tee "$work/$arm/build.log"
done
cp "$source_root/host/"{Host.csproj,Program.cs} "$work/host/"
(
    cd "$exact/base/source"
    timeout --kill-after=10s "${build_timeout}s" "$dotnet" build "$work/host/Host.csproj"        -c Release -m:1 -nodeReuse:false -p:UseSharedCompilation=false -p:NuGetAudit=true -p:NuGetAuditMode=all        -o "$work/host/bin"
) 2>&1 | tee "$work/host/build.log"
cp -pR "$exact/wire" "$work/wire"
cp "$exact/manifest.json" "$work/exact-v2-manifest.json"
python3 - "$source_root" "$work" "$dotnet" <<'PY'
import json, pathlib, sys
from provenance import generated_delta, read, runtime_config, sha
source, work, dotnet = map(pathlib.Path,sys.argv[1:])
plan = read(source/'plan.json')
runtime = runtime_config(work/'host/bin/Host.runtimeconfig.json', plan['runtime'])
name, patch, generated = generated_delta(work)
(work/'generated-d03.diff').write_text(patch)
files = ['host/bin/Host.dll','host/bin/Host.deps.json','host/bin/Host.runtimeconfig.json',
         'base/bin/SharpLink.Benchmarks.dll','candidate/bin/SharpLink.Benchmarks.dll',
         'exact-v2-manifest.json','generated-d03.diff']
files += [p.relative_to(work).as_posix() for folder in ('common','wire') for p in (work/folder).iterdir() if p.is_file()]
for arm, names in generated.items():
    files += [f'{arm}/generated/{n}' for n in names]
inputs = ['prepare.sh','provenance.py','qualify.py','plan.json','host/Host.csproj','host/Program.cs',
          'probe/Probe.csproj','probe/Fixture.cs','probe/ExactProbe.cs']
manifest = {'artifacts':{n:sha(work/n) for n in files}, 'source':{n:sha(source/n) for n in inputs},
            'dotnet':{'path':str(dotnet),'sha256':sha(dotnet)}, 'emittedRuntimeSwitches':runtime,
            'onlyGeneratedChange':name,'generatedFiles':generated}
(work/'alc-manifest.json').write_text(json.dumps(manifest,indent=2)+'\n')
PY
