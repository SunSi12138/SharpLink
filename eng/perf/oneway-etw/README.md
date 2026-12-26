# OneWay and ACK allocation stacks on Windows

Use the same checkout and Windows Release net10.0 JIT build for both steps.
Keep `SharpLinkBuildRoot` consistent with that build. The existing
`SharpLink.Benchmarks.exe` apphost and its DLL must be present. The collector
uses 64-bit Python 3 on Windows 10 or later with permission to start a user ETW
session. It does not install tools, configure logging or enable kernel providers.
Run from the repository root with a fresh output path for every attempt.
If the scripts live in a separate tooling checkout, add `--checkout <benchmark-root>`
to the capture command. The named checkout supplies the feature definitions, validator and apphost.
Resolve the TraceEvent DLL using the corresponding benchmark build.

## 1. Collect exact byte counts without tracing

```powershell
$dest = Join-Path $env:TEMP ("sl-" + [guid]::NewGuid().ToString('N'))
python eng/feature-matrix.py --mode allocation --feature-profile tcp-oneway-plain --feature-profile tcp-ack-plain --output "$dest/plain"
if ($LASTEXITCODE) { throw 'Invalid baseline' }
```

Keep the raw reports and receipts. Compare logical and drained bytes per side
for each 128 and 512 call window. Check both zero-call controls independently.
Keep warmup and controls separate. Repeat the untraced run in new directories
when comparing builds. The ACK witness must remain pending while the handler
is held. OneWay counts local acceptances and separately verifies remote receipt
and completion. Only the OneWay cell supports the matrix's performance mode.

## 2. Find potential allocation sites in separate diagnostic runs

```powershell
$bin = python eng/build_layout.py bin test/SharpLink.Benchmarks
if ($LASTEXITCODE) { throw 'Cannot resolve Release build directory' }
$reader = Join-Path $bin 'Microsoft.Diagnostics.Tracing.TraceEvent.dll'
$tools = 'eng/perf/oneway-etw'
foreach ($cell in 'tcp-oneway-plain', 'tcp-ack-plain') {
    python "$tools/capture.py" $cell "$dest/$cell"
    if ($LASTEXITCODE) { throw "Capture failed for $cell" }
    pwsh -NoProfile -File "$tools/summarize.ps1" -Directory "$dest/$cell" -TraceEventDll $reader
    if ($LASTEXITCODE) { throw "Stack attribution inconclusive for $cell" }
}
```

The offline reader uses PowerShell 7 with TraceEvent and its adjacent dependencies
from BenchmarkDotNet. If those dependencies are unavailable on the target,
run the Python captures alone and analyze the resulting directories elsewhere
with a compatible local TraceEvent installation. Keep traces private. They can
contain paths and managed type names.

Each capture creates a uniquely named temporary copy of the apphost next to
its DLL. The existing peer launcher reuses the same executable. The ETW
executable-name filter is installed on the CLR provider before launch, with no
unfiltered fallback. The session stops and the copy is removed during normal
cleanup, including exceptions. An abrupt collector termination can leave the
printed session and temporary executable behind. Only clean up that specific
session and file. The script validates the existing matrix receipt and the
launched client PID before writing `validated.json`. The reader rejects CLR
events from unexpected PIDs and checks coverage of both peers.

Inspect `ticks.csv` for event QPC timestamps and leaf-to-caller stacks and `sites.csv` for sample counts
grouped by role, allocated type and first resolved SharpLink frame. The first
frame may be in the fixture. Inspect the full stack before assigning a site.
The matrix emits no window markers. These samples include startup, the ACK
witness, warmup, controls, workload, serialization and shutdown. Missing ticks
cannot demonstrate zero allocation. Avoid deriving per-RPC bytes from ticks
or comparing traced totals with untraced ones.

| Hypothesis | Evidence to look for |
| --- | --- |
| OneWay bursts increase outstanding frame ownership. | Client stacks under `SendRpcCall` involving `SharpLinkBufferWriterPool.RentCore`, `PooledByteBufferWriter.Activate`, or frame queue growth. Check for size-dependent steps across untraced windows. |
| Sender batches exceed previous capacity. | Pump-thread `List<OwnedFrame>` growth or output-buffer rents during flush. Look separately for queue segments on the producer. |
| ACK suspensions miss a pool. | Client boxes under `__AwaitPooledUnaryAcknowledgement` or pending-call registration, distinct from server response publication. Check the held-handler witness as a possible one-time source. |

The plain untimed OneWay path sets `observeEmission` to false and supplies no
pending table. A deadline waiter or flush completion source on another stack
requires separate attribution. The noncollectible generated ACK adapter already
uses a pooling async method builder. None of these hypotheses establishes a
hot allocation without reproduction and a controlled untraced comparison.
