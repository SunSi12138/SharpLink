# #1001 / #1071 · S05 upload producer, exact clean patch

A e5998cf4, B 74f9d25c. One GitHub-hosted Ubuntu 24.04 runner per job. .NET 10.0.15, SDK 11.0.100, generated TCP/c4, eight prebuilt Int32, timed 30 s. The 4 B true credit case runs first; a physically proved no-wait 1 MiB control follows. The product has only the generated producer native source supervision change (separate from writer or call receipt).

Four 131,072 drained real warm batches; 36 × 65,536 measured raw drain windows and a disjoint 36 × 65,536 exact latency series per arm. A1/A2/B1/B2/A3 per shape. Frozen: both stock comparisons CPU/QPS ±2%, bytes ±32 B, p99 ±10%. B must save >max(128 B/flow, 2× stock byte noise) both directions, CPU ≤+3%, QPS ≥−3%, p99 ≤+5%. This is a frozen baseline-independent limit, compatible with exact Windows short results −157/−176 B in true pressure and −199/−185 B without wire wait. Never start B when the opening A/A fails, never count a first-stop result as accepted.

Both peers must restore all original 16 MiB credit after each block; separate raw fields prove input exits and one 4 B wire/no-budget staged witness on tight, zero wire on wide. Preserve every raw arm and first stop. No Windows formal run.
