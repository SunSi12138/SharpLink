"""Exercise streams/1 in both directions. Pass the gateway executable and arguments."""
import json
import os
from pathlib import Path
import subprocess
import sys

from stdio import Stdio
from wire import require


def request(identifier, method, params, **extra):
    return dict(jsonrpc="2.0", id=identifier, method=method, params=params, **extra)


def check(actual, expected):
    require(actual == expected, f"Expected {expected!r}, got {actual!r}")


def replay_double(wire):
    """Replay the nine client-side steps in RFC-523 on a fresh connection."""
    caps = dict(extensions=["streams/1"], maxActiveStreams=2, maxItemBytes=1024, window=1)
    wire.send(request(16, "sharplink.capabilities", caps))
    check(wire.receive(), dict(jsonrpc="2.0", id=16, result=caps))
    steps = (Path(__file__).resolve().parents[1] / "double.jsonl").read_text(encoding="utf-8").splitlines()
    check(len(steps), 9)
    for number, line in enumerate(steps, 1):
        expected = json.loads(line)
        if number in (1, 3, 5, 7):
            wire.send(expected)
        else:
            # A boolean must not compare equal to a sequence number or credit.
            check(json.dumps(wire.receive(), sort_keys=True), json.dumps(expected, sort_keys=True))


def exercise(wire):
    def send(event, call="d:7", **params):
        wire.send(dict(jsonrpc="2.0", method="$/stream/" + event, params=dict(call=call, **params)))

    def read(event, call="d:7"):
        message = wire.receive()
        require(message.get("method") == "$/stream/" + event and "id" not in message, message)
        params = message["params"]
        check(params.pop("call"), call)
        return params

    def result(identifier, expected):
        message = wire.receive()
        require(message == dict(jsonrpc="2.0", id=identifier, result=expected), message)

    wire.send([])
    invalid = wire.receive()
    check(invalid["id"], None)
    check(invalid["error"]["code"], -32600)
    wire.send([False, request(None, "IQuotes.TotalAsync", [6, 7]),
               dict(jsonrpc="2.0", method="IQuotes.Missing", params=[])])
    batch = wire.receive()
    check(len(batch), 2)
    require(all(reply["id"] is None for reply in batch), batch)
    check(next(reply for reply in batch if "result" in reply)["result"], 42)
    check(next(reply for reply in batch if "error" in reply)["error"]["code"], -32600)
    wire.send([request("1", "IQuotes.TotalAsync", [6, 7]),
               dict(jsonrpc="2.0", method="IQuotes.MarkAsync", params=[8]),
               request(1, "IQuotes.TotalAsync", dict(units=7, cents=3))])
    batch = wire.receive()
    require(isinstance(batch, list) and len(batch) == 2, batch)
    require(all("result" in item and "id" in item for item in batch), batch)
    require({item["id"]: item["result"] for item in batch} == {"1": 42, 1: 21}, batch)
    caps = dict(extensions=["streams/1"], maxActiveStreams=2, maxItemBytes=1024, window=1)
    attempted = request(15, "IMath.Double", {}, _meta=dict(streams=dict(
        version=1, call="d:1", inputs=["x"], outputCredit=1)))
    wire.send(attempted)
    denied = wire.receive()
    check((denied["id"], denied["error"]["code"]), (15, -32601))
    wire.send(request(16, "sharplink.capabilities", caps))
    result(16, caps)
    wire.send([attempted])
    denied, = wire.receive()
    check((denied["id"], denied["error"]["code"]), (15, -32601))

    descriptor = dict(version=1, call="d:7", inputs=["x"], outputCredit=1)
    wire.send(request(17, "IMath.Double", {}, _meta=dict(streams=descriptor)))
    check(read("accepted"), {"inputCredit": {"x": 1}})
    send("item", slot="x", seq=0, data=3)
    check(read("item"), dict(slot="$out", seq=0, data=6))
    check(read("credit"), dict(slot="x", credit=1))
    wire.send(request(2, "IQuotes.TotalAsync", [6, 7]))
    result(2, 42)
    send("credit", slot="$out", credit=1)
    send("complete", slot="x", count=1)
    check(read("complete"), dict(slot="$out", count=1))
    result(17, dict(call="d:7", count=1))

    descriptor = dict(version=1, call="d:8", inputs=["y", "x"])
    wire.send(request(18, "IMath.Sum", {}, _meta=dict(streams=descriptor)))
    check(read("accepted", "d:8"), {"inputCredit": {"x": 1, "y": 1}})
    send("item", "d:8", slot="y", seq=0, data=22)
    send("complete", "d:8", slot="y", count=1)
    send("item", "d:8", slot="x", seq=0, data=20)
    check(read("credit", "d:8"), dict(slot="x", credit=1))
    send("complete", "d:8", slot="x", count=1)
    result(18, 42)

    wire.send(request(19, "IMath.Reverse", {}))
    opening = wire.receive()
    require(opening.get("method") == "PeerMath.Double", opening)
    check(opening["_meta"]["streams"], dict(version=1, call="l:1", inputs=["x"], outputCredit=1))
    send("accepted", "l:1", inputCredit={"x": 1})
    check(read("item", "l:1"), dict(slot="x", seq=0, data=3))
    check(read("complete", "l:1"), dict(slot="x", count=1))
    send("item", "l:1", slot="$out", seq=0, data=6)
    check(read("credit", "l:1"), dict(slot="$out", credit=1))
    send("complete", "l:1", slot="$out", count=1)
    wire.send(dict(jsonrpc="2.0", id=opening["id"], result=dict(call="l:1", count=1)))
    result(19, 6)

    # Withhold x credit until y has independently completed.
    wire.send(request("sum", "IMath.ReverseSum", {}))
    opening = wire.receive()
    check(opening["method"], "PeerMath.Sum")
    check(opening["_meta"]["streams"], dict(version=1, call="l:2", inputs=["x", "y"]))
    send("accepted", "l:2", inputCredit={"x": 1, "y": 1})
    frames = [wire.receive() for _ in range(3)]
    x, = [frame for frame in frames if frame["params"]["slot"] == "x"]
    frames.remove(x)

    def expected(event, slot, **fields):
        return dict(jsonrpc="2.0", method="$/stream/" + event, params=dict(call="l:2", slot=slot, **fields))

    check(x, expected("item", "x", seq=0, data=12))
    check(frames, [expected("item", "y", seq=0, data=22), expected("complete", "y", count=1)])
    send("credit", "l:2", slot="x", credit=1)
    second = read("item", "l:2")
    check(second, dict(slot="x", seq=1, data=8))
    check(read("complete", "l:2"), dict(slot="x", count=2))
    total = x["params"]["data"] + second["data"] + frames[0]["params"]["data"]
    wire.send(dict(jsonrpc="2.0", id=opening["id"], result=total))
    result("sum", 42)

    def cancelled(reply, identifier):
        check(reply["jsonrpc"], "2.0")
        require("method" not in reply, reply)
        require(reply.get("id") == identifier and "result" not in reply, reply)
        check(reply["error"]["code"], -32001)
        check(reply["error"]["data"]["code"], "Cancelled")

    def drain(call):
        # A terminal reply can precede physical disposal. Only the probe may remain.
        identifier = "drain-" + call
        wire.send(request(identifier, "IMath.WaitForDrainAsync", {}))
        result(identifier, 1)

    # Cancel before reading accepted. It may already be in flight.
    duplex = dict(version=1, call="d:9", inputs=["x"], outputCredit=1)
    wire.send(request(21, "IMath.Double", {}, _meta=dict(streams=duplex)))
    send("cancel", "d:9")
    reply = wire.receive()
    if reply.get("method") == "$/stream/accepted":
        check(reply, dict(jsonrpc="2.0", method="$/stream/accepted",
                          params=dict(call="d:9", inputCredit={"x": 1})))
        reply = wire.receive()
    cancelled(reply, 21)
    drain("d:9")

    # The first output exhausted its credit. Leave a second input waiting for output.
    duplex = dict(version=1, call="d:10", inputs=["x"], outputCredit=1)
    wire.send(request(22, "IMath.Double", {}, _meta=dict(streams=duplex)))
    check(read("accepted", "d:10"), {"inputCredit": {"x": 1}})
    send("item", "d:10", slot="x", seq=0, data=3)
    check(read("item", "d:10"), dict(slot="$out", seq=0, data=6))
    check(read("credit", "d:10"), dict(slot="x", credit=1))
    send("item", "d:10", slot="x", seq=1, data=4)
    send("complete", "d:10", slot="x", count=2)
    wire.send(request("parallel", "IQuotes.TotalAsync", [6, 7]))
    result("parallel", 42)
    wire.send(dict(jsonrpc="2.0", method="$/cancelRequest", params={"id": 22}))
    cancelled(wire.receive(), 22)
    send("credit", "d:10", slot="$out", credit=1)
    drain("d:10")

    for identifier, call in (("paired", "d:11"), ("stop", "d:12"), ("cancel", "d:13"), ("race", "d:14")):
        descriptor = dict(version=1, call=call, inputs=["y", "x"], outputCredit=1)
        wire.send(request(identifier, "IMath.Subtract", {}, _meta=dict(streams=descriptor)))
        check(read("accepted", call), {"inputCredit": {"x": 1, "y": 1}})
        send("item", call, slot="y", seq=0, data=4)
        send("item", call, slot="x", seq=0, data=10)
        check(read("item", call), dict(slot="$out", seq=0, data=6))

        # Both inputs advance while the consumer holds the only output credit.
        check(read("credit", call), dict(slot="x", credit=1))
        send("item", call, slot="x", seq=1, data=2)
        check(read("credit", call), dict(slot="y", credit=1))
        send("item", call, slot="y", seq=1, data=7)
        if identifier != "stop":
            send("complete", call, slot="y", count=2)
        wire.send(request("quote", "IQuotes.TotalAsync", [6, 7]))
        result("quote", 42)
        send("credit", call, slot="$out", credit=1)
        check(read("item", call), dict(slot="$out", seq=1, data=-5))
        check(read("credit", call), dict(slot="x", credit=1))

        if identifier == "cancel":
            send("cancel", call)
            cancelled(wire.receive(), identifier)
            send("complete", call, slot="x", count=2)
            drain(call)
            continue
        send("complete", call, slot="x", count=2)
        if identifier == "stop":
            check(read("stop", call), dict(slot="y"))
        if identifier == "race":
            # A cancellation immediately after the last half-close may lose to success.
            send("cancel", call)
        terminal = wire.receive()
        if identifier == "race" and "error" in terminal:
            cancelled(terminal, identifier)
            drain(call)
            continue
        check(terminal, dict(jsonrpc="2.0", method="$/stream/complete",
                             params=dict(call=call, slot="$out", count=2)))
        result(identifier, dict(call=call, count=2))

    # No trailing terminal response can be mistaken for a later call.
    wire.send(request(20, "IQuotes.TotalAsync", [6, 7]))
    result(20, 42)


def run(command, framed, scenario=exercise):
    mode = "--stdio-content-length" if framed else "--stdio"
    env = dict(os.environ, SHARPLINK_STDIO_TOKEN=os.environ["SHARPLINK_SAMPLE_TOKEN"])
    with subprocess.Popen([*command, mode], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env) as server:
        try:
            scenario(Stdio(server, framed))
            if not server.stdin.closed:
                server.stdin.close()
            if server.wait(timeout=10) or server.stdout.read(1):
                raise RuntimeError("Unexpected trailing data or gateway failure")
        finally:
            if server.poll() is None:
                server.kill()
    print("Python", mode, scenario.__name__, "streams/1 passed")


if __name__ == "__main__":
    for framed in (False, True):
        run(sys.argv[1:], framed, replay_double)
        run(sys.argv[1:], framed)
