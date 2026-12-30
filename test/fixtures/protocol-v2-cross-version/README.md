# SharpLink 4.1 package interoperability

The historical project and script names remain available. Run
`eng/verify-protocol-v2-cross-version.sh` after packing the current version into
`artifacts/nuget` for a current-package TCP smoke check. Both processes use
Protocol v3 and the same local packages.

## Release checks

[Release Gate](../../../.github/workflows/release-gate.yml) runs
`eng/verify-release-boundary.py` with `--unsigned-candidate` and the frozen
build's source commit and hash inventory before publication. The historical
packages must always be signed. The signed post-publication check is described
below.

The 4.x compatibility baseline is the signed 4.1.0 release. Even when the local
candidate also uses 4.1.0, each source gets a separate package feed, dependency
restore, fixture output and cache. Both builds use the same contract assembly
name so their RPC identities are comparable.

The five core packages are Abstractions, Client, Runtime, Sdk and Server. The gate
checks their source commits, package identities, archive hashes and signatures,
then checks restored archives and output DLL bytes. The published 4.1.0 commit must
match the published baseline in `eng/release-versions.json`.

Every version must pass its own five RPCs across processes. These cover unary,
client streaming, server streaming, duplex streaming and one-way calls. The 2.x
fixture uses `Get`, 3.x prepares a typed proxy, and 4.x uses `GetProxy` with
automatic binding.

Both the candidate and the signed 4.1.0 baseline must pass their own self-pairs
and both mixed directions. All four combinations must complete the five RPCs
and negotiate `ContractManifest`, `FlowControl`, `GoAwayRequestBound` and
`BootstrapBindWindow` over TCP.

Each Protocol v2 peer must reject mixed connections
with the candidate in both directions before any service dispatch.

* The candidate server returns a Protocol v3 error frame with `Unimplemented` for a v2
  handshake. A loopback relay checks the request header and error frame and
  forwards the original bytes. The published client must identify the v3 magic
  byte as a protocol violation.
* A published v2 server must log the `invalid_magic` protocol violation and close
  the connection. The candidate client must report disconnection during the handshake.

A separate host built from the candidate registers each fixture in a fresh
process. Both 4.1.0 builds must pass client and server registration using
Generated API 6 and the released ABI identity
`sharplink-4.0-api6-route64-schema-v1`. The host verifies schema enum members,
portability and a generated proxy call returning 42.
Each 2.x or 3.x fixture must yield
`IncompatibleManifest` with its own generator version, API, protocol and ABI.
Timeouts, unsuccessful builds and unexpected exceptions fail the gate.

## Running the full matrix

Use all candidate packages and symbols from one build. Extract
`packages.sha256` from its `pack-origin.zip` and pass the full source commit.

```sh
python3 -B eng/verify-release-boundary.py --candidate "$PACKAGES" \
  --candidate-hashes "$ORIGIN/packages.sha256" --commit "$SHA" --unsigned-candidate
```

For the published check, supply the signed downloads and matching symbols,
pass their own trusted inventory, and omit `--unsigned-candidate`. Keep the
original build inventory unchanged. Each inventory line uses the sha256sum
format `<64 hex digits>  <basename>`.

The wrapper downloads the five signed packages per historical version, checks
`eng/package-hashes`, and stages Microsoft.* and System.* dependencies in a
temporary local feed. To supply existing feeds directly, use
`eng/verify-package-pairs.py` with the same candidate arguments, `--dependencies`
and all six pairs of options below. Signature revocation checks follow host
policy.

| Signed version | Package directory | Trusted inventory |
| --- | --- | --- |
| 4.1.0 | `--baseline` | `--baseline-hashes eng/package-hashes/4.1.0.sha256` |
| 3.3.0 | `--v33` | `--v33-hashes eng/package-hashes/3.3.0.sha256` |
| 3.2.0 | `--v32` | `--v32-hashes eng/package-hashes/3.2.0.sha256` |
| 3.1.0 | `--previous` | `--previous-hashes eng/package-hashes/3.1.0.sha256` |
| 3.0.0 | `--compatible` | `--compatible-hashes eng/package-hashes/3.0.0.sha256` |
| 2.0.3 | `--legacy` | `--legacy-hashes eng/package-hashes/2.0.3.sha256` |

The `--compatible` option keeps its historical name for callers. Its 3.0.0
packages must reject mixed connections to 4.1 just like all other v2 peers.
