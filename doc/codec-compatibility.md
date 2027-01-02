# SharpLink codec compatibility

## SharpLink 4.1

A working RPC deployment needs compatible generated code, matching method
semantics and a representation that the actual producer and consumer can both
read. [Protocol v3](protocol-v3.md) negotiates the session. Its little-endian
frame fields do not change the native memory layout of a raw payload.

### Generated codec identity

Use the 4.1 SDK to rebuild contracts, services, plugins and applications.
When upgrading from 4.0, account for the [public API changes](migration.md)
even though the generated ABI is unchanged.
Generated API 6 uses `sharplink-4.0-api6-route64-schema-v1`. The runtime checks
this identity when loading the manifest. Changing a version attribute alone
cannot update a codec factory or a generated method descriptor.

Method signatures incorporate codec identities for arguments, return values
and stream elements. When an opaque handwritten codec or adapter changes its
wire semantics, update its `RpcCodecSemanticIdentity` and regenerate dependent
contracts. The generator combines an adapter's declared identity with the
closed target type. It cannot infer a schema change inside a third-party
serializer. Review the [binding rules](rpc-wire-identity.md) before deploying
an additive change.

### UnsafeBlit runtime requirements

`UnsafeBlitCodec<T>` copies the managed representation, including padding.
The type must contain no managed references. The generated path checks the
following conditions before returning a raw codec.

- The active registration, factory instance, target type and declared ABI
  requirement must belong to the same admitted manifest.
- The current generated implementation requires both the declared native
  pointer width and the runtime pointer size to be eight bytes.
- A layout that uses the raw `DateTimeOffset` ABI also requires the runtime
  layout probe to succeed. The generator propagates that requirement through
  nested structures and fixed buffers.

An unsupported generated ABI or a mismatch with the registered factory can
raise `PlatformNotSupportedException`. An arbitrary unmanaged type cannot
obtain a raw codec through a reflection fallback. A passing runtime check
still leaves both endpoints responsible for matching field layout, packing,
endianness and value semantics. Review [padding exposure](unsafe-blit-padding-security.md)
before allowing raw values across trust boundaries. Prefer explicit field-wise
encoding when layouts may differ.

For standalone checks of admitted generated codecs, build and dispose an
isolated `SharpLinkRuntimeContext` with `SharpLinkRuntimeContextBuilder`.
Use `context.Codecs.GetCodec<T>()` for a globally registered codec. A contract
with its own codec policy uses its owning provider, available through
`RpcGeneratedCodecResolver.GetProvider(context, ownerAssembly)`. Test the same
provider and payload types used by the application, including segmented input.

### Handwritten codec resolution

Pass the exact assembly that owns the contract to
`RpcGeneratedCodecResolver.GetProvider(context, typeof(TContract).Assembly)`.
For a dynamically loaded contract, use `contractType.Assembly` from the active
registration. The former `Type` overload performed the same conversion.
Assemblies with the same name in different load contexts can own different
providers. Custom contexts implement `IRpcContractCodecProviderResolver` to
resolve each assembly instance.

### Evaluating a release

Record the exact revision, runtime, platform, compilation mode, producer,
consumer and payload type for each observation. Verify both directions when
both directions are required. A direct codec test measures the representation
independently of RPC setup. Verify generated assembly loading, method binding
and [version migration](migration.md) separately.

## Historical SharpLink 3.0 evidence plan

The remaining sections preserve the 3.0 matrix, workflow procedure and
interpretation rules. They establish no pass status for 4.0 or 4.1. The historical
[UnsafeBlit migration guide](unsafe-blit-3.0-migration.md) describes the
generated-factory transition in that release.

### Release coverage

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

### Probe and artifacts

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

#### GitHub Actions runbook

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

Each new typed verification row records `differingByteOffsets` for the actual
producer bytes and the consumer's encoding in that verification process. Offsets
are zero-based, strictly increasing and include any extra bytes when lengths
differ. An empty array means byte equality. A missing array in an old report
means the full comparison was not retained. The current `runtime-pair` summary
requires the array, checks it against the first difference, equality flag, sizes
and hashes, and checks repeated comparisons of the same two byte strings in
either order. Rebuild and rerun all four lanes for current evidence.

The desktop probe also checks that five time-bearing containers reject a
different offset for the same UTC instant. These controls run separately from
the corpus rows. The comparison checks the original fields, local ticks, UTC
ticks and offset on both contiguous and segmented reads.

### Reading and retaining results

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
