# SharpLink 5.0 package interoperability

The historical project and script names remain available. Run
`eng/verify-protocol-v2-cross-version.sh` after packing the current version into
`artifacts/nuget` for a current-package TCP smoke check. Both processes use
Protocol v4 and the same local packages.

## Release checks

[Release Gate](../../../.github/workflows/release-gate.yml) runs
`eng/verify-release-boundary.py` with `--unsigned-candidate` and the frozen
build's source commit and hash inventory before publication. The historical
packages must always be signed. The signed post-publication check is described
below.

The current fixture restores `SharpLink.Core`, Abstractions, Runtime and Sdk.
The published rejection controls use the original five split packages.
The gate checks source commits, package identities, archive hashes and signatures,
then compares restored archives and output DLLs, including both implementation
assemblies in `SharpLink.Core`. Each restore and output directory is isolated.

Every version must pass its own five RPCs across processes. These cover unary,
client streaming, server streaming, duplex streaming and one-way calls. The 5.0
fixture publishes a service on a Node and binds its proxy on an active session.
The 4.1 self-test checks all previously required capabilities.

The signed versions 2.0.3, 3.0.0 through 3.3.0 and 4.1.0 must reject mixed
connections with 5.0 in both directions. A loopback observer forwards the
original handshake, verifies its protocol header and checks for closure before
acknowledgement. The calling process must observe a handshake disconnect and
the receiving process must report zero dispatches. The 2.x and 3.x servers
also have to log the expected invalid magic violation.

A separate 5.0 host imports each fixture in a fresh process. The current
assembly must pass API 7, Protocol 4, Schema 1 and exact identity checks,
publish a generated service, expose portable enum members and return 42.
All historical fixtures must fail before activation with their own generator
version, API, protocol and ABI in the rejection message. Timeouts, unsuccessful
builds and unexpected exceptions fail the gate.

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
