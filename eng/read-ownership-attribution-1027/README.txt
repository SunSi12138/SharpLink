SharpLink #1027 read-ownership allocation attribution

The subject is pinned to 2b903b533a70012b1bf25521798b026b863d025f. Run 46595706386 executed the original full suite and a first-window-only profile: the original Successful test failed at 98,352 B; the profiled full suite failed at 98,352 B in the second Registered test, outside that initial capture.

This follow-up closes that specific capture gap. The workflow runs one profiled full suite with two independent native allocation regions, one for each original allocation method, and uses --profile-only to retain the preceding original full as its baseline. The new process does not retry a test. Per-region reports have .region1 and .region2 suffixes; each retains its own counter, object stacks, thread identities, positive control and empty control. CastHelpers.s_table is read through a prewarmed ldsfld getter without writing runtime state. The before/after array snapshots are outside the original counter interval and cannot alone identify the allocating thread.

All original zero-byte assertions, Gen2 guard, explicit GC calls, 1000/10000 iteration counts, and registered-consumer count remain unchanged. The helper is not a new test. Product src remains untouched. The script retains every exit and fails when the observed full suite fails.

Native profiler adapted from thomhurst/Relayer commit a416eb8bbf30ab3058ce306efce058ea0bf0cd28 under MIT (RELAYER-LICENSE.txt). It uses dotnet/samples commit 3810558800760fc39282cc939bac645735514209 profiling headers/scaffolding under MIT (DOTNET-SAMPLES-LICENSE.txt). Adaptations allow arbitrary checkpoint count/final index, legitimate zero-object regions and optional separately exported regions while preserving callback, metadata and stack validation.

Profiling changes allocation fast paths and timing. A passing profiled execution cannot invalidate an original failure. Window 0 is a marked envelope around the original counter interval; boundary helpers are warmed and controls must pass. Other threads are reported separately; process-wide object totals are not current-thread counter totals. Managed snapshots do not contain CoreCLR C++ frames.
