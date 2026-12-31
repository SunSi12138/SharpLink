"""Run with python3 client.py while the sample gateway is listening."""
from secrets import randbelow

from quotes import call, check_cancellation, check_http, check_stream_and_callback, request
from receipts import check_receipts, check_review
from rpc import RpcClient, http_call
from streams import exercise as exercise_duplex
from wire import post, require, websocket

marker = 1 + randbelow(1_000_000_000)
check_http(marker)
check_receipts(lambda method, params: http_call(post, method, params))
print("Python HTTP passed (Int64/UInt64 receipts, auth, total, notification, batch, schema, errors)")

with websocket() as ws:
    require(call(ws, "IQuotes.TotalAsync", [3, 250], 6) == 750, "Wrong total")
    ws.send(request("IQuotes.MarkAsync", {"marker": marker + 1}))
    observed = call(ws, "IQuotes.WaitForMarkAsync", [marker + 1], 7)
    require(observed == marker + 1, "Notification not applied")
    peer = RpcClient(ws)
    check_stream_and_callback(peer, discount=lambda subtotal: subtotal // 2)
    check_cancellation(peer)
    check_receipts(peer.call)
    check_review(peer)

with websocket() as ws:
    exercise_duplex(ws)

print("Python WebSocket passed (Int64/UInt64 receipts, DTO callback and stream, credit, admission, cancellation, duplex)")
