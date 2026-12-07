# Retained TCP callback reentrancy regression

PR #1080's first native-await worker could execute a public consumer
continuation inside its own MoveNext. A consumer that advances then
synchronously waits for a second genuinely pending receive can block the
only worker that consumes that receive. Similarly, completing and joining
the reader synchronously inside the callback can wait for itself.

The correction queues the existing ReadCompletion IThreadPoolWorkItem
in both completion/registration orders, globally rather than on the
blocked thread's local queue. Invoke takes and clears the callback and
state before invoking user code, with no subsequent work-item state
access. Rearming/requeueing while a prior callback blocks is permitted
after the prior result is consumed and advanced. The direct synchronous
read path and native socket await are unchanged.

The two public-wrapper regressions force a genuinely pending read and
register a configured continuation before completing physical input on
an independent thread. Inside that callback they synchronously wait for
the next physical read or the reader's worker join. A bounded wait
unwinds the intentional negative control; the driver drains the pending
result or joins the stopped worker before asserting the exact failure.
No sleeping or accepting a process timeout as proof of deadlock.

The inline-control arm reintroduces only the old Registered→Invoke
dispatch on the exact same current code and fixture. It must fail both
focused cases with their precise assertions, not a generic timeout.
The current arm must pass both. Preserve all results and the diff.
This is a counterfactual negative control, not a full historical rebuild.

The extra queue hop may materially affect CPU/RPC and throughput.
Prior C03 V3 performance and allocation results do not qualify this
changed dispatch. Re-run raw and census gates before merging; no
claim of strict zero or no allocation regressions from this regression.

Separately, the client-stream-disposal old control now reconstructs its
exact original test-only tree: 6a955b662f396074195057318dedb075f9271d85
plus the archived fixture blob c3393fde201c2a993d31a00badf52aa20951d0a3
from 8a697c793cef5f6a12b8194f1040b13c41ed3f65 (only that fixture changed
in the old subject). This avoids an unreachable squashed ref and keeps
the same old production tree and exact expected failure.
