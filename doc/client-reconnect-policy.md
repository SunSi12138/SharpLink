# Client reconnect policy

SharpLink reconnect timing is owned by the existing Client topology lifecycle rather than by logical-RPC retry. Issue #592 makes those rules explicit without introducing a second reconnect coordinator.

## Current-state / compatibility matrix

| Topology | Reconnect owner | Initial delay | Backoff | Max base delay (before jitter) | Jitter | Stable reset | Time / wake owner |
| --- | --- | ---: | --- | ---: | --- | --- | --- |
| fixed transport / one static endpoint | `SharpLinkClient.ReconnectLoopAsync` | 100 ms | x2 | 5 s | 0.8x..1.2x | after 30 s continuously Ready | Client `TimeProvider` + `SharpLinkTimer`; existing reconnect signal owns the loop and policy generation wakes only an armed delay |
| multi-endpoint static cluster | `StaticClusterRuntime`, at most one `ReconnectTask` for an admitted endpoint | 100 ms | x2 | 5 s | 1.0x..1.25x | immediate after a successful reconnect | Client `TimeProvider` + `SharpLinkTimer`; existing per-endpoint task owns scheduling and the policy generation wakes only its armed delay |
| dynamic resolver cluster | `DynamicClusterReconnectCoordinator`, scoped to the current endpoint generation | 100 ms | x2 | 5 s | 1.0x..1.25x | immediate after a successful reconnect | Client `TimeProvider` + `SharpLinkTimer`; current endpoint-generation task owns scheduling and the policy generation wakes only its armed delay |

At the default 5 s base cap, the nominal armed delay after jitter is 4–6 s for a fixed endpoint and 5–6.25 s for static or dynamic clusters. `MaxBackoff` caps the base delay; it does not cap the jittered delay again. These are calculated intervals, not measured timing or a promise for when a connection becomes Ready. See [基础延迟截断](https://github.com/SunSi12138/SharpLink/blob/8d6f4c7746db337c931378b8f25c4a0fa2c0b004/src/SharpLink.Client/SharpLinkClient.RuntimeReconnectPolicy.cs#L59) and [实际抖动计算](https://github.com/SunSi12138/SharpLink/blob/8d6f4c7746db337c931378b8f25c4a0fa2c0b004/src/SharpLink.Client/SharpLinkClient.RuntimeReconnectPolicy.cs#L32).

Resolver observation/retry is a separate resolver lifecycle. Reconnect policy does not change resolver watch scheduling.

## Policy model

`SharpLinkReconnectPolicy` is one immutable replacement unit containing:

- `InitialDelay`
- `MaxBackoff`
- `BackoffMultiplier`
- `JitterMinimumFactor` / `JitterMaximumFactor`
- `StableResetWindow`

`SharpClientBuilder.UseReconnectPolicy(...)` configures the initial complete policy. `ISharpLinkClient.GetReconnectPolicy()` returns the published policy. Use `TryUpdateReconnectPolicy(...)` and check `Succeeded` / `FailureCode` to update the running Client.

If no explicit policy is supplied, the matrix above is materialized so existing topology behavior remains compatible. Once an explicit policy is supplied, the same field semantics apply to every built-in reconnect topology.

For MultiCluster, configure reconnect on each child builder in `AddCluster(..., child => child.UseReconnectPolicy(...))`. The coordinator routes proxies and aggregates readiness; it does not publish one reconnect policy to all children. Each child owns its own topology and reconnect timing. See [子 Client 的配置入口](https://github.com/SunSi12138/SharpLink/blob/8d6f4c7746db337c931378b8f25c4a0fa2c0b004/src/SharpLink.Client/SharpLinkMultiClusterClientBuilder.cs#L81) and [MultiCluster 路由合同](https://github.com/SunSi12138/SharpLink/blob/8d6f4c7746db337c931378b8f25c4a0fa2c0b004/src/SharpLink.Abstractions/ISharpLinkMultiClusterClient.cs#L7).

## Runtime reconciliation semantics

Policy and reconnect state remain separate. Live state consists of the topology-owned failure/backoff position, Ready timestamp/history, currently armed wait, and the existing reconnect task/loop. Publishing a new policy does **not** zero or recreate any of those state owners.

An update publishes one complete generation and signals the previous generation. If a reconnect delay is armed, only that delay is cancelled. Its existing coordinator loops, captures the newest complete generation, reconciles the stored backoff position to the new bounds, and arms one replacement wait. No second timer loop or eager connection attempt is created.

The stored backoff position is reconciled as follows:

- a positive existing position is retained when it is inside the new `[InitialDelay, MaxBackoff]` range;
- decreasing `InitialDelay` therefore does not move an active failure streak backwards;
- increasing `InitialDelay` clamps an older smaller position to the new lower bound instead of treating the update as a fresh failure sequence;
- decreasing `MaxBackoff` clamps an older larger position to the new cap;
- increasing `MaxBackoff` leaves the existing position unchanged and lets later failures continue from it;
- a reconnect failure advances from the active position using the latest `BackoffMultiplier` and `MaxBackoff`;
- the latest jitter bounds are applied each time a wait is newly armed.

A transport `ConnectAsync` that already crossed the dial boundary is not cancelled or restarted by policy publication. If one or more policy generations are published while that attempt is in flight, the attempt is still the sole owner. When it completes, its success/failure transition is reconciled against the newest policy generation; any subsequent wait captures that latest policy.

`StableResetWindow` never manufactures stability. Existing Ready timestamps are preserved across updates and are evaluated against the policy effective when a later disconnect decides whether the backoff sequence is stable enough to reset. A zero window retains the legacy immediate-reset behavior for static/dynamic clusters.

Logical RPC retry remains independent and continues to use its own retry policy/state. Ordinary RPC invocation does not read reconnect policy, so publication remains a lifecycle/control-plane operation.

## Local startup vs. topology-owned reconnect

The wait reconciliation above is for topology-owned reconnect workers, not the initial-connect supervisor started by `StartAsync()`. Local startup returns without requiring a Ready connection. The first dial has no reconnect delay. After a failed dial, if a policy publication wakes the initial-connect supervisor's armed wait, that existing supervisor retries immediately. Only if that next attempt also fails does it arm a wait from the new `InitialDelay`. This preserves the released 2.0.3 behavior. The policy update does not create a second supervisor. Cancelling `WaitForReadyAsync()` cancels only the caller's wait.

In a dynamic topology, removing or replacing an endpoint invalidates the old generation, even when the new endpoint uses the same ID. An old wait that wakes after retirement does not start another dial. A dial already admitted before retirement cannot publish a late connection into the new generation. If the old owner was only waiting on a timer, the old factory can be released before that wait exits. The old timer and task can remain pending until the scheduled reconnect delay expires, a policy update wakes the wait, or the client shuts down. That is not a new dial or a transfer of ownership. `StopAsync()` cancels and drains these waits; it does not wait for their scheduled deadlines.
