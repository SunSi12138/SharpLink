# T01 receiver-tail validation recipe (staged, not run)

Compare exact dev 2bc6e9f76e4990b7bafbee9196f69deb79bfe409 (tree 4778934708fb32429087652b299a1c205bf9a055) to clean T01 f10219239fce325e8d1de145776c51d4d8d6ec20 (tree 14d677190325c53705a4fb21091fcb6820e64e52). Copy byte-identical test/SharpLink.T01OneWayPilot from this evidence overlay into clean detached worktrees of both products, hash the copied files and build Release on the same authorized Linux x64 .NET SDK 10.0.115 / runtime 10.0.15 runner. Verify each loaded Runtime DLL embeds the actual product SHA. Freeze the same two allowed logical CPUs and workstation GC and keep the runner, job, artifacts and CPU affinity the same across all fresh processes. No sub-job fan-out, runner redraws, moving commits, or concurrent benchmark load.

## What this adds

At 8,000 planned offers/s, original 20 ms cadence, 15 s warm and 30 s steady, each planned slot gets an immutable ID, even if missed. All slots in a batch are intended at the same tick opening (not pretend uniform spacing). The sender stamps actual submission and existing local completion; a preallocated separate receiver ledger stamps first generated handler entry and release of its validated data to the harness. Each stamp comes from the same monotonic Stopwatch clock within one process. Read matching doesn't assume local completion precedes receiver delivery. Debug receipt rejects wrong/missing joins, duplicates, reordering, wrong payload or wrong physical session; hard checks are inherited and verified independently from raw data.

Report separately: intended-to-delivery and actual-submit-to-delivery P99 over matched deliveries, actual-submit-to-handler-entry P99, submit slip, and **old caller local-completion P99**. No RTT or server-handler-exit claims. Full offered-population P99 is null when **any** offer failed to produce a complete join; misses do not improve it. The receipt logs CPU/delivered, tail CPU, actual offered/attempted/received counts, per-tick backlog and release-visible physical drains. No per-send read/pump observer. The binary ledger pack records six little-endian signed 64-bit columns per measured offer (ID, intent, submit, local completion, service entry, delivery); header is int32 0x54303152, int32 schema 1, int64 frequency, int32 count. Zero timestamps mark absent observations. Scoring/compression and calibration happen only outside the paced window/CPU endpoints.

## Hosted entry point and fixed bounds

Use `.github/workflows/t01-oneway-receiver-tail.yml` only on the dedicated validation branch. The pinned same-runner workflow builds both exact products, checks the identical fixture hashes, runs only the dev assay first, and uses `eng/t01-receiver-tail-matrix.py` to start all timed fresh processes serially. The full matrix is 27 processes (20 min 15 s of paced work); each process has a 95 s deadline, the matrix step 42 min, and the job 55 min. Always upload receipts, stderr, UTC boundaries, raw gzip and matrix status, including on hard stop or numeric qualification failure. One pack is at most about 11.52 MB before gzip; all 27 packs total about 311 MB before gzip, plus JSON. The artifact is not recompressed by the uploader. A hard stop never starts another arm; after a completed numeric-unqualified matrix the workflow exits nonzero without discarding exploratory results. A passing workflow still gives descriptive timing only.


1. In each exact prepared checkout, build the copied project with dotnet build test/SharpLink.T01OneWayPilot/SharpLink.T01OneWayPilot.csproj -c Release. Preserve product metadata, fixture checksums, binary checksums, dotnet --info, host image, lscpu and chosen affinity. No socket emulation is acceptable. Run --receiver-tail-self-test and python3 eng/t01-receiver-tail-oracle.py --self-test. These synthetic tests are deterministic checks, never evidence of real transport sensitivity.
2. Define one fresh-process launcher (run serially in one job; run to completion before starting the next target). Put output outside the exact product worktree. For each role/tag/mode, use:

   ```bash
   timeout 95s taskset -c "$cpus" dotnet "$role_dll" "$mode" 8000 "$out/$tag.bin.gz" \
     > "$out/$tag.json" 2> "$out/$tag.stderr"
   python3 eng/t01-receiver-tail-oracle.py --raw "$out/$tag.bin.gz" \
     --receipt "$out/$tag.json" --sha "$role_sha" > "$out/$tag.raw-verified.json"
   ```

   Log UTC start/end/exit for every attempt; preserve stdout, stderr, boundaries and binary ledger on failure. Hard eligibility includes 97–101% of planned/accepted/received at stop in both warm and steady intervals, zero failed operations, max backlog ≤320, exact delivery accounting and physically idle/empty ownership counters on the same Session. Any wrong identity, timeout, malformed raw artifact, or failed hard condition stops the experimental comparison: preserve everything, no retries.
3. **Assay sensitivity first:** fresh dev/trial, dev/positive-control, dev/trial (A, H, A). Positive-control temporarily holds the fixture delivery boundary with Thread.Sleep(2) for stable IDs divisible by 25; this is a deliberately artificial known delay after handler entry, not a claim about native wire/RTT latency. Require all three hard-valid; real positive receipt must observe holds for at least 3% of planned offers, its minimum actual selected hold ≥1 ms, and its actual-submit-to-delivery P99 at least 0.50 ms above the larger surrounding dev P99. If that still fails or prevents cadence/drain, call the assay inconclusive and stop before the candidate. Do not switch to a more favorable tail, a bigger injection, another workload or a different host after seeing outcomes. At 8,000/s this positive injection nominally occupies 12.8 ms of each 20 ms batch on average (6–7 holds, up to 14 ms nominal in a batch); an overloaded runner can therefore fail the hard gate. It only tests detection of a large artificial hold, not sensitivity to 2–5% product regressions. Raw local-completion may move from downstream pressure; preserve it, do not attribute it to the receiver.
4. Calibration before/after each run reports six counterbalanced equal-store loop pairs with four Stopwatch reads versus integer stores. Preserve the raw deltas as timestamp-read/fixture overhead diagnostics, and report the spread; this is not measured full transport instrumentation cost. Do not subtract those estimates from individual latency samples or use them as product equivalence. If the observed separation is not at least both 0.50 ms and 10× the largest absolute median per-iteration estimate across the sandwich, stop as inconclusive.
5. After the sandwich qualifies, fix these four blocks on the same runner/job. A=dev/trial, B=candidate/trial, parentheses are ordering blocks, not parallel launches:

   ```text
   (A A) (A B B A)
   (A A) (B A A B)
   (A A) (A B B A)
   (A A) (B A A B)
   ```

   The separate A/A in each block checks drift near the actual comparison. Symmetric relative A/A gap: max 3% process CPU per fully delivered call and 5% for each of caller P99 and matched actual-submit-to-delivery P99. If only a numeric A/A drifts, continue the already-declared remaining arms only while hard checks hold, as exploratory **UNQUALIFIED; NO MERGE**. Hard failure stops immediately. Report all ordered rows, early stops, missed offers, conditional receive-tail and full-population availability. Opposite-order blocks address drift, but do not infer equivalence or authorize merge from descriptive differences alone.

This is a receiver-boundary experiment added to the earlier ordinary allocation/caller-only experiments, not a rerun of their existing metric. No production changes and no timing decision.
