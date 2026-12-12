# Application-owned deployment inventories

SharpLink 3.0 does not ship the draft `SharpLink.GenerationControl` package. For coordinated generation changes on prepared connection routes, use [built-in version coordination](coordinated-version-change.md).

If a deployment also exchanges custom inventories, remove the old package reference and define the RPC contract and DTOs in your own contract assembly referencing `SharpLink.Sdk`. Use the same application contract on both peers and rebuild both endpoints; the Core API is not a drop-in replacement for the old inventory RPC. The service, inventory publication, epoch/revision acceptance and reconciliation policy remain application-owned.

The central rule is:

> Peer can inform me, but peer cannot mutate me.

## Transport direction and peer semantics

SharpLink v2 currently permits RPC requests to be initiated by the Client. A Server-sent `Request` is a protocol violation, so peer synchronization must not assume a Server can call a Client service.

An application can therefore map logical peer-to-peer synchronization onto the existing transport direction:

- `GetInventoryAsync` lets the Client query the Server's current declared inventory.
- `SynchronizeAsync(clientInventories, ...)` is a Client-initiated duplex stream. The Client sends its own complete inventories/revisions through the request stream; the Server returns its own complete inventories/revisions through the response stream.

Both directions carry declarations only. Neither side receives an RPC that stages, validates, activates, drains, loads, restarts, or otherwise mutates the other endpoint.

## Source of truth and reconnects

Each endpoint's local inventory is the source of truth for that endpoint.

A synchronization stream should begin by sending the endpoint's current complete inventory. Later stream items carry newer complete revisions.

Every inventory also carries an opaque `EndpointEpoch`. `Revision` is comparable only while `EndpointEpoch` is unchanged. An endpoint **must** choose a new epoch whenever its revision sequence can reset or declaration authority changes, including a normal process restart unless the application durably preserves the same ordering sequence. When a receiver observes a different epoch, it must accept that complete inventory as a new ordering domain even if its numeric revision is lower than the last revision seen from the old epoch.

After disconnect, reconnect, notification loss, process restart, or reconnecting to another endpoint instance, the Client opens a new synchronization stream and sends its current complete inventory again; the Server likewise returns its current complete inventory again. `GetInventoryAsync` follows the same rule: historical revisions from another epoch must never be used to reject a response as stale.

This avoids correctness depending on replaying an event log, assuming revisions survive process replacement, or requiring both sides to switch at the same instant.

## Inventory and compatibility metadata

Each inventory has an endpoint epoch, a revision that is monotonic within that epoch, and zero or more generation snapshots. Revisions from different epochs have no ordering relationship. A snapshot carries capability/generation identity, wire identity, generated ABI identity, artifact identity/reference, compatibility metadata, local lifecycle state, and a diagnostic code.

Remote metadata is input to local policy. Applications must not treat a peer-provided artifact reference or compatibility string as permission to execute or load anything.

## Local reconciliation

Either endpoint may change first.

A normal Server-first flow is:

```text
Server g11 -> g12
      |
      +-- server inventory on duplex response --> Client
                                                  |
                                                  +-> compare local/peer
                                                  +-> local policy decides
                                                  +-> local provider updates Client if needed
                                                  +-> Client publishes its new inventory
```

A Client-first flow uses the same stream in the opposite data direction:

```text
Client g11 -> g12
      |
      +-- client inventory on duplex request --> Server
                                                 |
                                                 +-> compare local/peer
                                                 +-> local policy decides
                                                 +-> local provider updates Server if needed
                                                 +-> Server publishes its new inventory
```

Use a local provider for stage, validate, activate and drain. Keep it outside the RPC interface to separate reconciliation policy from materialization. Use structured outcomes for policy decisions; human-readable messages are diagnostic only.

This application pattern does not choose a global authority, implement version solving, or define an automatic rollout algorithm.

## Lifecycle

A local provider can report:

`Absent -> Staged -> Validated -> Ready -> Active -> Draining -> Removed`

`Failed` records a failed local preparation/activation observation. This application pattern does not implement automatic rollback.

## JIT and NativeAOT

A JIT provider can map local stage/validate/activate/drain to collectible `AssemblyLoadContext`, `ISharpLinkAssemblyRegistry`, and application-specific artifact verification.

For NativeAOT, unknown managed assemblies are not loaded in-process. A local provider may return `ProcessReplacementRequired`; the application/deployment layer stages a new binary, starts/restarts the process, and uses normal SharpLink drain/stop semantics for the old process.

The peer only learns the resulting declared generation state. It does not initiate process replacement.

## Non-goals

This application pattern does not provide artifact transfer, credentials, signing roots, signature verification infrastructure, version solving, rollout percentages, health policy, automatic rollback, remote code-execution semantics, or Server-initiated RPC.
