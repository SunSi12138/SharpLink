# RPC wire identity and contract binding

SharpLink 4.0 uses [Protocol v3](protocol-v3.md). A generated client can keep calling an existing method after the server adds another method to the same contract. The reverse deployment order can fail. A newer client asks the server to validate **every method it declares**, including methods the application has yet to call.

## Identity model

| Identity | Scope | Use |
|---|---|---|
| Generated API 6 and `sharplink-4.0-api6-route64-schema-v1` | One process | Admit a generated assembly before constructing its manifest |
| `ContractId` and `MethodId` | Logical contract and method | Locate candidates for compatibility checks |
| `RpcAssemblyHash` | A generated RPC assembly | Identify the assembly's canonical RPC surface with a 128-bit fingerprint |
| `SignatureHash` | One generated method | Check a requested method against the registered implementation |
| Binding ID and target | One direction of a physical session | Track the registration and its release or invalidation |
| `RpcRouteId` | One method grant on that session | Dispatch a business request to a slot with a matching generation |

The generator hashes the logical assembly identity and the ordered contract identities. Each contract incorporates its method IDs and method hashes. The method hash includes invocation kind, cancellation, idempotence, declared timeout, ordered payload parameters, stream shape, nullability and the relevant codec identities. The generated `SignatureHash` uses the high 64 bits of that method hash.

Lookup IDs alone cannot establish compatibility. Changing an opaque codec's encoding requires updating its declared semantic identity and regenerating dependent assemblies. See [codec compatibility](codec-compatibility.md) for the separate layout checks that apply to raw values.

## Remote discovery

The 4.0 client requires the `ContractManifest` capability. After the handshake response, the server publishes a snapshot containing a registry generation and an ordered set of contract IDs with their owning assembly fingerprints. The client reads the initial snapshot before publishing the connection as Ready. Subsequent snapshots can combine multiple registry changes.

A manifest describes availability. A binding grants method routes. The optional [schema service](cli.md) separately exposes authorized descriptions of fields, types and methods. A caller can use a generated proxy without enabling schema discovery.

## Bind-time validation

The client normally offers eligible static contracts in the handshake. `RegisterContract<T>()` and `RequireContract<T>()` replace implicit discovery with an explicit list. A failed optional grant need not prevent readiness. Every required grant must be present before the connection becomes Ready. A binding that exceeds the client's handshake budget can require a separate Bind before readiness.

`CreateProxy<TContract>()` creates a local handle. An ordinary first call or an explicit `PrepareAsync` can reuse an existing grant. When a new grant is needed, the selected session and the kind of request determine the compatibility check.

| Path | Validation |
|---|---|
| Handshake or Bind with a method list | The server checks every requested method ID and signature against one registry snapshot. A signature of zero cannot establish compatibility across different fingerprints. A successful grant covers the requested set, even if the server implements additional methods. |
| Ordinary generated Bind with an exact manifest fingerprint | The client can omit the method list. The server still validates the fingerprint against the selected registration. |
| Ordinary generated Bind with a different fingerprint | The client can send all its method signatures when the remote entry exists, the new fingerprint has not been marked superseded for this registration, and all signatures are nonzero. The list must be nonempty, within the route limit and able to fit its acknowledgement in a frame. |
| Client built from a discovered schema | The selected session must advertise the exact owning fingerprint. Fetch the current schema again if the owner changes, including after reconnect. |
| Explicit version observation | The client verifies the observed authority, target and local identity. An exact observation can bypass the broadcast snapshot. The server still checks the selected target and its eligibility. |

A handshake declaration with no methods can describe an older empty interface. If its fingerprint is unknown and the server now has methods, the server reports `Incompatible` for that declaration. Other optional or required declarations can still succeed. A required incompatible declaration fails the connection with `FailedPrecondition`. An empty declaration claiming a known fingerprint for a nonempty contract remains a protocol error.

A staged candidate can retain the previous generation's fingerprint after verifying preservation of the primary's method set. A fixed-size Bind without method declarations therefore requires a fingerprint accepted by that registration. A method-list Bind checks all supplied signatures even if the fingerprint matches.

For example, suppose R1 defines `QuoteAsync` and R2 adds `QuoteBatchAsync` under the same contract ID. R1 can bind to R2 if the original method signature still matches. R2 requesting both methods from R1 cannot obtain a partial grant. Changing a field's positional encoding, switching a stream to a scalar or changing the semantics of an existing codec requires a separate compatibility review.

## Calling and retiring routes

A successful `BindAck` identifies the server, registry epoch, physical session, registration and publication, and maps method IDs to 8-byte route handles. Ordinary requests carry one route handle. The server verifies the slot and generation before dispatch. Request metadata does not contribute to the binding identity.

A later snapshot informs future preparations without retargeting an existing route. Work already admitted to an old registration retains it until completion. On retirement the server invalidates grants, while a client can explicitly release them. Reconnects, endpoint replacements and reverse Peer sessions all require their own grants.

Use [dual-generation routing](rfc/4.0/RFC-003-dynamic-capabilities-v2-and-schema-introspection.md) to prepare and select a compatible candidate on the same session. [Coordinated replacement](coordinated-version-change.md) uses a separate explicit target agreement. `WaitForRemoteContractAsync` continues to wait for the specified fingerprint, even when a method-list Bind could succeed.

## Operational interpretation

| Symptom | What to check |
|---|---|
| `IncompatibleManifest` during local loading | Verify the loaded assembly path and SDK, regenerate all contracts, codecs, stubs and plugins for the same ABI. |
| `FailedPrecondition` during preparation | Check the selected session's manifest, required declarations, owner fingerprint, method signatures and codec identities. A missing contract or incompatible requested method can fail before any business request is sent. |
| `Unavailable` during preparation | Check for a lost session, a retiring registration or a target changed between discovery and Bind. Reacquire the current connection or observation before retrying. |
| `ResourceExhausted` during ordinary Bind | Inspect the connection's binding count, active route count and the negotiated frame size for the complete acknowledgement. |

The [3.x protocol](protocol-v2.md) used an exact assembly-fingerprint check and sent a binding ID plus a method ID on ordinary requests. Method-level evolution applies within the 4.0 protocol family. Deploy 3.x and 4.0 in separate groups as described in the [migration guide](migration.md).
