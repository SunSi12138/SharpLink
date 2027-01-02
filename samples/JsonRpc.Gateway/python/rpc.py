"""Single-reader JSON-RPC client for an injected blocking JSON transport."""
import json
import math
from collections import deque
from collections.abc import Sequence
from itertools import count


class RpcError(Exception):
    def __init__(self, error):
        super().__init__(error["message"])
        self.code = error["code"]
        self.data = error.get("data")


class _ItemParams(dict):
    """Keep the measured size out of the JSON properties."""
    __slots__ = ("item_bytes",)


def encode_json(value):
    return json.dumps(value, allow_nan=False).encode("utf-8")


def _member_span(text, start, name):
    # The parsed object contains this key. Follow json.loads and use the last
    # matching member, skipping entire sibling values (including nested objects).
    decoder = json.JSONDecoder()
    span = None
    while True:
        key, end = decoder.raw_decode(text, text.index('"', start))
        start = text.index(":", end) + 1
        while text[start].isspace():
            start += 1
        _, end = decoder.raw_decode(text, start)
        if key == name:
            span = start, end
        while text[end].isspace():
            end += 1
        if text[end] == "}":
            return span
        start = end + 1


def decode_message(payload):
    text = payload.decode("utf-8")
    message = json.loads(text)
    if not isinstance(message, dict) or message.get("method") != "$/stream/item":
        return message
    params = message.get("params")
    if not isinstance(params, dict) or "data" not in params:
        return message

    start, _ = _member_span(text, 0, "params")
    start, end = _member_span(text, start, "data")
    message["params"] = _ItemParams(params)
    message["params"].item_bytes = len(text[start:end].encode("utf-8"))
    return message


def _check_finite(item):
    # json.loads accepts NaN and can overflow a numeric token to infinity.
    # Check only the selected values, without converting arbitrary integers to float.
    pending = [item]
    while pending:
        value = pending.pop()
        if isinstance(value, dict):
            pending.extend(value.values())
        elif isinstance(value, list):
            pending.extend(value)
        elif isinstance(value, float) and not math.isfinite(value):
            raise ValueError("Non-finite number in stream item")


def _message(method, params):
    return {"jsonrpc": "2.0", "method": method, "params": params}


def _result(reply, expected):
    if reply.get("jsonrpc") != "2.0" or reply.get("id") != expected:
        raise ValueError("Unexpected JSON-RPC response")
    if ("result" in reply) == ("error" in reply):
        raise ValueError("Expected exactly one result or error")
    if "error" in reply:
        raise RpcError(reply["error"])
    return reply["result"]


def http_call(post, method, params):
    return _result(post(dict(_message(method, params), id=1)), 1)


class Pending:
    def __init__(self, client, request_id):
        self.client = client
        self.id = request_id
        self.reply = None

    def cancel(self):
        if self.reply is None:
            self.client.notify("$/cancelRequest", {"id": self.id})

    def wait(self):
        while self.reply is None:
            self.client.read()
        return self.reply

    def result(self):
        return _result(self.wait(), self.id)


