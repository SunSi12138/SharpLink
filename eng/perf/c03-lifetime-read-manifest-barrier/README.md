# C03 V4 integration failure: deterministic contract-manifest control

Frozen actual dev d42cd5f499b76baf0c6a026e3c46df35db21d15f and unchanged
V4 experiment 1d58afae9833a131107c15b112c7dd4662f14557.
[Run 47487783560](https://github.com/SunSi12138/SharpLink/actions/runs/47487783560)
passed 2420 unit, 28 Windows focused, 773 baseline integration, but
candidate integration 772/773. Comparisons were skipped. Preserve that
failure; do not retry the full suite until an independent diagnosis is
supported. This branch contains test-only evidence, no production change.

The exact failed case was
NStudyInterceptedUnaryDoesNotKeepTheCollectibleResultAssembly(tcp),
FailedPrecondition before Bind, missing IDrainService contract
-6772998708339203566 in remote manifest generation 0.

Source review:
* RuntimeAssemblyIntegrationTests.NStudyUnaryResultLifetime.cs registers
  the server provider then registers the client provider and immediately
  invokes Prepare. The fixture never waits for the remote contract.
* SharpLinkServer.AssemblyRegistration.cs updates the registry and
  schedules asynchronous publication. SharpLinkServer.ContractManifest.cs
  yields before broadcasting and exposes an existing instance-scoped
  ContractManifestPublishBarrierForTesting.
* SharpLinkClient.ContractBinding.cs validates the exact advertised
  contract and assembly hash before sending Bind, by design. The public
  WaitForRemoteContractAsync already provides an exact readiness barrier.
  RuntimeAssemblyIntegrationTests.RemoteContractReadiness.cs contains
  analogous independent control/data-session broadcast witnesses.

## Frozen controls

Use identical test-only fixtures on detached actual dev worktrees;
the V4 arm applies only the pinned three-file product overlay. No
instrumentation, benchmark or shipping tree changes. Each arm runs
the two original test methods with TCP and shared-memory arguments.

1. Held broadcast, original Prepare behavior: install the existing
   barrier before registration, witness entry, never release before
   Prepare. Require each original test to fail with the exact missing
   contract ID/generation 0, same original Session and zero Bind or
   prepared routes. Capture one receipt per test, rethrow the actual
   SharpLinkException; require exit 2 and exact two failures per filter.
   Release the barrier in finally even when the test fails.
2. Held broadcast, exact wait: identical compiled product and control
   test binaries, wait for the precise contract ID/hash and prove it
   is still pending while publication is held. Release broadcast,
   await the actual client visibility barrier, run original Prepare,
   typed RPC, asynchronous hold, interceptor visit, unregister and
   collectible unload assertions. Require all four tests green,
   same Session and exactly one Bind. No sleep, retry, reconnect,
   changed time budget or omitted assertions.
3. Unforced minimal repair: restore the original fixture with only
   the exact public readiness wait inserted before Prepare. No test
   hook or extra witness code. Require all four tests green again.

Expected totals across the two independent arms: 8 specific expected
negative failures, 8 held-broadcast repair successes and 8 unforced
repair successes. Both jobs must pass before accepting the hypothesis
that the failing fixture lacked its required readiness precondition.
A successful targeted experiment does not prove full correctness or
exclude every V4 regression. If it passes, use the same exact minimal
test-only repair in both integration arms of the original V4 gate,
rerun the complete suites and all original performance/allocation
comparisons. If any control is unexpected, preserve the failed result
and investigate, rather than changing the assertions or retrying
until green. No allocation conclusions from this workflow.
