# Temporary #1001 F02 verification, not product content

Push-only scoped workflow on the F02 PR ref. The temporary commit must directly follow the exact remote product commit, which must directly follow locked dev. The paired default-JIT plan, sample counts, timings/gates, and fixture source match the prior local micro experiment. Only source identity may be updated to match the exact review commits. Audited Release build, same SHA-checked 10.0.115 SDK / 10.0.15 runtime, no product or runtime default changes.

One runner first runs 12 counterbalanced pairs in same-binary A/A for elapsed and Linux x64 calling-thread CPU for disabled and both-active status metrics. Each sampled window must exceed 100 ms; both one-sided 95% A/A bounds must stay within ±2%. Failed A/A stops all candidate timing and is inconclusive. If A/A qualifies, candidate upper limits must be no more than +2%. Keep raw data regardless. Independently rerun the allocation-only attribution after timing, even if timing is inconclusive, on the identical per-arm Abstractions binaries. No exporter/RPC/process-CPU/global throughput claims.

Save evidence and restore the exact reviewed product-only tree using a normal forward commit; never merge this temporary content or force-push. Keep the failed local A/A as independent evidence. Normal PR checks run separately; this workflow does not replace them.
