# Exact #1144 transport validation

Baseline 51f28babbeb6eb5c05eed40e3f1c1dbab640fab9; product aa1eb03594acabd866020e61349d1ac7481483c6. The product preserves the original
SHM reader, close fences and lifecycle/pool tests byte-for-byte from c413b8addd33ce8be2d4ff975970e860a9881a3c.
Only the six Linux suite census conflicts are resolved; the injected lease
controls stay +8 and the integration suite stays 774.

The isolated Windows job does exactly one prepared SHM c1 Unary 64 KiB ring /
96 KiB payload comparison on the same hosted runner, with the previous
bookends/AB/BA, byte/physical exposure, QPS, CPU, P99 and P99.9 limits. Both
archived exact product trees get identical diagnostic seams and the same
previously used fixture. Keep all raw window outcomes, even misses.

Do not supersede prior results: original paired fence run 47876027635 missed the
reverse P99 (+14.60%) and P99.9 (+24.68%) gate, and a later interleaved run
47879100234 passed all six individual tail pairs at the same 10% bound.
