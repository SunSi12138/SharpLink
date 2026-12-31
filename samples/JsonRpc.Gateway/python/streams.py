"""Exercise streams/1 in both directions. Pass the gateway executable and arguments."""
import os
import subprocess
import sys

from stdio import Stdio


def request(identifier, method, params, **extra):
    return dict(jsonrpc="2.0", id=identifier, method=method, params=params, **extra)


def exercise(wire):
    def send(event, call="d:7", **params):
        wire.send(dict(jsonrpc="2.0", method="$/stream/" + event, params=dict(call=call, **params)))

    def read(event, call="d:7"):
        message = wire.receive()
        assert message.get("method") == "$/stream/" + event and "id" not in message, message
        params = message["params"]
        assert params.pop("call") == call
        return params

    def result(identifier, expected):
        message = wire.receive()
        assert message == dict(jsonrpc="2.0", id=identifier, result=expected), message

    wire.send([])
    assert wire.receive()["error"]["code"] == -32600
    wire.send([request("1", "IQuotes.TotalAsync", [6, 7]),
               dict(jsonrpc="2.0", method="IQuotes.MarkAsync", params=[8]),
               request(1, "IQuotes.TotalAsync", dict(units=7, cents=3))])
    batch = wire.receive()
    assert isinstance(batch, list) and len(batch) == 2, batch
    assert all("result" in item and "id" in item for item in batch), batch
    assert {item["id"]: item["result"] for item in batch} == {"1": 42, 1: 21}, batch
    caps = dict(extensions=["streams/1"], maxActiveStreams=2, maxItemBytes=1024, window=1)
    wire.send(request(16, "sharplink.capabilities", caps))
    result(16, caps)

    descriptor = dict(version=1, call="d:7", inputs=["x"], outputCredit=1)
    wire.send(request(17, "IMath.Double", {}, _meta=dict(streams=descriptor)))
    assert read("accepted") == {"inputCredit": {"x": 1}}
    send("item", slot="x", seq=0, data=3)
    assert read("item") == dict(slot="$out", seq=0, data=6)
    assert read("credit") == dict(slot="x", credit=1)
    wire.send(request(2, "IQuotes.TotalAsync", [6, 7]))
    result(2, 42)
    send("credit", slot="$out", credit=1)
    send("complete", slot="x", count=1)
    assert read("complete") == dict(slot="$out", count=1)
    result(17, dict(call="d:7", count=1))

    descriptor = dict(version=1, call="d:8", inputs=["y", "x"])
    wire.send(request(18, "IMath.Sum", {}, _meta=dict(streams=descriptor)))
    assert read("accepted", "d:8") == {"inputCredit": {"x": 1, "y": 1}}
    send("item", "d:8", slot="y", seq=0, data=22)
    send("complete", "d:8", slot="y", count=1)
    send("item", "d:8", slot="x", seq=0, data=20)
    assert read("credit", "d:8") == dict(slot="x", credit=1)
    send("complete", "d:8", slot="x", count=1)
    result(18, 42)

    wire.send(request(19, "IMath.Reverse", {}))
    opening = wire.receive()
    assert opening.get("method") == "PeerMath.Double", opening
    assert opening["_meta"]["streams"] == dict(version=1, call="l:1", inputs=["x"], outputCredit=1)
    send("accepted", "l:1", inputCredit={"x": 1})
    assert read("item", "l:1") == dict(slot="x", seq=0, data=3)
    assert read("complete", "l:1") == dict(slot="x", count=1)
    send("item", "l:1", slot="$out", seq=0, data=6)
    assert read("credit", "l:1") == dict(slot="$out", credit=1)
    send("complete", "l:1", slot="$out", count=1)
    wire.send(dict(jsonrpc="2.0", id=opening["id"], result=dict(call="l:1", count=1)))
    result(19, 6)


def run(command, framed):
    mode = "--stdio-content-length" if framed else "--stdio"
    env = dict(os.environ, SHARPLINK_STDIO_TOKEN=os.environ["SHARPLINK_SAMPLE_TOKEN"])
    with subprocess.Popen([*command, mode], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env) as server:
        try:
            exercise(Stdio(server, framed))
            server.stdin.close()
            if server.wait(timeout=10) or server.stdout.read(1):
                raise RuntimeError("Unexpected trailing data or gateway failure")
        finally:
            if server.poll() is None:
                server.kill()
    print("Python", mode, "streams/1 passed")


if __name__ == "__main__":
    for framed in (False, True):
        run(sys.argv[1:], framed)