class Stream(Pending):
    """A one-item window in each direction. Each named input is a finite sequence."""
    def __init__(self, client, request_id, descriptor, inputs):
        super().__init__(client, request_id)
        self.call = descriptor["call"]
        self.inputs = inputs
        self.slots = descriptor["inputs"]
        self.positions = dict.fromkeys(self.slots, 0)
        self.accepted = False
        self.output = "outputCredit" in descriptor
        self.credit = self.output
        self.queue = deque()
        self.received = 0
        self.closed = False
        self.cancelling = False
        self.failure = None
        # Reject bad finite inputs before sending the opening request.
        for slot in self.slots:
            for value in self.input(slot, 0):
                self.check_upload(value)

    def input(self, slot, sent):
        values = self.inputs.get(slot)
        if not isinstance(values, Sequence) or isinstance(values, (str, bytes)):
            raise TypeError("Expected a finite input sequence")
        if len(values) < sent:
            raise ValueError("Stream input shorter than its sent prefix")
        return values

    def cancel(self):
        if self.reply is None and not self.cancelling:
            self.cancelling = True
            self.send("cancel")

    def send(self, event, **params):
        self.client.notify("$/stream/" + event, dict(call=self.call, **params))

    def check_upload(self, item):
        encode = getattr(self.client.transport, "encode_json", encode_json)
        self.check_size(len(encode(item)))

    def check_size(self, size):
        if size > self.client.limits["maxItemBytes"]:
            raise BufferError("Stream item exceeds negotiated size")

    def produce(self, slot):
        # A final credit can cross a half-close. Never restart a stopped input.
        if self.cancelling or slot not in self.positions:
            return
        seq = self.positions[slot]
        values = self.input(slot, seq)
        if seq < len(values):
            item = values[seq]
            self.check_upload(item)  # The caller may have mutated a later item while waiting for credit.
            yield "item", dict(slot=slot, seq=seq, data=item)
            seq += 1
            self.positions[slot] = seq
        # A synchronous send callback can also change the sequence or replace the slot.
        if seq == len(self.input(slot, seq)):
            yield "complete", dict(slot=slot, count=seq)
            del self.positions[slot]

    def responses(self, method, params):
        try:
            yield from self.frame(method, params)
        except Exception as error:
            # A nested unary can own the reader. Drain this stream's terminal before
            # raising its local validation error in the stream's waiter.
            self.failure = error
            self.cancel()

    def frame(self, method, params):
        if method == "$/stream/accepted":
            credits = params["inputCredit"]
            if self.accepted or credits != dict.fromkeys(self.slots, 1):
                raise ValueError("Unexpected stream acceptance")
            self.accepted = True
            for slot in self.slots:
                yield from self.produce(slot)
            return
        if not self.accepted:
            raise ValueError("Stream frame before acceptance")
        slot = params["slot"]
        if slot in self.slots:
            if method == "$/stream/credit" and params["credit"] == 1:
                yield from self.produce(slot)
            elif method == "$/stream/stop":
                self.positions.pop(slot, None)
            else:
                raise ValueError("Unexpected input control")
            return
        if slot != "$out" or not self.output or self.closed:
            raise ValueError("Unexpected stream slot")
        if method == "$/stream/item":
            if not self.credit or params["seq"] != self.received:
                raise ValueError("Unexpected stream credit or sequence")
            item = params["data"]
            if isinstance(params, _ItemParams):
                self.check_size(params.item_bytes)
                _check_finite(item)
            else:
                # Injected transports returning plain dicts have no original token.
                text = json.dumps(item, separators=(",", ":"), ensure_ascii=False, allow_nan=False)
                self.check_size(len(text.encode("utf-8")))
            self.queue.append(item)
            self.received += 1
            self.credit = False
        elif method == "$/stream/complete" and params == dict(call=self.call, slot=slot, count=self.received):
            self.closed = True
        else:
            raise ValueError("Unexpected output control or count")

    def result(self):
        reply = self.wait()
        if self.failure is not None:
            raise self.failure
        value = _result(reply, self.id)
        if not self.accepted or self.positions:
            raise ValueError("Premature stream result")
        if self.output and (not self.closed or value != dict(call=self.call, count=self.received)):
            raise ValueError("Expected matching output completion and final response")
        return value

    def release(self):
        self.client.streams.pop(self.call, None)
        self.client.pending.pop(self.id, None)


