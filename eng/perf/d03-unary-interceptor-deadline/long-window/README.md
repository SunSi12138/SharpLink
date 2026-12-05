# R8 independent long-window protocol

Freeze the actual R8 product and common qualification harness at `b72b1003051623d99d8a743aa2d3aab2838acb3c`. No production or test changes, and no change to the original D03, short 192-cell qualification, pool census or strict read-allocation gates.

## Motivation and predeclared decision

[Original R8 qualification 47469133525](https://github.com/SunSi12138/SharpLink/actions/runs/47469133525): correctness, both snapshot diagnostic lanes, all four NativeAOT preflights and pool census passed. The two donor jobs stopped 11/12 cells at A/A, and the remaining untimed SHM Off cell stopped at AB P99.9 +13.93%. In the first nine completed cross-runtime jobs, 46/54 cells stopped at A/A; 6 stopped at AB/BA; 2 passed paired checks. This is strong motivation for a distinct protocol, not proof that all failed comparisons are host noise. [Original long D03 run 47469133447](https://github.com/SunSi12138/SharpLink/actions/runs/47469133447) completed five of six paired jobs. Preserve all old receipts and failures.

| Parameter | Short matrix (unchanged) | Independent long protocol |
|---|---:|---:|
| Total RPCs per raw window | 65,536 | 1,048,576 |
| Raw windows per fresh process | 2 | 2 |
| Total RPCs per latency window | 65,536 | 1,048,576 |
| Latency windows per fresh process | 2 | 2 |
| RPCs per warmup pass | 32,768 | 262,144 |
| Approximate observations in top 0.1% per latency window | 66 | 1,049 |

Each arm retains distinct GC-enabled exact raw windows, controls, positive injection, separate latency windows with all raw ticks and independent quantile recomputation, same generated RPC, physical drain, Meter and handler witnesses, and four heap receipts. No post-hoc window rejection or offset subtraction. The long overlay changes only fixed counts and a bounded 10-minute worker-window timeout, identically in both arms. Larger preallocated latency buffers are common harness stock, not subtracted from heap totals; retained comparisons must be made within this protocol, not directly against short-window heap totals.

Predeclare the initial 24 cells: R7 to R8, c128 TCP/SHM JIT, both Meter modes; merged dev pin to R8, c8 TCP JIT/NativeAOT, both Meter modes. All are .NET 10 and each job runs pending-timed, sync-timed, and sync-untimed. This deliberately isolates the donor question and a cumulative/native control before considering a full long 192-cell matrix. Fixed original thresholds: A/A allocation spread <=8 B/RPC, CPU and QPS within 3%, worst-window P99 and P99.9 within 10%; AB/BA QPS >=97%, CPU <=103%, tails <=110%, cumulative timed saving >24 B/RPC, untimed and donor non-regression <=8 B/RPC increase. A/A fails closed before candidate comparison, AB fails before BA; continue other predeclared cells, retain all receipts. No averaging away a failed direction. Hosted directional only; dedicated runner is optional if actually provisioned, serial across jobs. Save host CPU/cgroup/pressure snapshots outside windows, and per-window wall/CPU/allocation/latency. Do not use host diagnostics to discard outliers.

A larger sample reduces short-window quantization and sampling variance but does not remove correlated pauses, oversubscription, contention, variable R7 overflow or host steal time. If still inconclusive, investigate those mechanisms and obtain quiet-host evidence rather than relax gates or repeatedly rerun until green. No automatic adoption, no root-cause claim for historical 98352 B failures, and no cross-runtime completeness claim. No local .NET execution at authoring.
