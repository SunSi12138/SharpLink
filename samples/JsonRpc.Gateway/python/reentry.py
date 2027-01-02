"""Exercise the blocking client's nested reader with a fixed duplex frame order."""
import json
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


def control(event, **params):
    return dict(jsonrpc="2.0", method="$/stream/" + event, params=dict(call="d:1", **params))


CAPS = dict(extensions=["streams/1"], maxActiveStreams=2, maxItemBytes=1024, window=1)
OVERSIZED = "x" * CAPS["maxItemBytes"]


def exercise_input_failure():
    sent = []
    peer = RpcClient(SimpleNamespace(send=sent.append, receive=lambda: dict(jsonrpc="2.0", id=1, result=CAPS)))
    try:
        peer.upload("IMath.Sum", {}, {"x": [1, OVERSIZED], "y": []})
        raise AssertionError("Oversized second item was accepted")
    except BufferError as error:
        check(str(error), "Stream item exceeds negotiated size")
    check(peer.pending, {})
    check(peer.streams, {})
    check([m["method"] for m in sent], ["sharplink.capabilities"])


def exercise_mutation(after, mutate, reason, completed=True):
    credit = control("credit", slot="x", credit=1)
    incoming = [
        dict(jsonrpc="2.0", id=1, result=CAPS),
        control("accepted", inputCredit={"x": 1, "y": 1}), credit, credit,
        dict(jsonrpc="2.0", id=2, error=dict(code=-32001, message="Cancelled")),
        dict(jsonrpc="2.0", id=3, result=42)
    ]
    sent = []
    inputs = {"x": [1, 2], "y": []}

    def send(message):
        sent.append(message)
        if message["method"] == "$/stream/" + after:
            mutate(inputs)

    peer = RpcClient(SimpleNamespace(send=send, receive=lambda: incoming.pop(0)))
    try:
        peer.upload("IMath.Sum", {}, inputs)
        raise AssertionError("Invalid mutation was accepted")
    except reason as error:
        if reason is BufferError:
            check(str(error), "Stream item exceeds negotiated size")
    expected = [control("item", slot="x", seq=0, data=1)]
    if completed:
        expected.append(control("complete", slot="y", count=0))
    check(sent[2:], expected + [control("cancel")])
    check(peer.pending, {})
    check(peer.streams, {})
    check(len(incoming), 1)
    check(peer.call("IQuotes.TotalAsync", [6, 7]), 42)


def exercise_write_failure(event):
    incoming = [dict(jsonrpc="2.0", id=1, result=CAPS), control("accepted", inputCredit={"x": 1})]
    sent = []
    failure = BufferError("socket write failed")

    def send(message):
        sent.append(message)
        if message["method"] == "$/stream/" + event:
            raise failure

    peer = RpcClient(SimpleNamespace(send=send, receive=lambda: incoming.pop(0)))
    try:
        peer.upload("IMath.Sum", {}, {"x": [1]})
        raise AssertionError("Upload write failure was swallowed")
    except BufferError as error:
        if error is not failure:
            raise
    expected = [control("item", slot="x", seq=0, data=1)]
    if event == "complete":
        expected.append(control("complete", slot="x", count=1))
    check(sent[2:], expected)
    check(peer.pending, {})
    check(peer.streams, {})


def exercise_final_item():
    done = control("complete", slot="$out", count=1)
    success = dict(jsonrpc="2.0", id=2, result=dict(call="d:1", count=1))
    cancelled = dict(jsonrpc="2.0", id=2, error=dict(code=-32001, message="Cancelled"))
    for tail in ([done, success], [cancelled], [success]):
        incoming = [
            dict(jsonrpc="2.0", id=1, result=CAPS),
            control("accepted", inputCredit={"x": 1}),
            control("item", slot="$out", seq=0, data=110),
            control("credit", slot="x", credit=1), control("stop", slot="x"),
            *tail, dict(jsonrpc="2.0", id=3, result=42),
        ]
        sent = []
        peer = RpcClient(SimpleNamespace(send=sent.append, receive=lambda: incoming.pop(0)))
        output = peer.stream("IMath.Double", {}, {"x": [55, 56]})
        check(next(output), 110)
        try:
            output.close()
            if tail == [success]:
                raise AssertionError("Accepted a success without an output completion")
        except ValueError as error:
            if tail != [success]:
                raise
            check(str(error), "Expected matching output completion and final response")
        check(sent[2:], [control("item", slot="x", seq=0, data=55), control("cancel")])
        check(peer.pending, {})
        check(peer.streams, {})
        check(peer.call("IQuotes.TotalAsync", [6, 7]), 42)
        check(incoming, [])


