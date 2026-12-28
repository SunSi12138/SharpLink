# Terminal stream credit correctness

## Reproduced defect

A queued OneWay call can fail before consuming its client stream. Its exception
mapper may keep the completed call state in the request map while the connection
receive loop continues to process stream frames. The previous terminal-call gate
skipped those frames before receive accounting. The sender had spent credit, but
the receiver neither debited nor refunded it, so the sender could stall forever.

The regression blocks the mapper and publishes one 64-byte window in 16
`BulkStream` frames. Under [Protocol v3](protocol-v3.md), a `HealthCheck` on the
higher-priority `Control` lane could overtake queued data. The test first awaits
`session.FlushSendQueueAsync()` across all lanes, then calls
`client.CheckHealthAsync()` on the same physical connection. The inline response
confirms that the server read loop has parsed the preceding frames.

The test waits separately for the `WindowUpdate` to restore all 64 bytes of
connection credit while the mapper and item 17 are still blocked. The existing
two-second drain test keeps its original timeout and assertions.

## Credit before serialization

When the generated path obtains an exact size, acquire flow
credit for `max(1, encodedBytes)` before renting the item frame writer. Serialize
once with any sizing snapshot, verify the actual size, then publish the frame.
Cancellation before credit must neither charge nor serialize. If serialization,
a size mismatch, cancellation or send failure prevents publication after the
charge, return unsent credit exactly once. A codec that cannot provide an exact
size serializes first under a separate [local admission budget](limits-and-tuning.md).
That budget is not a cap on all waiting writers. Neither it nor stream credit
replaces the send pump’s byte-capacity limit.

See [frame and refund tests](../test/SharpLink.UnitTests/Runtime/SendStreamChunkKnownSizeTests.cs),
[backpressure tests](../test/SharpLink.UnitTests/Runtime/GeneratedServerBridgeTests.cs)
and the [original ordering decision](https://github.com/SunSi12138/SharpLink/blob/99cc82c8f797c556029bdaf5e35ad50b1a81b97d/doc/issue-166-send-credit-go-nogo.md).

## Transport-only terminal handling

- The business/user-code terminal gate remains closed.
- Only an existing, already-discarding stream route can account terminal data.
  This path neither creates unknown routes nor changes a live typed consumer.
- Each frame uses one receive debit and one discard refund. Raw compressed frames
  validate their envelope and declared original size without running the decoder.
  A terminal transition after decode accounts decoded bytes once and returns the
  decoded owner in a finally block.
- Stream completion removes only the exact captured route entry. Replacements
  under the same request/stream identifiers cannot be completed accidentally.
- A stale pooled call-state lease retries current ownership with a fixed bound.
  A generation change alone does not establish that the new call is terminal.
- Every OneWay success/failure path establishes discard before publishing call
  completion or entering an exception mapper. Existing final cleanup remains.

## Scope and validation

Terminal receive accounting does not require a change to the public API,
generated ABI, wire format or outbound method snapshots.

Tests cover exact raw/compressed credit totals, buffered-byte release, absent and
live routes, invalid lengths, terminal transitions during decode and decode
failure, duplicate/late data, route replacement and stale pooled generations.
The [queued OneWay integration test](../test/SharpLink.IntegrationTests/IntegrationBehaviorTests.TerminalStreamCredit.cs)
checks that credit returns before the blocked exception mapper is released.
