"""Single-reader JSON-RPC client for an injected blocking JSON transport."""
from collections import deque
from itertools import count


class RpcError(Exception):
    def __init__(self, error):
        super().__init__(error["message"])
        self.code = error["code"]
        self.data = error.get("data")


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

    def result(self):
        while self.reply is None:
            self.client._read()
        return _result(self.reply, self.id)


class RpcClient:
    """Use one thread. Waiting for any reply also dispatches callbacks and stream frames."""
    def __init__(self, transport, max_buffered=64):
        self.transport = transport
        self.max_buffered = max_buffered
        self.ids = count(1)
        self.pending = {}
        self.streams = {}
        self.handlers = {}

    def on(self, method, handler):
        self.handlers[method] = handler

    def notify(self, method, params):
        self.transport.send(_message(method, params))

    def start(self, method, params):
        pending = Pending(self, next(self.ids))
        self.transport.send(dict(_message(method, params), id=pending.id))
        self.pending[pending.id] = pending
        return pending

    def call(self, method, params):
        return self.start(method, params).result()

    def _read(self):
        message = self.transport.receive()
        if message.get("jsonrpc") != "2.0":
            raise ValueError("Expected JSON-RPC 2.0")
        if "method" not in message:
            self.pending.pop(message["id"]).reply = message
            return
        method = message["method"]
        params = message.get("params", {})
        if "id" in message:
            reply = {"jsonrpc": "2.0", "id": message["id"]}
            if method not in self.handlers:
                reply["error"] = {"code": -32601, "message": "Method not found"}
            else:
                try:
                    reply["result"] = self.handlers[method](params)
                except Exception:
                    reply["error"] = {"code": -32603, "message": "Callback failed"}
            self.transport.send(reply)
        elif method in ("$/stream/item", "$/stream/complete"):
            queue = self.streams[params["streamId"]]
            if len(queue) >= self.max_buffered:
                raise BufferError("Too many unread stream messages")
            queue.append((method, params))
        elif method in self.handlers:
            self.handlers[method](params)

    def stream(self, method, params):
        stream_id = self.call(method, params)["streamId"]
        queue = self.streams[stream_id] = deque()
        received = 0
        complete = False
        try:
            while True:
                while not queue:
                    self._read()
                kind, frame = queue.popleft()
                if kind == "$/stream/complete":
                    complete = True
                    if frame["count"] != received:
                        raise ValueError("Unexpected stream count")
                    if "error" in frame:
                        raise RpcError(frame["error"])
                    return
                if frame["seq"] != received:
                    raise ValueError("Unexpected stream sequence")
                received += 1
                yield frame["data"]
                self.notify("$/stream/credit", {"streamId": stream_id, "credit": 1})
        finally:
            try:
                if not complete:
                    self.notify("$/stream/cancel", {"streamId": stream_id})
                    while True:
                        if not queue:
                            self._read()
                        elif queue.popleft()[0] == "$/stream/complete":
                            break
            finally:
                del self.streams[stream_id]
