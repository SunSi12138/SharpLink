# PR Fast gate

`PR Fast` is the bounded pull-request validation tier defined by #374 and implemented by #375. It runs for every pull request target and can also be started manually with `workflow_dispatch`.

The pull-request trigger explicitly covers `opened`, `synchronize`, `reopened`, and `edited`. `edited` ensures that a base-branch retarget (including stacked PRs later retargeted to `dev`) produces a fresh `fast` result for the new PR merge commit before the status is required. GitHub does not expose a trigger filter limited only to base edits here, so title/body edits can also cause an extra Fast run.

The stable blocking-shaped job/status is `fast`. It requires both parallel jobs, `source-checks` and `build-and-test`, to succeed. Either job failing, being cancelled or being skipped blocks the gate. Each job has a 5-minute hard timeout. The tier targets 3 minutes or less under normal GitHub-hosted runner conditions.

## Fast checks

Both validation jobs check out the same commit and restore independently. The source job runs the project reference guard, formatting, script regression tests and maintainability checks. The build job builds the full solution and runs the assembly guard and all four test projects. The tier retains the checks assigned to Fast by #374.

1. Restore.
2. Whitespace formatting verification.
3. Maintainability verifier regression tests.
4. Maintainability debt baseline gate.
5. Release build.
6. Generated-assembly Runtime dependency guard.
7. Unit tests.
8. Generator tests.
9. Load-test component unit tests.
10. Stream-load component unit tests.

Debug build, integration tests, NativeAOT smoke, packaging checks, package smoke, demo/load smoke, chaos validation, and codec compatibility remain in their existing workflows until #376 moves them deliberately.

## Local equivalent

Run from the repository root with the SDK selected by `global.json` and the .NET 10 runtime. A single checkout can run the two groups sequentially with one restore.

```bash
export TESTINGPLATFORM_TELEMETRY_OPTOUT=1 TUNIT_MAX_PARALLEL_TESTS=8
dotnet restore Sharplink.slnx
python3 eng/check-project-reference-boundaries.py
dotnet format whitespace Sharplink.slnx --no-restore --verify-no-changes --verbosity minimal
python3 -m unittest discover -s eng/tests -p 'test_performance_matrix_*.py' -v
python3 eng/tests/test_regression_full_suite_counts.py
python3 -m unittest discover -s eng/tests -p 'test_generated_abi_evidence_batch.py' -v
python3 -B -m unittest -v eng.tests.test_package_pairs eng.tests.test_publication_order
python3 -m unittest discover -s eng/tests -p 'test_compare_published_api.py' -v
python3 -m unittest discover -s eng/tests -p 'test_api_decision_ledger.py' -v
python3 eng/tests/test_admitted_dispatch_parity.py
python3 eng/test-verify-maintainability.py
bash eng/check-maintainability.sh
dotnet build Sharplink.slnx --no-restore -c Release -v minimal
./eng/verify-generated-assembly-dependencies.sh
dotnet test --project test/SharpLink.UnitTests/SharpLink.UnitTests.csproj -c Release --no-build --results-directory artifacts/test-results/unit
dotnet test --project test/SharpLink.Generator.Tests/SharpLink.Generator.Tests.csproj -c Release --no-build
dotnet test --project test/SharpLink.LoadTest.Tests/SharpLink.LoadTest.Tests.csproj -c Release --no-build
dotnet test --project test/SharpLink.StreamLoadTest.Tests/SharpLink.StreamLoadTest.Tests.csproj -c Release --no-build
```

## Duration contract and comparison

#374 measured representative fresh `PR Quick` runs at 6m 47s to 7m 06s, with a 7m 03s median. The bounded Fast-member steps from the sampled Quick job accounted for roughly two minutes before normal setup and cleanup overhead, which is the basis for the <=3-minute Fast target.

The `fast` summary measures elapsed time from the earliest first validation step to the latest final validation step across both jobs. A missing timestamp fails the gate. The measurement includes the difference between job start times and excludes initial runner setup and final cleanup.

Use fresh runs for timing comparisons. Rerunning one failed job can combine timestamps from different attempts. For an end-to-end comparison, use the earliest validation job `started_at` and the required `fast` job’s `completed_at` in GitHub Actions. The first single-job run on #437 took 2m 18s.

The Fast tier must not expand its timeout to absorb checks that belong to Extended or Nightly. If normal successful full-job durations exceed the 3-minute target, Fast membership should be re-evaluated.
