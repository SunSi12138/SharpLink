"""Cross-process acceptance for live prices, expiring identities and bounded streams."""
import json
import sys
import time

from rpc import RpcClient, RpcError
from streams import check, request, run
from wire import require


def control(event, call, **fields):
    return dict(jsonrpc="2.0", method="$/stream/" + event, params=dict(call=call, **fields))


def result(identifier, value):
    return dict(jsonrpc="2.0", id=identifier, result=value)


def failed(reply, identifier, code, reason):
    check(reply["jsonrpc"], "2.0")
    check(reply["id"], identifier)
    require("result" not in reply, reply)
    check(reply["error"]["code"], code)
    check(reply["error"]["data"]["code"], reason)


def negotiate(wire):
    limits = dict(extensions=["streams/1"], maxActiveStreams=3, maxItemBytes=1024, window=1)
    wire.send(request(1, "sharplink.capabilities", limits))
    check(wire.receive(), result(1, limits))


def opening(identifier, method="IMath.Double", slots=("x",), output=True):
    streams = dict(version=1, call=f"d:{identifier}", inputs=list(slots))
    if output:
        streams["outputCredit"] = 1
    return request(identifier, method, {}, _meta=dict(streams=streams))


def rollover(wire):
    negotiate(wire)
    book = "JsonRpc.Gateway.IPriceBook"
    quotes = "JsonRpc.Gateway.IQuotes"

    def catalog():
        wire.send(request("catalog", "sharplink.schema.list", {}))
        reply = wire.receive()
        check(reply, result("catalog", reply["result"]))
        return sorted(reply["result"])

    def start(identifier):
        wire.send(opening(identifier, book + ".Totals", ["units"]))
        check(wire.receive(), control("accepted", f"d:{identifier}", inputCredit={"units": 1}))

    def quote(identifier, seq, units, expected):
        name = f"d:{identifier}"
        wire.send(control("item", name, slot="units", seq=seq, data=units))
        # TCP can consume the input before or after forwarding its result.
        frames = [wire.receive(), wire.receive()]
        check(sorted(frames, key=lambda m: m["method"]), [
            control("credit", name, slot="units", credit=1),
            control("item", name, slot="$out", seq=seq, data=expected)])
        wire.send(control("credit", name, slot="$out", credit=1))

    def finish(identifier, count):
        name = f"d:{identifier}"
        wire.send(control("complete", name, slot="units", count=count))
        check(wire.receive(), control("complete", name, slot="$out", count=count))
        check(wire.receive(), result(identifier, dict(call=name, count=count)))

    check(catalog(), [book, quotes])
    start(2)
    quote(2, 0, 3, 6)
    wire.send(request("change", book + ".PublishAsync", {}))
    check(wire.receive(), result("change", None))
    deadline = time.monotonic() + 5
    while catalog() != [book]:
        require(time.monotonic() < deadline, "New catalog did not arrive")
        time.sleep(.01)
    wire.send(request("old", quotes + ".TotalAsync", [6, 7]))
    failed(wire.receive(), "old", -32601, "Unimplemented")
    start(3)
    quote(3, 0, 4, 12)
    quote(2, 1, 4, 8)
    finish(3, 1)
    finish(2, 2)


def expiry(wire):
    negotiate(wire)
    wire.send(opening(2))
    check(wire.receive(), control("accepted", "d:2", inputCredit={"x": 1}))
    wire.send(control("item", "d:2", slot="x", seq=0, data=3))
    check(wire.receive(), control("item", "d:2", slot="$out", seq=0, data=6))
    check(wire.receive(), control("credit", "d:2", slot="x", credit=1))
    failed(wire.receive(), 2, -32006, "AuthenticationExpired")
    wire.send(request(3, "IQuotes.TotalAsync", [6, 7]))
    failed(wire.receive(), 3, -32006, "AuthenticationExpired")


def wait_for_mark(wire, marker):
    wire.send(request("mark", "IQuotes.WaitForMarkAsync", [marker]))
    check(wire.receive(), result("mark", marker))


