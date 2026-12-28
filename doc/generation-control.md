# Application-owned deployment inventories

Use an application-owned inventory when peers need to exchange deployment information such as an artifact reference, an approval decision or a rollout state. SharpLink 4.0 already provides narrower operations for several common needs.

| Need | Operation |
| --- | --- |
| Inspect locally installed contracts or services | `GetLocalVersionInventory()` on the client or server. |
| Inspect the listener's published versions | `await client.QueryPeerVersionInventoryAsync(cancellationToken)` for a single Ready connection. With multiple connections, select one from `client.GetVersionConnections()` and pass it as the first argument. Reading inventory grants no call routes. |
| Inspect method and DTO shapes | Read the [generated schema](contracts-and-codecs.md#生成和读取-schema) for contracts that opt in to discovery. |
| Coordinate a replacement and resume prepared routes | Configure [built-in version coordination](coordinated-version-change.md) before connecting and join the change on both sides. |
| Split requests between two compatible bindings | Use a local routing policy for [same-session canaries](generation-lifecycle.md#same-session-canaries). |

SharpLink 4.0 does not ship the draft `SharpLink.GenerationControl` package. To migrate a custom inventory, remove the draft reference and define the RPC contract and DTOs in an application assembly referencing `SharpLink.Sdk`. Rebuild both peers with generated ABI 6 and [Protocol v3](protocol-v3.md). The application owns the service, inventory publication, epoch and revision checks, and reconciliation policy.

**A peer can declare its state. Only local policy can authorize a deployment change.**

## Transport direction and peer semantics

The simplest arrangement uses ordinary client-initiated RPC. The following names are examples for the application's contract.

- `GetInventoryAsync` lets the dialer query the listener's current declared inventory.
- `SynchronizeAsync(clientInventories, ...)` opens a duplex stream. The dialer sends complete inventories on the request stream and the listener returns its own complete inventories on the response stream.

The listener can also query the dialer through [Peer RPC](peer-rpc.md) when both endpoints negotiate reverse calls. Register the inventory instance on the dialer with `AddService<IInventory>(instance)` from the Server package. On the listener, enable Peer RPC with `EnablePeerRpc()` or `OnPeerConnected(...)` and explicitly register any forward services. Configure reverse authentication with `UsePeerAuthenticator(...)` on both sides independently of forward authentication.

Wait for the listener's peer notification or locate the calling session with `server.Peers.TryGetSessionById(call.SessionId, out var peer)` when a session ID is available. Reverse readiness can follow `client.ConnectAsync`. A proxy obtained from `peer.GetProxy<IInventory>()` belongs to that physical connection. After reconnecting, acquire a new session and proxy.

Choose which side opens each synchronization stream. Keep staging, activation, draining and restart operations outside this inventory contract.

## Source of truth and reconnects

Each endpoint's local inventory is the source of truth for that endpoint.

A synchronization stream should begin by sending the endpoint's current complete inventory. Later stream items carry newer complete revisions.

Every inventory also carries an opaque `EndpointEpoch`. `Revision` is comparable only while `EndpointEpoch` is unchanged. An endpoint **must** choose a new epoch whenever its revision sequence can reset or declaration authority changes, including a normal process restart unless the application durably preserves the same ordering sequence. When a receiver observes a different epoch, it must accept that complete inventory as a new ordering domain even if its numeric revision is lower than the last revision seen from the old epoch.

After a disconnect, missed notification, restart or endpoint change, reopen the stream and exchange both complete inventories. Apply the same epoch check to `GetInventoryAsync`. Keep the application epoch independent of physical session IDs, connection-local routes and framework publication counters.

This avoids correctness depending on replaying an event log, assuming revisions survive process replacement, or requiring both sides to switch at the same instant.

## Inventory and compatibility metadata

Each inventory has an endpoint epoch, a revision that is monotonic within that epoch, and zero or more generation snapshots. Revisions from different epochs have no ordering relationship. A snapshot carries capability/generation identity, wire identity, generated ABI identity, artifact identity/reference, compatibility metadata, local lifecycle state, and a diagnostic code.

Remote metadata is input to local policy. Applications must not treat a peer-provided artifact reference or compatibility string as permission to execute or load anything.

## Local reconciliation

Either endpoint may change first.

In a Server-first deployment the listener publishes its change on the response stream.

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

In a Client-first deployment the dialer publishes its change on the request stream.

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

Use a local provider for stage, validate, activate and drain. Keep it outside the RPC interface to separate reconciliation policy from materialization. Use structured outcomes for policy decisions. Human-readable messages are diagnostic only.

This application pattern does not choose a global authority, implement version solving, or define an automatic rollout algorithm.

## Lifecycle

A local provider might report the following application states.

`Absent -> Staged -> Validated -> Ready -> Active -> Draining -> Removed`

`Failed` records a failed local preparation/activation observation. This application pattern does not implement automatic rollback.

## JIT and NativeAOT

A JIT provider can map local stage/validate/activate/drain to collectible `AssemblyLoadContext`, `ISharpLinkAssemblyRegistry`, and application-specific artifact verification.

For NativeAOT, unknown managed assemblies are not loaded in-process. A local provider may return an application-defined `ProcessReplacementRequired` outcome. The deployment layer stages a new binary, starts/restarts the process, and uses normal SharpLink drain/stop semantics for the old process.

The peer only learns the resulting declared generation state. It does not initiate process replacement.

## Non-goals

This application pattern does not provide artifact transfer, credentials, signing roots, signature verification infrastructure, version solving, health policy or automatic rollback. Applications choose rollout percentages and decide when to change them.
