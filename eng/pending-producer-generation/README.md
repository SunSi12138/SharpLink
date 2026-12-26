# Pending producer generation probe

Run `python3 eng/pending-producer-generation/apply.py --root /path/to/disposable-copy`
from the candidate tree once for each disposable copy of the pre-fix baseline and the candidate.
This installs four temporary unit cases and thread-local pause points. Run the
SharpLink.UnitTests class `PendingProducerGenerationProbe` alone in each copy.
The ordinary suite census excludes this overlay. Discard both copies after use.

All cases use the default system clock and require reuse of the exact pool object.
The baseline should pass `token-control` and fail the other three cases with
the corresponding `STALE_PENDING_PRODUCER_` markers.
Timeouts or failed setup checks are inconclusive. The candidate should pass all four.

* `progress` pauses before reading the ID. A second connection rents the detached
  object with the old producer's ID.
* `token` uses the same cross-connection schedule. Both arms pause with the
  original slot reference before reading the ID or acquiring the gate.
* `token-control` uses that same pause but rents a different ID into the
  original table. The ID mismatch alone should reject this replacement.
* `retain` lets another thread remove the call before the stale reader enters
  its gate. The owner pauses before returning the call, then returns and rents
  it into the same slot immediately before the reader's in-gate slot check.