def join(wire, identifier, *, cancel):
    name = f"d:{identifier}"
    wire.send(opening(identifier, "IMath.JoinAsync", ["right", "left"]))
    check(wire.receive(), control("accepted", name, inputCredit={"left": 1, "right": 1}))
    for seq, value in enumerate((3, 4)):
        wire.send(control("item", name, slot="left", seq=seq, data=value))
        check(wire.receive(), control("credit", name, slot="left", credit=1))
    wire.send(control("complete", name, slot="left", count=2))
    check(wire.receive(), control("item", name, slot="$out", seq=0, data=7))

    # Wait for the right reader itself, then quote before returning output credit.
    for seq, value in enumerate((8, 9)):
        wire.send(control("item", name, slot="right", seq=seq, data=value))
        if seq == 1:
            wire.send(control("complete", name, slot="right", count=2))
        wait_for_mark(wire, value)
        wire.send(request("parallel", "IQuotes.TotalAsync", [6, 7]))
        check(wire.receive(), result("parallel", 42))
        if seq == 1 and cancel:
            wire.send(control("cancel", name))
            failed(wire.receive(), identifier, -32001, "Cancelled")
            wire.send(control("credit", name, slot="$out", credit=1))
            return
        wire.send(control("credit", name, slot="$out", credit=1))
        check(wire.receive(), control("item", name, slot="$out", seq=seq + 1, data=-value))
        if seq == 0:
            check(wire.receive(), control("credit", name, slot="right", credit=1))
    check(wire.receive(), control("complete", name, slot="$out", count=3))
    check(wire.receive(), result(identifier, dict(call=name, count=3)))


def bounded(wire):
    negotiate(wire)

    def upload(identifier):
        name = f"d:{identifier}"
        wire.send(opening(identifier, "IMath.Sum", ["x", "y"], False))
        check(wire.receive(), control("accepted", name, inputCredit={"x": 1, "y": 1}))
        # Sum consumes x before y. This leaves exactly one Int32 buffered.
        wire.send(control("item", name, slot="y", seq=0, data=42))

    upload(2)
    wire.send(opening(3, "IMath.Sum", ["x", "y"], False))
    check(wire.receive(), control("accepted", "d:3", inputCredit={"x": 1, "y": 1}))
    # Both admission permits are held. The queued stream cannot reach accepted.
    wire.send(opening(4))
    wire.send(control("cancel", "d:4"))
    failed(wire.receive(), 4, -32001, "Cancelled")
    wire.send(control("item", "d:3", slot="y", seq=0, data=7))
    failed(wire.receive(), 3, -32004, "ResourceExhausted")
    wire.send(control("cancel", "d:2"))
    failed(wire.receive(), 2, -32001, "Cancelled")
    upload(5)
    wire.send(control("complete", "d:5", slot="y", count=1))
    wire.send(control("complete", "d:5", slot="x", count=0))
    check(wire.receive(), result(5, 42))

    for identifier, count in [(6, 1), (7, 2)]:
        name = f"d:{identifier}"
        wire.send(opening(identifier))
        check(wire.receive(), control("accepted", name, inputCredit={"x": 1}))
        for seq in range(count):
            if seq:
                wire.send(control("credit", name, slot="$out", credit=1))
            wire.send(control("item", name, slot="x", seq=seq, data=3 + seq))
            check(wire.receive(), control("item", name, slot="$out", seq=seq, data=6 + seq * 2))
            check(wire.receive(), control("credit", name, slot="x", credit=1))
        wire.send(control("cancel", name))
        failed(wire.receive(), identifier, -32001, "Cancelled")
        wire.send(control("complete", name, slot="x", count=count))

    def reverse(name, phase):
        wire.send(request(phase, "IMath.ReversePair", {}))
        callback = wire.receive()
        check(callback["method"], "PeerMath.Double")
        require(callback["id"].startswith("s:"), callback)
        check(callback["_meta"]["streams"], dict(version=1, call=name, inputs=["x"], outputCredit=1))
        if phase != "opening":
            wire.send(control("accepted", name, inputCredit={"x": 1}))
            check(wire.receive(), control("item", name, slot="x", seq=0, data=3))
        return callback["id"]

    def reverse_failure(identifier, phase, code, reason):
        replies = [wire.receive(), wire.receive()]
        replies.remove(dict(jsonrpc="2.0", method="$/cancelRequest", params={"id": identifier}))
        failed(replies[0], phase, code, reason)
        wire.send(dict(jsonrpc="2.0", id=identifier, error=dict(code=-32001, message="Cancelled")))

    for ordinal, phase in enumerate(("opening", "blocked", "first", "last"), 1):
        name = f"l:{ordinal}"
        callback_id = reverse(name, phase)
        if phase in ("first", "last"):
            wire.send(control("item", name, slot="$out", seq=0, data=6))
            check(wire.receive(), control("credit", name, slot="$out", credit=1))
        if phase == "last":
            wire.send(control("credit", name, slot="x", credit=1))
            check(wire.receive(), control("item", name, slot="x", seq=1, data=4))
            check(wire.receive(), control("complete", name, slot="x", count=2))
            wire.send(control("item", name, slot="$out", seq=1, data=8))
            check(wire.receive(), control("credit", name, slot="$out", credit=1))
        wire.send(request("parallel", "IQuotes.TotalAsync", [6, 7]))
        check(wire.receive(), result("parallel", 42))
        wire.send(dict(jsonrpc="2.0", method="$/cancelRequest", params={"id": phase}))
        reverse_failure(callback_id, phase, -32001, "Cancelled")

    join(wire, 8, cancel=True)
    wait_for_mark(wire, -1)
    join(wire, 9, cancel=False)
    wait_for_mark(wire, -2)
    wire.send(opening(10, "IMath.JoinAsync", ["right", "left"]))
    check(wire.receive(), control("accepted", "d:10", inputCredit={"left": 1, "right": 1}))
    for slot in ("right", "left"):
        wire.send(control("complete", "d:10", slot=slot, count=0))
    check(wire.receive(), control("complete", "d:10", slot="$out", count=0))
    check(wire.receive(), result(10, dict(call="d:10", count=0)))
    wait_for_mark(wire, -3)

    # An upload and a reverse output on the same connection share the byte limit.
    upload(11)
    callback_id = reverse("l:5", "shared")
    wire.send(control("item", "l:5", slot="$out", seq=0, data=6))
    reverse_failure(callback_id, "shared", -32004, "ResourceExhausted")
    reverse("l:6", "eof")
    wire.writer.close()
    replies = sorted([wire.receive(), wire.receive()], key=lambda m: str(m["id"]))
    failed(replies[0], 11, -32001, "Cancelled")
    failed(replies[1], "eof", -32003, "Unavailable")


