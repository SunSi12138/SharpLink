# M02: verify Runtime Async lowering on an ordinary generated RPC

Use this [#1001](https://github.com/SunSi12138/SharpLink/issues/1001) tool to compare the actual Release DLLs from three JIT builds of one source commit. The optional TCP smoke runs those same DLLs. No shipping project, package, protocol or default compiler setting is changed.

## Run the three arms

Use a clean tool checkout, Git, Bash, Python 3 and GNU coreutils (Git Bash on Windows). For the shipping baseline below, install SDK **11.0.100** plus the .NET 10 and 11 runtimes, and enable local loopback for smoke. Run in the tool checkout and choose a new output directory outside it. Source exports and temporary builds stay under that output directory.

```bash
source_ref=5237631f068633cc551b9dc04e00745b21f562ad
eng/run-rpc-runtime-async-evidence.sh "$source_ref" ../1001-m02-results --smoke
```

`DOTNET11` can select an explicit host executable; one host with both runtimes serves all three arms. For example, if WindowsApps provides a Python alias instead of an interpreter, set these in Git Bash before running the command:

```bash
export DOTNET11='/c/Program Files/dotnet/dotnet.exe'
export PYTHON="$(cygpath -u "$(py -3 -c 'import sys; print(sys.executable)' | tr -d '\r')")"
```

Omit `--smoke` for PE verification only. `--prepare-only` checks the source transformations without invoking the SDK or claiming a build. Source and tool commit, profile, per-arm overrides and SDK details are recorded with the results.

| Shipping arm | Same SDK 11.0.100, different application build |
| --- | --- |
| `net10` | Stock net10 benchmark and project-reference assets, net10 JIT. |
| `net11-default` | Four consumer projects target net11 in the export: Benchmarks, LoadTestBase, DynamicContracts and DynamicServices. Shipping libraries already offer net11; the analyzer stays on netstandard2.0. No feature opt-in. |
| `net11-feature` | Identical net11 export, generated stub and selected NuGet graph. Only this build passes `M02RuntimeAsync=true`; only its net11 compilations receive `runtime-async=on`. |

The last two rows isolate the compiler switch. Comparing net10 with stock net11 also changes framework/runtime and selected assets. The tool checks the exact SDK from the source's [net11 pin](../eng/net11/global.json), even in the shipping net10 row; do not describe that row as an SDK 10 build.

## Read the evidence

- **Lowering:** `lowering.tsv` verifies each DLL's TFM, records its MVID/digest and checks method implementation flag `0x2000` alongside state-machine and builder attributes. At the shipping baseline the 15 methods comprise 13 ordinary async methods and two async iterators. Only the 13 ordinary methods should carry the runtime flag in the opt-in arm. Among them are the client telemetry observer, the server's actual suspended response (`AwaitDispatchRpcCoreAsync`, not its synchronous permit-selector wrapper), and composed server middleware. A declared pooling builder attribute is not by itself proof of compiler lowering. Passing stock net11 binaries under the feature label must fail with a lowering mismatch.
- **Inputs:** the selected package versions, dependency edges and assets are recorded in `packages.tsv`. The two net11 rows must agree on these and on the generated bridge stub. Each row retains the application dependency manifest and runtime configuration.
- **Behavior:** each fresh smoke process uses that arm's application directory, deps and runtime config. It verifies the runtime major and JIT, checks the loaded product DLL paths, and reports their MVIDs. On one prepared generated TCP connection it requires eight correct results apiece for sync Unary, delayed Unary and client streaming. The fixture disables request timeouts. These 24 calls validate execution, not throughput, allocation, Trim or NativeAOT.
- **Scope:** methods not present in the source checkout are not lowering evidence. In particular the R6 eager-activity launch methods are not part of the shipping baseline above. A later source containing them needs its own lowering and activity-propagation evidence.

## Reproduce the historical SDK 10 source

The original pre-multitarget source remains selectable:

```bash
DOTNET10=/path/to/dotnet10/dotnet DOTNET11=/path/to/dotnet11/dotnet \
  eng/run-rpc-runtime-async-evidence.sh 5263111016aed69737edda921fb103065e635580 /tmp/sharplink-m02-old --smoke
```

Its net10 row follows its own SDK 10 roll-forward policy. Both net11 rows use the original four-file retarget and exact net11 SDK pin; the feature row excludes the analyzer. The historical checker expects the original 13 methods (11 ordinary and two iterators), including its then-async `AwaitDispatchRpcAsync`. Keep this series separate from the shipping series. For allocation measurement use the [M01 runner](rpc-allocation-baseline.md) within its own supported runtime and qualification gates.
