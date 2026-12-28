"""JSON-RPC 2.0 requests, stream control and reverse calls."""
from wire import post, require


def request(method, params, call_id=None):
    message = {"jsonrpc": "2.0", "method": method, "params": params}
    if call_id is not None:
        message["id"] = call_id
    return message


def result(reply, call_id):
    require(reply.get("jsonrpc") == "2.0" and reply.get("id") == call_id and "result" in reply, reply)
    return reply["result"]


def error(reply, call_id, number, name):
    failure = reply["error"]
    require(reply["id"] == call_id and failure["code"] == number and failure["data"]["code"] == name, reply)
    return failure["data"]["detailCode"]


def check_http(marker):
    total = request("IQuotes.TotalAsync", {"cents": 250, "units": 3}, 1)
    error(post(total, 401, authenticated=False), None, -32005, "AuthenticationRejected")
    require(result(post(total), 1) == 750, "Wrong total")
    mark = request("IQuotes.MarkAsync", [marker])
    require(post(mark, 204) is None, "Notification unexpectedly returned a body")
    batch = post([request("IQuotes.WaitForMarkAsync", [marker], 2), mark,
                  request("sharplink.schema.list", {}, 3)])
    require(len(batch) == 2, batch)
    replies = {message["id"]: message for message in batch}
    require(result(replies[2], 2) == marker and "IQuotes" in result(replies[3], 3), batch)
    error(post(request("IQuotes.TotalAsync", [-1, 0], 4)), 4, -32602, "InvalidArgument")
    error(post(request("IQuotes.Missing", [], 5)), 5, -32601, "Unimplemented")


def call(ws, method, params, call_id):
    ws.send(request(method, params, call_id))
    return result(ws.receive(), call_id)


def callback(ws, method):
    message = ws.receive()
    require(message.get("method") == method and message["id"].startswith("s:"), message)
    return message


def answer(ws, message, value):
    ws.send({"jsonrpc": "2.0", "id": message["id"], "result": value})


def check_stream_and_callback(ws, discount):
    stream = call(ws, "IQuotes.WatchAsync", {"start": 110, "count": 3}, 10)["streamId"]
    for seq in range(3):
        item = ws.receive()
        require(item == request("$/stream/item", {"streamId": stream, "seq": seq, "data": 110 + seq}), item)
        if seq == 0:
            # No more credit yet. Leave both admission slots occupied until the HTTP probe returns.
            ws.send(request("IQuotes.DiscountAsync", [750], 11))
            reverse = callback(ws, "Client.Discount")
            busy = post(request("IQuotes.TotalAsync", [1, 1], 12))
            require(error(busy, 12, -32004, "ResourceExhausted") == 3, busy)
            answer(ws, reverse, discount(reverse["params"]["subtotal"]))
            require(result(ws.receive(), 11) == 375, "Wrong callback result")
        if seq < 2:
            ws.send(request("$/stream/credit", {"streamId": stream, "credit": 1}))
    complete = ws.receive()
    require(complete == request("$/stream/complete", {"streamId": stream, "count": 3}), complete)


def check_cancellation(ws):
    stream = call(ws, "IQuotes.WatchAsync", [200, 10], 20)["streamId"]
    require(ws.receive() == request("$/stream/item", {"streamId": stream, "seq": 0, "data": 200}),
            "Missing first quote")
    ws.send(request("$/stream/cancel", {"streamId": stream}))
    terminal = ws.receive()
    params = terminal["params"]
    require(terminal["method"] == "$/stream/complete" and params["streamId"] == stream
            and params["count"] == 1 and params["error"]["code"] == -32001, terminal)

    ws.send(request("IQuotes.WaitAsync", [], 21))
    answer(ws, callback(ws, "Client.Ready"), True)
    ws.send(request("$/cancelRequest", {"id": 21}))
    error(ws.receive(), 21, -32001, "Cancelled")
    require(call(ws, "IQuotes.TotalAsync", [6, 7], 22) == 42, "Session did not recover")
