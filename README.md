# SharpLink #1254 · Cloud handoff

The product source is already on [draft PR #1254](https://github.com/SunSi12138/SharpLink/pull/1254).
Check out product branch **codex/global-generic-unary-interceptors**. At handoff its head is
**13a3743ae9fe87f0a40e271e7eabf606dd58855a**, tree **6d27f1750b64eaffd4a18a6e82f0e2cac73cd166**.
The exact historical dev comparator was **549f39c83fb97837564fc6eb6a7e26efad0c7d74**.
This evidence branch is independent of the product branch; do not merge it into the PR.

## Start here

1. Read [the checkpoint and all eight arm values](RESULT-AND-RESUME.md), then the
   [original formal batch](receipts/win-1254-v4-unary-13a3743a-20261210-02/batch.json).
   All Windows roles for that batch have exited. The pre-score first ticket is separately retained.
2. Continue #1254 only. Keep the existing PR a draft; no merge, no new PR.
   Use exact registered typed snapshots, preserve authorization, cancellation/deadline,
   noncooperative physical drain, one result consumption and collectible lifetimes.
   Do not reintroduce a runtime guard for how often user code invokes next.
3. Windows is frozen for maintenance. Do not use the local Windows coordinator, issue Windows
   test tickets or call Linux/hosted results equivalent to the Windows 7950X 4+4 SHM results.
   Useful Cloud work: audit the typed three-pass-through hot path and get focused runtime
   correctness, including the stream cases below. Use a real supported transport; report which.
   If locally writable source or an approved GitHub push is unavailable, retain a patch and
   test evidence in the Cloud task for handoff rather than bypassing access.

## What the evidence establishes

The Windows SHM test used the same candidate binary configured 0/0 versus 3/3, with an
exact dev arm, natural c8 double-int Unary, two 15 s CPU/QPS windows and distinct tail
windows per arm. Toggle paired throughput -10.35% / -6.54%; total CPU/RPC +12.68% / +8.97%.
Same-version anchors failed the preregistered drift limits. Treat these as repeated
directional costs, not a formally qualified regression size or equal-offer tail evidence.
Raw role receipts, full histogram binaries and the anchored comparison are retained;
machine user paths and module installation locations are omitted from the export.

The earlier short allocation data in historical/ is not from the new timed windows
or the new head. The narrow client-only relay batch and single-gate patch there are
prior, unadopted work for mechanism reference, not an integrated candidate or a qualified result.

## Fixture sources and actual status

- [Measured Unary source](fixtures/windows-shm-unary/) and its original Windows launch
  scripts. Product references now take MSBuild property SharpLinkCheckout pointing to the
  exact checkout root; no machine-local absolute paths are required in the source. The
  Windows coordinator launchers still require an appropriate new local ticket and a new
  product-identity receipt if rebuilt. No live tickets were exported.
- [64-item stream message source](fixtures/windows-shm-stream-messages/FORMAL-PLAN.md):
  no whole-call stages; exact one response-item pass per end. Prepared, **not built or run**.
- [Canceled replacement source](fixtures/cancel-replacement-functional/Program.cs):
  separate functional witness of a replacement response enumerator; signal after actual
  await registration, cancel from the public enumeration token, observe disposal/drain and
  test the same prepared connection afterwards. Prepared, **not built or run**.

Start independent Cloud verification with the existing generated typed integration suite
in test/SharpLink.IntegrationTests. Adapt the two unrun witnesses to the transport that
actually works in the environment. Keep them separate from official Windows performance.
Once the correctness/transport boundaries are known, pursue one isolated CPU-cost change,
not another copy of the same drifting eight-arm batch.
