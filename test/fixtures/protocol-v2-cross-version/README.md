# Protocol v2 current-package process fixture

This fixture validates that Client and Server from the same locally packed SharpLink version
interoperate as separate processes across Unary, Client Streaming, Server Streaming, Duplex
Streaming and OneWay. The client explicitly prepares one typed proxy after connecting and uses
it for all five shapes. The historical directory, project and script names are retained for callers;
the original shell command is not a cross-version matrix and does not establish 2.0.3 ↔ 3.0 compatibility.

SharpLink 3.0 uses Generated API 5 with the exact ABI identity
`sharplink-3.0-api5-prepared-contract-v1`, independently of Protocol v2 minor and floor 5.
The release boundary requires current-package interoperability
and correct rejection of incompatible inputs, not successful cross-major interoperability.
Protocol negotiation, ABI admission and contract-hash rejection have separate focused tests.
The TCP legacy-minor test sends normal minor 2, 3, and 4 handshake offers and checks for
`Unimplemented` and connection termination without authentication. Its current-minor control uses
a generated proxy and checks that only explicit preparation allows the business call.

Run `eng/verify-protocol-v2-cross-version.sh` after packing the current `VersionPrefix` into
`artifacts/nuget`. A successful run is evidence only for those exact current packages. This README
states the intended coverage, not the test status of any release candidate.

## 3.3.0 release boundary

The release job checks the candidate against the signed 3.2.0 baseline and
signed 3.1.0 and 3.0.0 packages. Each self-pair and both directions between the candidate
and each published 3.x version must complete all five RPC shapes. A separate
candidate ABI host must register each published 3.x generated assembly.
The signed 2.0.3 control must work with itself, fail both mixed connections
with `Unimplemented` before business dispatch, and fail ABI admission on 3.3.0.

Use the 16 candidate packages and symbols from a single build. Extract
`packages.sha256` from its `pack-origin.zip` and pass the full source commit.

```sh
python3 -B eng/verify-release-boundary.py --candidate "$PACKAGES" \
  --candidate-hashes "$ORIGIN/packages.sha256" --commit "$SHA" --unsigned-candidate
```

After publication, use the signed downloads, matching symbol packages and
a separate SHA256 inventory. Omit `--unsigned-candidate`. Keep the original
inventory unchanged. Each inventory line uses the sha256sum format
`<64 hex digits>  <basename>`.

The wrapper downloads five packages per historical version (Abstractions,
Client, Runtime, Sdk and Server), checks `eng/package-hashes`, and stages
Microsoft.* and System.* dependencies in a temporary local feed. The underlying
`eng/verify-package-pairs.py` checks signatures, package identities and hashes,
then restores consumers from local feeds only. Revocation checks follow host
policy. To run the full matrix with existing feeds, pass `--dependencies` and
the following options in addition to the candidate arguments.

| Signed version | Package directory | Trusted inventory |
| --- | --- | --- |
| 3.2.0 | `--baseline` | `--baseline-hashes eng/package-hashes/3.2.0.sha256` |
| 3.1.0 | `--previous` | `--previous-hashes eng/package-hashes/3.1.0.sha256` |
| 3.0.0 | `--compatible` | `--compatible-hashes eng/package-hashes/3.0.0.sha256` |
| 2.0.3 | `--legacy` | `--legacy-hashes eng/package-hashes/2.0.3.sha256` |

Each peer uses fresh build and cache directories. The original two-directory
CLI still accepts 2.0.3 as `--baseline` with its matching inventory when all
additional package sets are omitted. That run covers only the negative control
and the two self-pairs.
