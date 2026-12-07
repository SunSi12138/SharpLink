# #1001 F06 / #1071 CI03 · Original interceptor source wait on an untimed output stream

Compare exact stock 1d9d518f and candidate df1ff703 from pins.json. This
qualification changes only the private wait on the original interceptor result, with its own non-generic state machine.
It does not contain the outer first-wait or per-item optimizations.

- Generated ServerStreaming only with no method deadline, disabled default timeout,
  two actual interceptors and a genuine outer gate. Every public first
  MoveNext is held until the original interceptor gate has registered.
  Stream three actual TCP items without simulated per-item delays; only the inner original result must truly suspend. Record and match the incidental later pending fractions without requiring any minimum. Count exact ordinal, physical session,
  emitted/consumed items, input disposal and both peers' drain. Compare
  no listener and recorded client Activities separately.
- Use the proven dedicated control loops, matching per-role affinity on
  the same standard x64 hosted runner, with actual non-ThreadPool
  identities checked. Include kickoff/IPC controller time in whole-role
  CPU. Do not run the diagnosis sampler in formal windows. Keep identical
  application gaps and both cancellable tokens between arms.
- Freeze 360/s and 32 in-flight, no backfill. A disjoint stock-only 30 s
  CPU pilot after 4 s active warm-up requires >=99.5% delivered, zero
  all-slot misses, complete drain and <=0.45 core peak per role. It cannot
  select a different rate or qualify its own measurements.
- Four counterbalanced lead A/A pairs, then three A,B,B,A blocks if
  stock qualifies; use separate 30 s CPU and tail windows after each
  4 s warm-up. Both directions and later stock brackets must pass.
  Retain phase bytes, full process CPU and exact tail sample vectors.
- Stock gates: +/-3% CPU per role and total, <=8 B/RPC allocation
  drift, +/-10% tails and matched deliveries. Candidate: <=+3% CPU,
  <=+10% tails, no >8 B/RPC extra server allocation and client and total
  savings >= max(24 B, three times stock client drift). Read batch.json,
  not the job color.
