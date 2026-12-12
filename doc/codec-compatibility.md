# SharpLink 3.0 · UnsafeBlitCodec compatibility

`UnsafeBlitCodec<T>` copies the managed representation of a value without managed references.
The [generated factory declares its ABI requirement](unsafe-blit-3.0-migration.md).
Equal logical values do not guarantee identical bytes. Compatibility is specific to
the actual producer, consumer and layout, not just an OS or a successful build.

## Release coverage

[Issue #253](https://github.com/SunSi12138/SharpLink/issues/253) tracks the results for
one frozen SharpLink 3.0 commit. This is the test plan, **not** a pass list.
Use the exact same checkout for each producer and consumer. Do not combine runs
across source revisions or substitute RPC/transport smoke tests.

| Role | Producers → consumers | Entry |
| --- | --- | --- |
| Required desktop | .NET 10 CoreCLR JIT on Linux, Windows and macOS, each x64 and arm64. Every host reads all six corpora, including its own (36 directed edges). | [Codec Compatibility](../.github/workflows/codec-compatibility.yml), `desktop` summary |
| Required mobile | Linux x64 .NET 10 desktop → Android x64 emulator (.NET 10 CoreCLR) and iOS arm64 simulator (.NET 11 CoreCLR); each mobile host also reads its own corpus (4 edges). | [Codec Mobile Evidence](../.github/workflows/codec-mobile-compatibility.yml), required jobs |
| Additional desktop | On **one OS and architecture at a time**, .NET 10 and .NET 11, each CoreCLR JIT and NativeAOT. Each reads all four corpora (16 edges, including self). | Codec Compatibility with `runtime_pair_evidence: true` |
| Browser evidence | Chrome wasm32 .NET 10 Mono and .NET 11 CoreCLR each exchange corpora both ways with all six required desktops and read their own. Browser CoreCLR also reads Browser Mono. | Codec Compatibility with `browser_evidence: true` |
| Experimental mobile | iOS x64 CoreCLR simulator when the hosted toolchain permits it. | Codec Mobile Evidence, experimental job |

Only actual device runs support device claims. Neither simulator coverage nor a
Linux reference implies a mobile-to-desktop reverse edge or mobile-to-mobile
coverage. Additional evidence cannot substitute for the required jobs or silently
expand the supported ABI. The separate wire and generated-assembly migration
checks in [#1194](https://github.com/SunSi12138/SharpLink/issues/1194) still apply.

## Probe and artifacts

The [probe](../test/SharpLink.CodecCompatibility) directly exercises the codec through
a test-only friend assembly. The [fixture registry](../test/SharpLink.CodecCompatibility/Fixtures.cs)
is shared with the Browser, Android and iOS hosts. It defines the samples; captured
bytes are evidence, not golden files. Set `SHARPLINK_COMMIT` to the full frozen
SHA and `SHARPLINK_SDK_VERSION` to the SDK that built the host.

```text
SharpLink.CodecCompatibility describe
SharpLink.CodecCompatibility produce --output <corpus>
SharpLink.CodecCompatibility verify --input <corpora-root> --output <consumer>/verification.json
SharpLink.CodecCompatibility self --output <scratch>
SharpLink.CodecCompatibility summarize --input <consumers-root> --output <report> --profile desktop
```

The desktop aggregator **does not perform remote decodes**. Run `verify` on each actual
consumer. Use the mobile workflow's own checks for the required CoreCLR edges;
the standalone `mobile` and `android-arm64-device` summary profiles have different graphs.

### GitHub Actions runbook

Use **Codec Compatibility → Run workflow** on the frozen ref. Select both
`browser_evidence` and `runtime_pair_evidence`. Verify the run's head SHA before
admitting any results. The release gate still runs the required desktop and
mobile checks; the additional comparison is a manual dispatch on that same SHA,
not an extra cost on ordinary PRs. A CLI equivalent is:

```bash
gh workflow run codec-compatibility.yml --ref "$frozen_ref" -f browser_evidence=true -f runtime_pair_evidence=true
# After completion, use the run ID for the frozen SHA:
gh run view "$run" --json headSha,conclusion,jobs
gh run download "$run" --pattern 'codec-runtime-pair-*' --dir artifacts/frozen-pairs
```

Each of the six desktop runners uses the pinned .NET 11 SDK, both desktop runtimes
and its own NativeAOT toolchain. [The runner](../eng/run-codec-runtime-pair.mjs)
publishes four executables, produces four corpora, verifies each corpus on each
consumer, then invokes `summarize --profile runtime-pair`. This is **not** a
24-host all-to-all graph. Keep each `codec-runtime-pair-<host>` artifact separate.
Verify `sha256sum -c SHA256SUMS` from its root and read
`summary/compatibility-summary.{json,md}` alongside the four consumer reports.
A partial artifact from a failed job is diagnostic only. Retain the artifacts
before expiry. The desktop, Browser and mobile artifacts retain their own scopes.

The NativeAOT label is selected at publish time and checked against the observed
compilation mode. Its diagnostic value text may only show the type name. The
comparison itself always uses the typed values, not the text. If a toolchain is
unavailable, report the missing edges; a partial graph cannot pass `runtime-pair`.

## Reading and retaining results

- Preserve the run URL, build inputs, binary and corpus SHA-256 digests, versioned
  `manifest.json`, raw case bytes, each `verification.json`, and the JSON/Markdown
  summaries. Portable hosts exchange a JSON envelope with the same fixture
  metadata. Record SDK, runtime family and provenance, runtime version, TFM,
  RID, OS, OS/process architectures, pointer size, endianness, compilation mode
  and execution environment. Keep temporary evidence out of the checkout.
- Reconcile **producer × consumer × fixture**. Report pass, failure, not run or
  not applicable with reasons. A missing, duplicate, mixed-commit, misidentified
  or hash-inconsistent required row cannot pass. Preserve failures even if a
  workflow marks an evidence job nonblocking.
- Report sizes, field offsets where available, SHA-256, byte equality and first
  differing offset separately from semantic equality. For equal-size fixtures
  larger than one byte, split a real `ReadOnlySequence<byte>` inside the value.
  Both contiguous and segmented typed reads must recover the logical value.
  Self failures, incompatible fixed layouts, decode rejections and value mismatches
  on required contract edges block release. Different bytes with successful
  logical reads are evidence, not automatically a failure.
- Fixed-width, sequential, explicit, packing, nested, enum and large-struct
  controls include segmented stack and pooled-copy paths. Temporal comparisons
  include `DateTime.Kind` and `DateTimeOffset.Offset`. Portable
  `builtin-semantic-raw` cases compare representations only: semantic fields are
  **null / not run**, not success. This is not a claim about specialized codecs.
- Native-width differences are `EXPECTED_ARCH_DEPENDENT` only across different
  pointer widths. Browser ↔ desktop and Browser cross-runtime Auto layout
  differences are evidence, not a portable ABI. Mono is not a general guarantee.
- Padding poison uses different source bytes with the same logical fields;
  retain source/wire hashes, known padding offsets and actual differing offsets.
  Padding can reach the wire and is not canonical. Do not infer a required
  packing or production codec change from a byte-only difference.
