# D03 controlled generated-decoder A/A and A/B

Separate experiment only, not a SharpLink source/workflow change. No results have been collected. The source pair and decision criteria are frozen in plan.json. The exact source candidate is the independent D03-only commit, not M01. Use GitHub Actions for reportable performance evidence after M01, with single-worker sequential execution and no concurrent jobs on the benchmark machine; coordinate a quiet window before any measurement. On the local machine, prefer preparation and correctness checks only.

## Same fixture and binary identities

Prepare from a Git object store containing both exact commits. For each arm, the runner saves a git archive of the selected commit and builds one Release executable using identical fixture .cs/.csproj content and .NET SDK 10.0.115/runtime 10.0.15. No repository SDK selection, package, policy, source or workflow changes. Both arms independently serialize identical objects, must emit byte-for-byte identical payload files, and must correctly decode the same shared fixture files. The benchmark uses the generated managed collection codec, not a builtin primitive codec. Baseline A/A reuses exactly the same baseline binary in both positions. Manifest locks build inputs, fixture bytes, involved binary digests, SDK and runtime. The executable uses a dedicated deterministic synchronous worker, Workstation non-concurrent GC, and no JIT tiering; these are explicitly only an isolated decoder profile, never a complete RPC allocation result.

Cells: canonical Empty, eight managed class/string items on a contiguous sequence, 128 managed class/string items on a preconstructed segmented sequence. Payload and sequence are made before every measurement. Compare serializer outputs and all item values outside the measurement first; use checksum inside loop so results are consumed. Each sample is one fresh process on one selected CPU, warmed before timing; time and allocation are measured in distinct loops. Record raw elapsed ticks/frequency, complete decode counts, input SHA, GC counts, exact managed bytes on the caller thread and exact process-wide bytes separately. No arbitrary subtraction creates a zero claim.

## Evidence decisions, frozen before measurement

- Do not widen the practical timing bound. This is a decode-specific no-regression criterion, not the existing allocation gate or an end-to-end claim. Adopt the nearby SharpLink practical +2% nonregression standard as elapsed ns/decode. Pair 12 repeated samples with balanced order (A/B then B/A), a prespecified deterministic bootstrap, one-sided 95% upper bound ≤ +2% independently for every cell. Each timed window must last ≥100 ms; otherwise evidence is inconclusive.
- Require same-binary A/A intervals to lie inside ±2% independently for all cells, and exact thread allocation repeatability with identical workload. If A/A fails, stop. Do not tune thresholds after seeing the candidate. Fix the environment or redesign a new dated protocol first; preserve failed raw data.
- Exact thread counter must detect a deliberately injected allocation in every cell. Empty must not allocate more. For each nonempty pair, measured savings must equal the separately measured cost of one deliberately retained fresh equivalent reference array for this runtime/layout. Compare process counters too and inspect unexplained divergence; never call the DTO/string path zero.
- This isolated optimization may justify later full-RPC follow-up, not a substitute for normal CI, supported runtime matrix, existing regression gate, stable RPC semantics, or D01 ownership work.

## Commands

Set DOTNET to a verified absolute .NET SDK 10.0.115 launcher path. Set REPO to the Git checkout containing both locked commits, and WORK to an unused path. The target CPU must be allowed by the runner (see taskset -pc $$).

    python3 run.py prepare --dotnet "$DOTNET" --repo "$REPO" --work "$WORK"
    # Stop here for fixture/wire correctness only. The stages below collect data.
    python3 run.py aa --dotnet "$DOTNET" --work "$WORK" --cpu "$CPU"
    python3 run.py ab --dotnet "$DOTNET" --work "$WORK" --cpu "$CPU"

Measurement outside Actions is rejected unless a separate authorized quiet-window run enables D03_MEASUREMENT_APPROVED=1. Save manifest.json, arm build.log files, and both raw.jsonl/summary.json outputs with runner identification. A nonzero exit or missing summary is not PASS. The analysis does not delete or overwrite previous work.

## Temporary GitHub verification on the existing D03 PR ref

The companion workflow fires only on a push to codex/1001-d03-immutablearray changing this harness or workflow. It never runs on a PR event, tag, dev or main. The validation commit must be directly atop the exact product-only candidate, and the candidate directly atop locked dev. The plan is unchanged except the locked commit IDs. A/A, then A/B only if eligible, run before the ordinary full integration suite on a detached checkout of the exact product-only candidate. The integration step still runs after an inconclusive timing screen; it does not change the timing outcome. Preserve the separate failed local A/A and raw evidence.

Download and retain evidence before cleanup. Do not merge the verification tree. Restore the exact reviewed product tree with a normal forward commit on the existing PR ref (never force), verify the workflow/harness are absent, and rerun product-only PR checks.
