# M02: Runtime Async lowering and RPC smoke

This opt-in evidence tool for [#1001](https://github.com/SunSi12138/SharpLink/issues/1001)
checks what the compiler emitted and, optionally, runs an ordinary generated TCP smoke. It
does not enable Runtime Async in the checked-in project defaults, change target frameworks
or budgets in the product, or claim performance, zero allocation, Trim, or NativeAOT acceptance.

## Run locally

Use a clean evidence-tool checkout and a Linux machine with Bash, Git, Python 3, and
GNU coreutils. Install the source tree's .NET 10 SDK and the exact .NET 11 SDK in
[`eng/net11/global.json`](../eng/net11/global.json) side by side. Pass the executable paths,
not SDK directory paths. The first argument is a source commit; the evidence tool commit can
be different. This records both so a source baseline can stay pinned.

```bash
export DOTNET10=/path/to/dotnet10/dotnet DOTNET11=/path/to/dotnet11/dotnet
source_ref=5263111016aed69737edda921fb103065e635580
eng/run-rpc-runtime-async-evidence.sh "$source_ref" /tmp/sharplink-m02 --smoke
```

Omit `--smoke` for Release builds and PE checks only. Use `--prepare-only` to check source
transforms without invoking any SDK. Every invocation requires a new output directory outside
the checkout. Save it even on failure. Local loopback access is needed only for `--smoke`.

| Row | Build |
| --- | --- |
| `net10` | Unchanged project graph and SDK selection from the source's root `global.json`. |
| `net11-default` | Temporary retarget; pinned GA SDK 11.0.100, no Runtime Async opt-in. |
| `net11-feature` | Same retarget and SDK; add `Features=runtime-async=on` for the product and generated-code consumers. |

All work happens in temporary source exports. The net11 retarget alters four source project
configuration files only in those exports, keeps the generator on `netstandard2.0`, and uses
a command-line `WarningsNotAsErrors=NU1510` so NuGet's retarget warning remains visible. The
script compares the restored package identities of the net11 rows. It does not change package
references. A retarget alone is not shipping support; .NET 11 GA does not make application
Runtime Async a non-preview feature ([announcement](https://devblogs.microsoft.com/dotnet/announcing-dotnet-11/)).

## What to inspect

- Check `provenance.txt`, per-row SDK/runtime details, and source override hashes. Baseline
  SDK selection follows the source's .NET 10 SDK policy and may choose a servicing update;
  report the actual patch instead of inferring it from the target framework.
- `lowering.tsv` records TFM-verified DLL digests and MVIDs, then method implementation flags
  and state machine attributes. It requires 13 known Client, Server, Runtime, Abstractions,
  and generated-consumer methods. The feature arm must show flag `0x2000` on the 11 ordinary
  async methods and legacy lowering on both async iterators. The other arms must have legacy
  lowering throughout. An `AsyncMethodBuilderAttribute` can remain present on a method even
  when Runtime Async replaces the compiler-generated pooled state machine. A negative control
  feeds real default net11 DLLs under the feature label and requires rejection.
- `--smoke` launches a fresh process for each build with that arm's runtime config and
  verifies it loaded the inspected DLLs. On ordinary loopback TCP it checks eight correct
  results each for synchronous integer Unary, intentionally delayed integer Unary, and
  client-streaming. This uses the existing generated benchmark fixture, not a new workload.
  The delayed handler, reflective host, and small sample are not a controlled allocation setup.

For future measurement, `net10` versus `net11-default` is a bundled TFM/compiler/runtime
comparison. Compare the two net11 rows to isolate compiler mode, and record separate JIT and
supported Trim/AOT evidence. The [M01 runner](rpc-allocation-baseline.md) deliberately rejects
net11; do not change or bypass that gate using this smoke. A later M02 measurement runner
should reuse M01's forced-pending and physical-drain semantics rather than timing this tool.