def exercise_idle_close():
    from io import BytesIO
    from wire import Peer

    def frame(body):
        return bytes((0x81, len(body))) + body

    notice = frame(b'{"jsonrpc":"2.0","method":"Client.Accepted"}')
    ack = bytes((0x88, 2, 3, 232))
    stream = BytesIO(notice + notice + ack)
    check(Peer(None, stream).receive(closing=True), None)
    check(stream.read(), b"")
    duplicate = frame(b'{"jsonrpc":"2.0","id":1,"result":42}')
    try:
        Peer(None, BytesIO(duplicate + ack)).receive(closing=True)
        raise AssertionError("Accepted a second result while closing")
    except RuntimeError as error:
        check(str(error), "Expected a notification or WebSocket close")


def exercise_failed_notice():
    notice = dict(jsonrpc="2.0", method="Client.Accepted", params=dict(cents=375))
    incoming = [
        notice, dict(jsonrpc="2.0", id=1, result=42),
        dict(jsonrpc="2.0", id=2, result=CAPS), control("accepted", inputCredit={}),
        notice, control("item", slot="$out", seq=0, data=110),
        control("complete", slot="$out", count=1),
        dict(jsonrpc="2.0", id=3, result=dict(call="d:1", count=1)),
        dict(jsonrpc="2.0", id=4, result=43),
    ]
    sent, observed = [], []

    def fail(params):
        observed.append(params["cents"])
        raise ValueError("Display unavailable")

    peer = RpcClient(SimpleNamespace(send=sent.append, receive=lambda: incoming.pop(0)))
    peer.on("Client.Accepted", fail)
    check(peer.call("IQuotes.TotalAsync", [6, 7]), 42)
    check(list(peer.stream("IQuotes.WatchAsync", [110, 1])), [110])
    check(peer.call("IQuotes.TotalAsync", [1, 43]), 43)
    check(observed, [375, 375])
    check(peer.failed_notifications, 2)
    check([m["method"] for m in sent], ["IQuotes.TotalAsync", "sharplink.capabilities",
                                        "IQuotes.WatchAsync", "$/stream/credit", "IQuotes.TotalAsync"])
    check(peer.pending, {})
    check(peer.streams, {})
    check(incoming, [])


def exercise_wire_item(mode, raw, failure=None):
    from io import BytesIO
    from wire import Peer

    def frame(body):
        data = body.encode("utf-8")
        if mode == "ws":
            size = len(data)
            length = bytes([size]) if size < 126 else b"\x7e" + size.to_bytes(2, "big")
            return b"\x81" + length + data
        if mode == "framed":
            return f"Content-Length: {len(data)}\r\n\r\n".encode("ascii") + data
        return data + b"\n"

    # Keep the original data token. Re-encoding would hide whitespace and escapes.
    item = ('{"jsonrpc":"2.0","extra":{"params":{"data":1}},"params":'
            '{"call":"d:1","slot":"$out","seq":0,"data": ' + raw + ' },'
            '"method":"$/stream/item"}')
    messages = [
        json.dumps(dict(jsonrpc="2.0", id=1, result=CAPS)),
        json.dumps(control("accepted", inputCredit={})), item,
    ]
    # A success can race the local cancellation for a non-finite item.
    if failure is not BufferError:
        messages += [json.dumps(control("complete", slot="$out", count=1)),
                     json.dumps(dict(jsonrpc="2.0", id=2, result=dict(call="d:1", count=1)))]
    else:
        messages.append(json.dumps(dict(jsonrpc="2.0", id=2, error=dict(code=-32001, message="Cancelled"))))
    messages.append(json.dumps(dict(jsonrpc="2.0", id=3, result=42)))
    reader = BytesIO(b"".join(map(frame, messages)))
    wire = Peer(None, reader) if mode == "ws" else Stdio(SimpleNamespace(stdout=reader, stdin=None), mode == "framed")
    sent = []
    peer = RpcClient(SimpleNamespace(send=sent.append, receive=wire.receive))
    output = peer.stream("Batch.Read", {})
    if failure is None:
        check(list(output), [json.loads(raw)])
        check(sent[2:], [control("credit", slot="$out", credit=1)])
    else:
        try:
            item = next(output)
        except failure as error:
            if failure is BufferError:
                check(str(error), "Stream item exceeds negotiated size")
        else:
            raise AssertionError(f"Delivered invalid wire item {item!r} over {mode}")
        check(sent[2:], [control("cancel")])
    check(peer.pending, {})
    check(peer.streams, {})
    check(peer.call("IQuotes.TotalAsync", [6, 7]), 42)
    check(peer.pending, {})
    check(peer.streams, {})
    check(reader.read(), b"")


