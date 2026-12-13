# Hosting registration regression evidence

`run.py` overlays the same eleven-case fixture on two historical products and the
current checkout. The historical arms must reproduce their original three and
four failures. The current arm must pass the focused checks and every case in the
complete unit suite, with zero failures or skips and unchanged binary hashes.

The live full-suite count is `FULL_COUNT` in [run.py](run.py). The shutdown
tests cover the [absolute stop deadline](../../doc/server-lifecycle-invariants.md#absolute-stop-deadline).
Historical discovery totals and [earlier validation results](https://github.com/SunSi12138/SharpLink/blob/99cc82c8f797c556029bdaf5e35ad50b1a81b97d/doc/cold-stop-absolute-budget-validation.md)
are not the current acceptance count. Real TCP integration cases are separate.
A [prior run](https://github.com/SunSi12138/SharpLink/actions/runs/39962583418)
correctly rejected a stale count despite the executed cases passing.

Keep the count tied to the actual complete suite when tests are added or removed;
do not replace exact equality with a lower bound or infer the expected count from
the very run being checked. Preserve failed attempts and their artifacts.

In a runner environment with `RUNNER_TEMP` set, reproduce with:

```bash
DOTNET_CLI_UI_LANGUAGE=en TUNIT_MAX_PARALLEL_TESTS=8 \
  python3 eng/hosting-registration-regression/run.py \
  --out artifacts/hosting-registration-regression
```

Choose a fresh output directory for each attempt. English CLI output is required
by the existing summary parser. Successful historical negative controls are
expected test failures, not product passes.
