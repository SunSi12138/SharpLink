# Frozen C04 c1 long-window follow-up

Previous run [46471955839](https://github.com/SunSi12138/SharpLink/actions/runs/46471955839) remains part of the evidence. Its A/A qualified at c1 and c8; c8 passed all A/B metrics. At c1 throughput and allocation met the gate but P99 did not: 5/7 passed, +0.399% paired median, and two failing pairs (+5.144% and +53.317%). The former timed windows were roughly 4–6 seconds. Do not replace, discard, or pool the short-window pairs with this separate mechanistic follow-up.

Exact pristine A: commit `008489317b8e1744440845c32dc329176043d140`, tree `5de476220a23f7a9261956c94f536eca640a3785`.
Exact pristine B: commit `725e5323ce65b487f3b6b9a619e50c012183c752`, tree `ed29517d97bded3ce4227d47ecae4896208304ce`.

## Fixed study and gates

- One worker on one prepared client connection, generated unary no-payload asynchronous acknowledgement, loopback TCP, no timed method cancellation/deadline. Independent fresh process per arm. Same .NET SDK and runtime, benchmark source, environment, physical or virtual runner and settings within a paired study. Both arms do detached functional preflight: held success/failure, active cancellation token, deadline, healthy follow-up.
- Exactly 20 seconds of warmup, then at least 30 seconds of timed work (finish the last started request). Latency immediately before generated call to completion; nearest-rank P99, exact per-call samples. Fixed preallocated and pre-touched samples. Each raw point retains stage, pair, order, arm, warm count/time, completed count/time, pending count, throughput, P50/P99, allocation, CPU and GC counters. At least 99% pending before await and both windows must contain at least 1,000 completions.
- Managed bytes/op and user+kernel process CPU time/op cover the in-process client, server and background work; CPU/op excludes idle on other processes, sorting samples and warmup. This is CPU **cost** independent of traffic rate; it is not per-side attribution or a host-load signal. CPU is not an alternative to passing P99.
- Once, after build and functional checks but before the first timed arm, sample Windows guest total busy CPU for ten one-second intervals. Mean must be at most 10%, each sample at most 25%. Do not retry entry or drop windows. Entry data cannot see host scheduling or prove subsequent guest idleness.
- Five A/A pairs, alternate which label runs first. Require median absolute paired delta and at least 4/5 individual deltas within 3%/7% ops/s, 8%/18% P99, 4/8 B/op, and 3%/7% CPU/op. A failure stops before A/B and is inconclusive, not a regression.
- Only if A/A qualifies: seven A/B pairs, alternate first arm, keep them all. Require at least 6/7 pairs **independently for each metric** at no worse than −3% throughput, +5% P99, −15 B/op allocation change (at least 15 bytes saved), and +3% CPU/op. The first three gates are unchanged from the short-window protocol. No favorable-window selection or threshold change.

## Scope

An idle, dedicated Windows bare-metal host is preferred. The fallback job uses one GitHub-hosted Windows Server 2025 guest, not a bare-metal qualification. A guest idle check cannot detect external VM contention, power or frequency changes, or future pauses. Even a passing follow-up bounds this single generated TCP shape and protocol only; it does not invalidate the old c1 tail excursion or establish SHM/production behavior. One predeclared attempt, no selective retries. If controls fail, report the failure and use a genuinely quiet dedicated host rather than relaxing the gates. If long-window P99 fails, keep #1020 unqualified and diagnose, rather than rerunning unchanged.