def exercise_selected_data():
    from rpc import decode_message

    # The selected value and its original byte count must always agree, including
    # when equivalent member names have different spellings in the input.
    for body, token in [
        (r'{"params":{"data":1,"d\u0061ta": [ "价", 2 ] }}', '[ "价", 2 ]'),
        (r'{"params":{"data":12345}, "p\u0061rams":{"data":0}}', '0'),
        (r'{"params":null, "params":{"data":"\u0061","more":{"data":42}}}', r'"\u0061"'),
    ]:
        raw = '{"jsonrpc":"2.0","method":"$/stream/item",' + body[1:]
        params = decode_message(raw.encode("utf-8"))["params"]
        check(params["data"], json.loads(token))
        check(params.item_bytes, len(token.encode("utf-8")))


def exercise_upload_size():
    from io import BytesIO
    from wire import Peer

    # Stdio emits UTF-8 directly. The WebSocket sender uses ASCII escapes.
    incoming = [dict(jsonrpc="2.0", id=1, result=CAPS), control("accepted", inputCredit={"rows": 1}),
                dict(jsonrpc="2.0", id=2, result=42)]
    text = "é" * 300
    output = BytesIO()
    wire = Stdio(SimpleNamespace(stdout=None, stdin=output), False)
    wire.receive = lambda: incoming.pop(0)
    check(RpcClient(wire).upload("Batch.Write", {}, {"rows": [text]}), 42)
    check(output.getvalue().splitlines()[2].count("é".encode()), 300)
    check(incoming, [])
    ws = Peer(None, None)
    sent = []
    ws.send = sent.append
    ws.receive = lambda: dict(jsonrpc="2.0", id=1, result=CAPS)
    try:
        RpcClient(ws).upload("Batch.Write", {}, {"rows": [text]})
        raise AssertionError("Upload ignored ASCII escape expansion")
    except BufferError as error:
        check(str(error), "Stream item exceeds negotiated size")
    check([m["method"] for m in sent], ["sharplink.capabilities"])

    # The same 180 booleans occupy 901 bytes in a compact response and 1080
    # in our default upload encoding. Reject the latter before opening.
    sent = []
    peer = RpcClient(SimpleNamespace(send=sent.append, receive=lambda: dict(jsonrpc="2.0", id=1, result=CAPS)))
    try:
        peer.upload("Batch.Write", {}, {"rows": [[True] * 180]})
        raise AssertionError("Upload ignored its own encoding")
    except BufferError as error:
        check(str(error), "Stream item exceeds negotiated size")
    check([m["method"] for m in sent], ["sharplink.capabilities"])
    check(peer.pending, {})
    check(peer.streams, {})


if __name__ == "__main__":
    exercise_selected_data()
    exercise_failed_notice()
    exercise_upload_size()
    for mode in ("ws", "framed", "ndjson"):
        exercise_wire_item(mode, json.dumps([True] * 180, separators=(",", ":")))
        exercise_wire_item(mode, json.dumps([True] * 180), BufferError)
        exercise_wire_item(mode, '"' + "é" * 511 + '"')
        exercise_wire_item(mode, '"' + "é" * 512 + '"', BufferError)
        exercise_wire_item(mode, '"' + r"\u0061" * 171 + '"', BufferError)
        exercise_wire_item(mode, "9" * CAPS["maxItemBytes"])
        exercise_wire_item(mode, r'{"n":1e400,"\u006e":[12.34,1e308,"NaN"]}')
        for raw in ("1e400", '{"n":-1e500}', "[NaN]", "Infinity", "-Infinity", r'{"n":1,"\u006e":[NaN]}'):
            exercise_wire_item(mode, raw, ValueError)
    exercise_idle_close()
    exercise_final_item()
    exercise_input_failure()
    exercise_mutation("item", lambda inputs: inputs.update(x=[1, OVERSIZED]), BufferError)
    exercise_mutation("item", lambda inputs: inputs["x"].clear(), ValueError, completed=False)
    exercise_mutation("complete", lambda inputs: inputs["x"].clear(), ValueError)
    exercise_mutation("complete", lambda inputs: inputs.update(x={}), TypeError)
    exercise_mutation("complete", lambda inputs: inputs.pop("x"), TypeError)
    exercise_write_failure("item")
    exercise_write_failure("complete")
    exercise(framed=False)
    exercise(framed=True)
    print("Python nested stream opening passed")