class RpcClient:
    """Use one thread. Waiting for any reply also dispatches callbacks and stream frames."""
    def __init__(self, transport, max_buffered=64):
        self.transport = transport
        self.max_buffered = max_buffered
        self.ids = count(1)
        self.calls = count(1)
        self.limits = None
        self.pending = {}
        self.streams = {}
        self.handlers = {}
        self.failed_notifications = 0

    def on(self, method, handler, *, after_reply=None):
        self.handlers[method] = handler, after_reply

    def notify(self, method, params):
        self.transport.send(_message(method, params))

    def start(self, method, params):
        pending = Pending(self, next(self.ids))
        self.transport.send(dict(_message(method, params), id=pending.id))
        self.pending[pending.id] = pending
        return pending

    def call(self, method, params):
        return self.start(method, params).result()

    def negotiate(self):
        if self.limits is None:
            offer = dict(maxActiveStreams=min(2, self.max_buffered), maxItemBytes=1024, window=1)
            limits = self.call("sharplink.capabilities", dict(extensions=["streams/1"], **offer))
            if limits["extensions"] != ["streams/1"] or not all(
                    type(limits[k]) is int and 0 < limits[k] <= v for k, v in offer.items()):
                raise ValueError("Unexpected streams/1 capabilities")
            self.limits = limits
        return self.limits

    def stream_descriptor(self, inputs=(), output=True):
        if len(self.streams) >= self.negotiate()["maxActiveStreams"]:
            raise BufferError("Too many active streams")
        descriptor = dict(version=1, call=f"d:{next(self.calls)}", inputs=list(inputs))
        if output:
            descriptor["outputCredit"] = 1
        return descriptor

    def _open(self, method, params, inputs, output):
        descriptor = self.stream_descriptor(inputs, output)
        opening = Stream(self, next(self.ids), descriptor, inputs)
        # Register before a callback's nested reader can consume accepted and the first item.
        self.pending[opening.id] = self.streams[opening.call] = opening
        try:
            self.transport.send(dict(_message(method, params), id=opening.id, _meta=dict(streams=descriptor)))
        except Exception:
            opening.release()
            raise
        return opening

    def read(self):
        """Process one message even when no local request is waiting for a result."""
        message = self.transport.receive()
        if message.get("jsonrpc") != "2.0":
            raise ValueError("Expected JSON-RPC 2.0")
        if "method" not in message:
            pending = self.pending.pop(message["id"])
            pending.reply = message
            return
        method = message["method"]
        params = message.get("params", {})
        if "id" in message:
            after_reply = None
            reply = {"jsonrpc": "2.0", "id": message["id"]}
            if method not in self.handlers:
                reply["error"] = {"code": -32601, "message": "Method not found"}
            else:
                try:
                    handler, after_reply = self.handlers[method]
                    reply["result"] = handler(params)
                except Exception:
                    reply["error"] = {"code": -32603, "message": "Callback failed"}
            self.transport.send(reply)
            # Finish this callback before allowing it to cancel its parent.
            if "result" in reply and after_reply:
                after_reply()
        elif method.startswith("$/stream/"):
            opening = self.streams.get(params["call"])
            # A success can beat a consumer's cancel. Still process stop and
            # complete, but never restart an input or replace a local failure.
            if opening is not None and opening.reply is None and opening.failure is None:
                # Write outside validation. A failed transport may already have sent bytes.
                for event, fields in opening.responses(method, params):
                    opening.send(event, **fields)
        elif method in self.handlers:
            try:
                self.handlers[method][0](params)
            except Exception:
                # A notification has no response and does not own the waiting RPC.
                self.failed_notifications += 1

    def upload(self, method, params, inputs):
        opening = self._open(method, params, inputs, output=False)
        try:
            return opening.result()
        finally:
            opening.release()

    def stream(self, method, params, inputs=None):
        opening = self._open(method, params, inputs or {}, output=True)
        try:
            while True:
                while not opening.queue and opening.reply is None:
                    self.read()
                if not opening.queue:
                    opening.result()
                    return
                yield opening.queue.popleft()
                if not opening.closed and not opening.cancelling and opening.reply is None:
                    opening.send("credit", slot="$out", credit=1)
                    opening.credit = True
        except GeneratorExit:
            opening.cancel()
            try:
                opening.result()
            except RpcError as error:
                if error.code != -32001:
                    raise
            raise
        finally:
            opening.release()
