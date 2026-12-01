SharpLink #1027 read-ownership allocation attribution

Runs the pinned original 2b903b533a70012b1bf25521798b026b863d025f product and original full suite once, then adds allocation-region markers to the two original allocation methods and profiles the first executed method.

All original zero-byte assertions, Gen2 guard, explicit GC calls, 1000/10000 iteration counts, and registered-consumer count remain unchanged. The helper is not a new test. Product src remains untouched. The script retains every exit and fails when either observed full suite fails.

Native profiler adapted from thomhurst/Relayer commit a416eb8bbf30ab3058ce306efce058ea0bf0cd28 under MIT (RELAYER-LICENSE.txt). It uses dotnet/samples commit 3810558800760fc39282cc939bac645735514209 profiling headers/scaffolding under MIT (DOTNET-SAMPLES-LICENSE.txt). The adaptation allows arbitrary checkpoint count/final index and legitimate zero-object regions while preserving callback, metadata and stack validation.

Profilling changes allocation fast paths and timing. A passing profiled execution cannot invalidate an original failure. Window 0 is a marked envelope around the original counter interval; boundary helpers are warmed and controls must pass. Other threads are reported separately; process-wide object totals are not current-thread counter totals.
