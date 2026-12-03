# Activity-Off process isolation

Prior run [47126757832](https://github.com/SunSi12138/SharpLink/actions/runs/47126757832)
passed 2393/2396 unit cases and 752/752 integration cases. All three failures were at the
Activity-Off precondition, before any request dispatch. The performance and trace jobs
were skipped. Do not relabel that run as passed.

This follow-up changes no production source, benchmark fixture, measurement protocol,
or performance threshold. The production tree is exactly 5e37278ff8bb4299debc99ef1d700cfd4fa04c01.
Move only the three argument rows requiring Activity-Off out of TUnit discovery.
The same test body, including its explicit HasListeners == false assertion, direct-source
handoff proof, context/ownership assertions and response checks, is executed by a plain
.NET 10 console host in three fresh processes: registration-race, inline, async.
The explicitly Activity-wrapped row and all other tests remain in the full TUnit suite.
No test is skipped or treated as passed because of a missing precondition.

The console host loads the exact Release unit-test assembly with its original runtimeconfig
and deps.json; it does not start the test runner, discover tests, or register telemetry.
Each process records its PID, schedule, actual assembly and explicit pass/fail receipt.
Any failed process or missing receipt blocks all performance and diagnostic measurement.
The expected total remains 2396 cases = 2393 in the full suite plus 3 isolated cases.

Keep the existing long-window pending/sync protocol and original first-stop rules,
fused baseline 7aa4a5953a2c476c97d236092cc5d162bb132de8; this is the first attempt at that
protocol because the preceding run never executed it. Preserve old unsuccessful evidence.
Run the separate allocation trace only after both correctness jobs pass.
Integration remains an independent control and no automatic merge is authorized.
