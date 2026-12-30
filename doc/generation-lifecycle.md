# Generation lifecycle contract

SharpLink 4.1 uses the following lifecycle for ordinary replacement of a registration, cluster or endpoint.

```text
Prepare -> Validate -> Publish -> Retire -> Drain -> Reclaim
```

`Publish` commits an ordinary replacement. New eligible work observes the new generation, the old generation retires, and cleanup remains framework-owned even if the initiating caller stops waiting. Publishing a [canary](#same-session-canaries) keeps both generations available. [Coordinated version changes](coordinated-version-change.md) also distinguish server publication from each client's route resumption.

Each subsystem implements its own transitions. Here `Prepare` means constructing a candidate. Ordinary proxies from `client.GetProxy<T>()` can bind on first use. Calling `PrepareAsync` explicitly is useful when a route must be ready before a rollout.

## Canonical invariants

### Prepare and Validate

- Candidate construction is not externally visible.
- Validation completes against the generation that will be replaced before publication.
- Failure before publication releases candidate-owned resources exactly once. Some operations also accept cancellation during preparation. For ordinary assembly replacement, cancellation affects only the caller's wait.
- A failed candidate cannot mutate or partially publish the current generation.

### Publish

- Each subsystem publishes atomically. Readers see either the previous generation or the committed replacement.
- Caller cancellation after publication cannot roll back the committed generation.
- Cleanup failure after publication is reported/observed as cleanup failure and never resurrects the retired generation.

### Retire, Drain, Reclaim

- Retirement stops new ownership where the subsystem has an acquisition boundary.
- Existing calls/streams/leases keep their old generation dependencies alive.
- Reclaim is driven by explicit ownership becoming empty, or by the subsystem's documented forced-drain policy. It is not driven by an arbitrary delayed-dispose timer.
- Reclaim/dispose is exact-once for generation-owned resources.

The internal `SharpLinkRetirementHandle` lets callers observe retirement after publication. It wraps framework-owned retirement work without linking caller cancellation to that work. Dynamic-module unregister and multi-cluster slot retirement use it. It deliberately does not own candidate rollback, validation, leases, or subsystem-specific force policy.

## Same-session canaries

Use this flow to split traffic for a contract on one physical connection. Staging on the server, choosing a route on the client and releasing a server assembly are separate operations.

For assembly operations, import `SharpLink.Abstractions.Capabilities` and check `server is ISharpLinkAssemblyRegistry registry`. The built-in server provides this capability. A wrapper can expose ordinary RPC operations without granting access to its assembly registry.

With separate contract and service assemblies, 4.1 servers can register compatible revisions of the same dynamic contract side by side. Register the primary contract and service first. Call `registry.RegisterAssembly(candidateContracts)` before staging the candidate service. Its load context must resolve the exact candidate contract assembly. Registration alone leaves the active service unchanged. Duplicate fingerprints still conflict. A missing or incompatible method yields `MethodConflict` with the affected method ID. When retiring a revision, unregister its service before removing its contract assembly.

For a primary with a generated Schema, staging also requires a candidate Schema. Optional reference annotations can change without changing the native codec hash. The server checks the generated declarations of the original methods, including nested fields, collection elements and stream items. A candidate must accept every primary input and keep its results readable by the original client. If the fingerprints match, both directions must remain safe because an unqualified bind can reach the primary with the candidate document. In that case both generations must also agree on Schema availability.

Changing a result field from `string` to `string?` or its elements from `List<string>` to `List<string?>` fails staging with `MethodConflict` before any publication. Keep the original method and add a separate method returning the new shape. Migrate callers before removing the old method.

1. Bind the primary on the intended client connection. The handshake, a normal first call with implicit binding enabled, or explicit proxy preparation can establish the route. With multiple Ready connections, choose a current selector from `client.GetVersionConnections()` and pass it to the client operations below. Reacquire the selector and bindings after reconnecting.
2. On the server call `await server.StageCanaryAsync(primary, candidate)` with the registered dynamic assembly and the locally loaded candidate. Check `Succeeded`. The candidate must preserve every primary service. When a contract fingerprint differs, the candidate must retain the primary's method IDs and matching nonzero signature hashes. Compatible additions are allowed. Publication advertises the candidate and keeps existing routes live. By default, an ordinary bind with the primary fingerprint and no explicit version target still selects the primary. A client with a different fingerprint from both generations also starts on the primary when all its declared methods have matching nonzero signatures there. An exact candidate target, a distinct candidate fingerprint or declarations that only the candidate satisfies can select the candidate directly.
3. On the client call `await client.PrepareCanaryAsync(contractId, router, cancellationToken, connection)`. A `false` result can indicate that no newer generation is available or that binding was rejected. To request best-effort binding on catalog changes, call `client.WatchCanary(contractId, router, connection)`. Pass a null router to stop watching. A catalog notification cannot install assemblies or choose a local policy.
4. While both routes are open, `ISharpLinkGenerationRouter.UseCanary` runs concurrently for new requests. Keep it nonblocking. A custom policy can use method identity, request metadata and locally observed health. `SharpLinkWeightedGenerationRouter` defaults to 0 percent. Adjust `CanaryWeightPercent` from 0 through 100. `RollbackToPrimary()` sets it to zero and retains both bindings.
5. Call `PromoteCanaryAsync` to keep the candidate or `DiscardCanaryAsync` to keep the primary. Check the returned boolean. With a bound pair, either operation stops watching, switches new work to the retained route, waits for request heads already entering the send queue on the other route to finish enqueueing, then sends its release. Cancellation is checked before the switch. Once switched, release uses the session lifetime and its own deadline. Failure during drain or release disconnects the session.
6. After the affected clients have moved, await `registry.UnregisterAssemblyAsync` with a positive grace period for the unwanted generation. If the primary is withdrawn first, only a candidate already bound through local opt-in can take over on that pair. Check `ReferencesReleased`, `RemainingCalls` and `RemainingStreams` before attempting to unload the retired generation.

The send queue determines which route owns a call during promotion or discard. A client that has selected a retiring route but has yet to obtain permission to enqueue can use the surviving grant on the same session. It preserves the request ID and any encoded body, including compressed data. The switch does not invoke the router, codec or compressor again and works with retries disabled.

Once admitted to the send queue, the request keeps its original route. The client never replays it as part of the switch. A 4.1 server receiving the release closes that grant to new requests. When the peer still holds the other grant for the same canary pair and contract, requests already waiting for server admission may execute on the original generation. Promotion and discard can return before those requests finish. For a delivery check before retiring the assembly, await `client.QueryPeerVersionInventoryAsync(connection, ct)` on the same physical selector after the switch. A successful reply confirms that the server processed earlier request heads and the release. It can arrive while those calls are still queued.

On a 4.1 server, unregistering either member of a live canary pair closes its routes to new work immediately. The server waits for previously borrowed requests, including admission waiters, whether the release arrived before or after unregister started. The same grace period covers those requests and ongoing executions. When it expires, outstanding waiters lose admission and active executions receive cancellation. A caller cancelling its wait does not cancel retirement. Ordinary unregister, replacement and zero grace still close admission immediately. Requests remain subject to their original deadlines, cancellation and connection lifetime.

### Inventory capacity while watching

The bootstrap catalog and the version inventory have different sizes. With a 1,024-byte negotiated payload, the catalog can advertise 42 contracts, while a complete inventory fits 19 entries (80 bytes plus 48 per entry). The sender’s queue may impose a lower limit. A successful connection can therefore have too little room for automatic candidate discovery.

An inventory capacity refusal leaves existing routes usable. Background discovery waits for a new catalog generation on that connection or a new watch registration. An explicit `PrepareCanaryAsync` makes a fresh query and reports `ResourceExhausted` if the inventory still exceeds the limit. A temporary local conflict with an outstanding query or Bind is retried on the affected connection.

### Mixed generated and discovered views

A view validated on the original physical session can keep using its live primary while the watch checks a new fingerprint. If the next catalog arrives before an earlier candidate’s retirement notice, calls rolled back to the primary can still use it. Calls selecting the withdrawn candidate may fail until that notice arrives. A view sharing a static proxy’s binding follows the proxy’s routing policy. Creating another view from a stale document or reconnecting requires a fresh fingerprint check, even if a compatible generated proxy is already available.

A separately prepared schema view can cover methods absent from the generated proxy. When both point to the original service on the same physical session, preparing the generated pair also requests an independent candidate binding using the schema view’s own signature list. This costs one additional Bind during preparation. The discovered view stays on its own primary until promotion. Weight changes and local rollback add no control round trips.

Promotion checks both targets under the session binding gate. A view prepared later, or missed during a busy preparation, can require an exact Bind at that point. If a connection lacks enough method slots for the independent grant, promotion fails. The independent view can keep using its own primary even after the generated candidate is discarded. An independent view already bound to another target keeps its own authorization. If promotion occurs between receiving an independent grant and publishing the view, the view can follow only the successor of that specific grant.

When R1 is withdrawn and its verified R2 subset takes over automatically, a schema-only watch stays active. Preparing a fresh R2 document can expand the subset on that same target with one exact Bind. The new declaration must preserve all prior method IDs and signatures. The client retains the current watch policy at commit, including a change or cancellation made during that Bind. A successful upgrade invalidates the old document for future calls. If another candidate is already bound, finish that rollout before refreshing or use a separate connection.

Only an unpublished request on the original session may move to a verified successor. Its method must still be granted. The send path patches the request header before its first append and retains its encoded body, cancellation and deadline. If no authorized successor exists, publication fails. A frame already handed to the transport is never replayed by this mechanism.

### Assigning new bindings on the server

After a successful stage, the server can choose a starting generation for new compatible bindings. This covers handshake declarations and cold binding. The following policy assigns 5 percent of eligible **bindings** to R2. Request volumes can differ between bindings.

```csharp
var initialSplit = new SharpLinkWeightedGenerationRouter(5);
server.SetCanaryRouter(contractId, initialSplit);
// Change future unqualified binding decisions.
initialSplit.RollbackToPrimary();
server.SetCanaryRouter(contractId, null);
```

Import `SharpLink.Server` and `SharpLink.Abstractions.Versioning`. The server calls the policy outside the registry lock with method ID zero and null metadata. Keep callbacks nonblocking. Neither an exact target nor a declaration requiring a method exclusive to R2 is redirected. Removing either generation detaches the policy. Changing the policy leaves already issued route IDs intact. For immediate rollback on long-lived sessions, request metadata or per-request health sampling, use a client-side pair.

### Choosing a local policy

Import `SharpLink.Abstractions.Versioning` and `SharpLink.Client`. Make the decision on the caller before it encodes the request. The listener dispatches the exact route it granted. A request already launched keeps that route through stream completion.

| Rollout goal | Router |
| --- | --- |
| Send 5 out of every 100 selections to the candidate at a fixed weight | `new SharpLinkWeightedGenerationRouter(5)` |
| Include requests with exactly one `canary=true` entry | `new SharpLinkStickyGenerationRouter("canary", requiredValue: "true")` |
| Keep each tenant on one generation as traffic increases | `new SharpLinkStickyGenerationRouter("tenant", 5)` |
| Automatically roll back on candidate errors or slow responses | Wrap the selected router in `SharpLinkHealthGenerationRouter` and pass the wrapper directly to `PrepareCanaryAsync` or `WatchCanary` |

For example, prepare a proxy on a single connection, stage the candidate, then install the following policy for its contract.

```csharp
var tenants = new SharpLinkStickyGenerationRouter("tenant", 5);
var rollout = new SharpLinkHealthGenerationRouter(tenants,
    sampleSize: 100, failurePercent: 5, maxLatency: TimeSpan.FromMilliseconds(250));

if (!await client.PrepareCanaryAsync(contractId, rollout, cancellationToken))
    throw new InvalidOperationException("Candidate unavailable.");
```

The sticky router compares metadata keys and values ordinally. Missing, empty or duplicate values stay on the primary, even at 100 percent. Set trusted request metadata in `RpcProxyOptions.Metadata`. Always authorize the operation separately. FNV-1a over the UTF-16LE bytes of the value assigns a stable bucket from 0 to 99 across processes. Raising `tenants.CanaryWeightPercent` from 5 to 50 retains every previously selected tenant. The fraction of requests depends on traffic per tenant.

The health router closes each window after 100 eligible candidate attempts in this example. Five failures or slow successes in that window set `rollout.IsRolledBack`. Each retry counts as a separate physical attempt. Timing runs from successful request enqueue through local completion, including response decoding and the full lifetime of a response stream. Omit `maxLatency` for long-lived streams. Remote errors, response decoding failures and expired deadlines count as failures. One-way traffic, local cancellation, abandoned readers, invalid local input, transport failures and attempts that never entered the send queue contribute no samples. No failed request is replayed by the router.

Reuse a wrapper across bindings only to share their health decisions. Call `rollout.RollbackToPrimary()` for an immediate manual stop. After investigating, call `rollout.Reset()` to resume at the inner policy's current weight with a fresh window. Late completions from earlier windows cannot affect it. Neither action exchanges control frames. Explicit promotion or withdrawal of the primary ends the split, including when the health policy has rolled back. Keep the primary available until you are ready to commit.

## Ordinary replacement and retirement

| Lifecycle fact | Dynamic assembly/module replacement | Multi-cluster `ReplaceClusterAsync` | Resolver endpoint generation replacement | Connection retirement / GoAway |
| --- | --- | --- | --- | --- |
| Candidate owner | The replacing client/server call owns the new manifest, generated-codec registration, and `SharpLinkDynamicModule` until publication. | The mutation owns `SharpLinkPreparedCluster` / replacement child until the slot snapshot is published. | The dynamic-cluster topology mutation owns newly created `DynamicEndpointState` objects and transport factories until the resolver snapshot is committed. | GoAway itself has no replacement candidate. Pool expansion/reconnect owns any newly dialed `ClientConnection` until it is admitted to the endpoint's ready set. |
| Validation boundary | Manifest compatibility, dependency/conflict checks, and the exact registry generation are revalidated under the client or server registry lock immediately before publication. | Exact old slot identity, route compatibility, steady budget, and bounded transition budget are revalidated under `_gate` immediately before the snapshot write. | Snapshot version/endpoint identity, transport-factory ownership, and generation-preserving vs generation-replacing changes are validated under the dynamic-cluster gate before `CommitCurrent`. | The connection/session must still be current and Ready. `MarkDraining` is a Ready -> Draining CAS; protocol/frame validation occurs before a received GoAway is acted on. |
| Publication / commit point | New codecs plus proxy/service registry state are published under the registry lock. The registry generation advances. From this point the replacement is committed. | `Volatile.Write(ref _snapshot, new MultiClusterSnapshot(...))` under `_gate` is the externally visible commit; dynamic registrations and transition budget are changed in the same serialized mutation. | `CommitCurrent` changes the current endpoint-generation map under the topology writer gate; ready/selection snapshots are then published atomically to readers. | `ClientConnection.MarkDraining` publishes Draining and calls `Session.MarkDraining`; endpoint/pool readiness publication removes the connection from new selection. |
| New-work visibility rule | Proxy/service lookup sees the newly published registry snapshot. The retired module is no longer the owner of newly routed work. | Routing reads the immutable published `MultiClusterSnapshot`; new calls select the replacement slot. | Selection reads the volatile endpoint selection snapshot. Address/Authority change creates a new generation; attributes-only change preserves the existing generation/connections. | `CanAcceptCalls` becomes false in Draining and selection no longer offers the connection. New calls choose another Ready connection/endpoint when available. |
| Old-work ownership rule | `SharpLinkDynamicModuleLease` and its striped call/stream counters explicitly retain the old module and its generated runtime resources. | The retired child client remains owned by the coordinator while its explicit active-call/active-stream counts are non-zero; transition connection budget remains charged until cleanup finishes. | Retired `DynamicEndpointState` keeps its old physical connections; each connection's pending calls/streams explicitly own the session until they complete or are forced. | `OutboundPendingTable` (pending calls and input producers), stream state and auxiliary active-call accounting keep the physical connection alive for already admitted work. |
| Retirement trigger | Publication calls `TryBeginDraining` on the old module; unregister uses the same transition. | Immediately after snapshot publication the old slot is wrapped in framework-tracked retirement cleanup. | Endpoint removal or same-ID Address/Authority change marks the old endpoint generation retiring and removes it from current selection. | Received GoAway, endpoint-generation retirement, pool resize, stop, or dispose calls `MarkDraining`/retirement logic. |
| Drain condition | `SharpLinkDynamicModule.WaitForDrainAsync` completes when the final relevant module lease is released. | Active call and stream counts reach zero, or the graceful drain budget expires; the child is then stopped. | Retired endpoint connections have no remaining admitted calls/streams and their reconnect/expansion ownership is detached. | `ActiveCallCount` reaches zero for graceful retirement; pending stream/call ownership is therefore empty. |
| Forced-drain behavior | On graceful timeout the module's forced-cancellation token is cancelled. If leases remain, the result reports `ReferencesReleased = false` plus remaining counts and deferred cleanup waits for final release. | Graceful timeout ends the active-call wait and `StopAsync` forces the retired child toward termination. A bounded caller wait may report cleanup still pending while framework cleanup continues. | Stop/dispose closes retiring generations; retiring-connection budget enforcement may select excess retirees for immediate termination rather than accepting unbounded old generations. | Stop/dispose or retiring-budget enforcement fails/terminates the connection and pending work using the existing stable connection-closed semantics. |
| Caller-cancellation semantics | For ordinary `ISharpLinkAssemblyRegistry.ReplaceAssemblyAsync` and `UnregisterAssemblyAsync`, the token cancels only the caller's wait. Publication, draining and cleanup can continue. | Before publication, the candidate is stopped during rollback. After publication, caller cancellation only stops `SharpLinkRetirementHandle` observation; the old child remains retired and tracked. | Resolver updates are framework-owned rather than per-update caller-owned. Client shutdown is the lifetime boundary; a resolver failure/cancellation cannot roll back an already accepted snapshot. | GoAway is a framework/protocol event, not a caller-owned mutation. Cancellation of an individual call affects that call, not the connection's committed Draining state. |
| Cleanup owner | Client/server framework-task supervision owns the unregister/replacement drain and any timed-out deferred release. | Multi-cluster framework-task supervision owns retired-slot cleanup and holds transition budget until its `finally` completes. | `DynamicClusterRuntimeLifecycle` owns retirement/connect/resolver workers and factory/connection disposal. | Endpoint/cluster runtime owns retiring-connection cleanup; the connection owns pending-call/stream failure and session disposal. |
| Cleanup-failure semantics | The shared unregister operation faults and framework supervision observes it. Published registry state is not rolled back; release still marks the module Released in cleanup `finally` paths. | A waiting caller can observe cleanup failure and framework supervision also observes the task. `_transitionConnectionBudget` is released in `finally`; the new snapshot is never reverted. | Cleanup failures are supervised/logged or aggregated during stop. They do not reinsert the retired endpoint generation or replace the accepted topology with a stale one. | Cleanup/failure closes the connection and reports through existing supervision/logging; it cannot transition Draining back to Ready. |

## Draining a bidirectional session

[Protocol v3](protocol-v3.md) allows [Peer RPC](peer-rpc.md) in both directions on one connection. On the listener, `peer.InitiateGoAwayAsync()` stops new admissions, waits for reverse work and the send queue, then sends GoAway. Forward work may still be finishing when it returns. During graceful server shutdown both directions share the drain budget. Disposing the session disconnects the physical connection.

## Why endpoint and connection state remain separate

Static and dynamic endpoints share `EndpointTopologyEngine<TEndpoint>` for admission and selection. Endpoint generation and physical connection retirement participate in selection and call-admission hot paths. They already have explicit generation identity, Ready/Draining state, pending-call ownership, and active-call accounting, and there is no post-publication user waiter to detach from cleanup. Wrapping those objects in a generic lease/state framework would add indirection without removing state. Their implementation therefore remains subsystem-specific while following the same commit/retire/drain contract.

Dynamic modules count leases across stripes. `ReferencesReleased` describes framework ownership. Applications must also release their own assembly, type, proxy and service references before a collectible `AssemblyLoadContext` can be reclaimed.

Multi-cluster retirement is similarly tied to explicit child active-call/active-stream ownership. Its provider-driven polling observes that condition; the graceful timeout controls forced drain, not lifetime by itself. The old child remains framework-owned until cleanup actually completes.

## Validation map

The following tests exercise the lifecycle boundaries.

- `GenerationRetirementTests` proves caller cancellation and bounded waiting do not cancel framework-owned cleanup.
- `DynamicModuleTests` and `DynamicRollbackTests` cover post-retire lease rejection, exact drain boundaries, forced cancellation, deferred release, and client/server cleanup behavior.
- `SharpLinkMultiClusterClientTests` covers replacement rollback, post-publish caller cancellation, coordinator-owned retired cleanup, cleanup failure, and replacement/stop races.
- `DynamicEndpointIntegrationTests` covers resolver snapshot/generation replacement, endpoint removal, and in-flight work during topology changes.
- `StaticEndpointIntegrationTests` covers GoAway removing a draining connection from new selection while existing work drains.
- `RuntimeAssemblyIntegrationTests` covers collectible dynamic assembly generations and final ALC release.
- [RuntimeAssemblyIntegrationTests.Canary](../test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.Canary.cs) covers additive binding, signature drift, traffic selection, promotion, discard and unloading the drained generation.
- [CanaryPolicyTests](../test/SharpLink.UnitTests/Runtime/CanaryPolicyTests.cs) covers stable metadata cohorts, cancellation, concurrent window boundaries and resets.
- [CanaryPolicies](../test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.CanaryPolicies.cs) covers automatic rollback on a real candidate error and a slow call, along with collection after discard.
- [CanaryFingerprint](../test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.CanaryFingerprint.cs) checks first binding by an older generated client during a rollout.
- [ProtocolV3HandshakeBindingTests](../test/SharpLink.IntegrationTests/ProtocolV3HandshakeBindingTests.cs) exercises handshake bindings.
- [PeerRpcIntegrationTests](../test/SharpLink.IntegrationTests/PeerRpcIntegrationTests.cs) and [DynamicEndpointIntegrationTests.PeerRetirement](../test/SharpLink.IntegrationTests/DynamicEndpointIntegrationTests.PeerRetirement.cs) cover bidirectional sessions and retirement.

Because the shared retirement handle is used only on lifecycle/control paths, it adds no request-path lock, allocation, lookup, or selection branch.
