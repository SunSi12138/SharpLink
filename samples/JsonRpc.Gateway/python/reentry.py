"""Exercise the blocking client's nested reader with a fixed duplex frame order."""
from concurrent.futures import ThreadPoolExecutor
from socket import socketpair
from types import SimpleNamespace

from rpc import RpcClient
from stdio import Stdio


def check(actual, expected):
    if actual != expected:
        raise AssertionError(f"Expected {expected!r}, got {actual!r}")


def serve(wire):
    negotiation = wire.receive()
    check(negotiation["method"], "sharplink.capabilities")
    check(negotiation["params"], dict(extensions=["streams/1"], maxActiveStreams=2, maxItemBytes=1024, window=1))
    wire.send(dict(jsonrpc="2.0", id=negotiation["id"], result=negotiation["params"]))
    opening = wire.receive()
    check(opening["_meta"]["streams"], dict(version=1, call="d:1", inputs=[], outputCredit=1))
    check(opening["method"], "IQuotes.WatchAsync")
    wire.send({"jsonrpc": "2.0", "id": "s:1", "method": "Client.Discount", "params": {"subtotal": 750}})
    nested = wire.receive()
    check(nested["method"], "IQuotes.TotalAsync")
    check(nested["params"], [1, 375])

    # The inner call now owns the reader. Deliver the outer acceptance and first item first.
    wire.send(dict(jsonrpc="2.0", method="$/stream/accepted", params=dict(call="d:1", inputCredit={})))
    wire.send({"jsonrpc": "2.0", "method": "$/stream/item", "params": {"call": "d:1", "slot": "$out", "seq": 0, "data": 110}})
    wire.send({"jsonrpc": "2.0", "id": nested["id"], "result": 375})
    check(wire.receive(), {"jsonrpc": "2.0", "id": "s:1", "result": 375})
    check(wire.receive(), {"jsonrpc": "2.0", "method": "$/stream/credit", "params": {"call": "d:1", "slot": "$out", "credit": 1}})
    wire.send({"jsonrpc": "2.0", "method": "$/stream/complete", "params": {"call": "d:1", "slot": "$out", "count": 1}})
    wire.send(dict(jsonrpc="2.0", id=opening["id"], result=dict(call="d:1", count=1)))


def exercise(framed):
    client, server = socketpair()
    with client, server, ThreadPoolExecutor(max_workers=1) as worker:
        client.settimeout(5)
        server.settimeout(5)
        with client.makefile("rwb") as local, server.makefile("rwb") as remote:
            serving = worker.submit(serve, Stdio(SimpleNamespace(stdin=remote, stdout=remote), framed))
            peer = RpcClient(Stdio(SimpleNamespace(stdin=local, stdout=local), framed))
            peer.on("Client.Discount", lambda args: peer.call("IQuotes.TotalAsync", [1, args["subtotal"] // 2]))
            check(list(peer.stream("IQuotes.WatchAsync", [110, 1])), [110])
            serving.result()
            check(peer.pending, {})
            check(peer.streams, {})


if __name__ == "__main__":
    exercise(framed=False)
    exercise(framed=True)
    print("Python nested stream opening passed")
