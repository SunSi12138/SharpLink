# D03 V3 diagnostics only: exact code, one pinned thread, bounded cohorts

This revision contains no candidate timing path. The C# host and Python CLI accept only check, aa, and sensitivity. No result establishes a physical-core reservation or grants permission for A/B, even if these diagnostics pass. A separate reviewed choice on a suitable host is required before any future A/B. V2 exploratory numbers and failed A/A are not repurposed as qualification.

## Functional provenance

The functional-only checkout/bootstrap app accepts only encode and decode correctness commands. It builds both exact source commits in audited Release, checks clean candidate product tree and the only source delta, keeps generated wire fixtures and build receipts, and verifies byte-identical common libraries. The subsequent V3 decoders are compiled from identical fixture sources using the separately pinned actual old/new generator DLLs. The build checks the emitted generated source inventory and requires exactly the reviewed canonical-empty + exclusive-array ownership change. No normalization, hand-written substitute, or hidden difference is accepted; save the actual diff and file hashes.

Two private ALCs share exact common Runtime/Abstractions/SDK and refer only to the real manifest from their own owner assembly. Typed DTOs stay there; scalar BCL delegate tuples cross the boundary. A no-timing handshake loads actual base and candidate, verifies generated codec name/owner, distinct module version IDs, independent re-encoded bytes and decoded values, and emits exactly identity/end with no timed rows. Numerical phases load baseline twice, including injection. The emitted Host runtimeconfig must explicitly specify .NET 10.0.15, Disable roll-forward, Workstation/nonconcurrent GC and no tiering; runtime overrides are stripped. These are fixture-only controls.

## Diagnostics and preserved evidence

A/A has four distinct load/warm cohorts, eight aggregate pairs/job per cell (32 per cell), with both arms warmed for four seconds in counterbalanced order. Within each pair, ~20 ms ABBA/BAAB slices interleave until each arm contributes 1.5–3 s. Keep all slices and bootstrap entire cohorts; report wall and calling-thread CPU paired mean/median with the original 2% wall limits. Run an independent baseline Empty +2% injection after a *valid* A/A even if A/A was imprecise, to diagnose distinguishability. Keep raw evidence and mark a statistically imprecise or overlapping signal as diagnostic only. Hard invalidity stops; preserve what was written. Build/cohort timeouts are bounded; bounded diagnostics are not silently retried.

Boot ID, kernel, CPU model, Python affinity and actual worker pin, cgroup membership/visible limits, governor if visible, and observed clock resolution/TSC settings are recorded across phases. Record beginning/end CPU and cgroup counters, not criteria for excluding outliers. Unavailable fields remain unknown; no hardware isolation is inferred. Same-process heaps, caches, branch prediction and scheduler/hypervisor effects remain real. Work on a separately authorized host or after the current owner explicitly releases this one.

If running locally after authorization, use a fresh work path. The diagnostic opt-in neither reserves nor proves host isolation:

    python3 functional/prepare.py --repo /path/to/exact/git --work /new/exact --dotnet /verified/sdk/dotnet
    bash prepare.sh /verified/sdk/dotnet /new/exact /new/alc/evidence
    D03_V3_DIAGNOSTICS_AUTHORIZED=1 python3 qualify.py check --dotnet /verified/sdk/dotnet --work /new/alc/evidence --cpu 6
    D03_V3_DIAGNOSTICS_AUTHORIZED=1 python3 qualify.py aa --dotnet /verified/sdk/dotnet --work /new/alc/evidence --cpu 6
    D03_V3_DIAGNOSTICS_AUTHORIZED=1 python3 qualify.py sensitivity --dotnet /verified/sdk/dotnet --work /new/alc/evidence --cpu 6

The branch-only validation workflow uses one temporary GitHub runner and preserves build/provenance reports, emitted generated diff, runtimeconfig, logs/host counters and all raw. It is not a replacement for normal product CI. After evidence is saved, restore the exact product-only tree in a forward commit; do not merge temporary files.