def slow_readers(wire):
    # Keep both queues observable after the iterators release their registrations.
    # Measure UTF-8 JSON payloads, excluding framing, interpreter overhead and RSS.
    queues = []

    def buffered():
        return (sum(map(len, queues)),
                sum(len(json.dumps(item).encode()) for queue in queues for item in queue))

    def consume(start):
        prices = peer.stream("IQuotes.WatchAsync", [start, 2])
        require(next(prices) == start, "Lost buffered output")
        try:
            next(prices)
            raise AssertionError("Unexpected second output")
        except RpcError as error:
            check((error.code, error.data["code"]), (-32001, "Cancelled"))

    class SlowReader(RpcClient):
        def read(self):
            super().read()
            if not self.streams:
                return  # Negotiation
            stream = next(reversed(self.streams.values()))
            if not stream.queue:
                return  # Acceptance
            check((stream.accepted, stream.received, stream.credit), (True, 1, False))
            queues.append(stream.queue)
            if len(queues) == 1:
                # Let a nested reader run before the outer iterator can dequeue.
                check(buffered(), (1, 3))
                consume(1_000_000)
                check(buffered(), (1, 3))
                return

            check((self.limits["maxActiveStreams"], self.limits["window"]), (2, 1))
            check([len(queue) for queue in queues], [1, 1])
            self.peak = len(self.streams), len(self.pending), *buffered()
            check(self.peak, (2, 2, 2, 10))
            try:
                next(self.stream("IQuotes.WatchAsync", [1, 2]))
                raise AssertionError("Expected local stream limit")
            except BufferError as error:
                require(str(error) == "Too many active streams", "Unexpected stream limit")

            # EOF with both output credits exhausted. Route one terminal per ID
            # in either order before resuming either consumer.
            wire.writer.close()
            for remaining in (1, 0):
                super().read()
                check(len(self.pending), remaining)
                check(buffered(), self.peak[2:])

    peer = SlowReader(wire)
    consume(100)
    final = len(peer.streams), len(peer.pending), *buffered()
    check(final, (0, 0, 0, 0))
    print("Python", "Content-Length" if wire.framed else "NDJSON",
          "(streams, pending, queuedItems, queuedJsonBytes) peak", peer.peak, "final", final)


if __name__ == "__main__":
    for scenario in (rollover, expiry, bounded):
        run([*sys.argv[1:], "--" + scenario.__name__], False, scenario)
    run([*sys.argv[1:], "--bounded"], True, bounded)
    for framed in (False, True):
        run([*sys.argv[1:], "--bounded"], framed, slow_readers)
