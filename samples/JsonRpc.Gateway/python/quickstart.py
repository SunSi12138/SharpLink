from secrets import randbelow

from rpc import RpcClient, RpcError, http_call
from wire import post, require, websocket

total = http_call(post, "IQuotes.TotalAsync", {"units": 3, "cents": 250})
require(total == 750, total)
with websocket() as ws:
    peer = RpcClient(ws)
    marker = randbelow(1_000_000_000) + 1
    peer.notify("IQuotes.MarkAsync", [marker])
    require(peer.call("IQuotes.WaitForMarkAsync", [marker]) == marker, "Missing mark")
    peer.on("Client.Discount", lambda args: args["subtotal"] // 2)
    prices = list(peer.stream("IQuotes.WatchAsync", [110, 3]))
    require(prices == [110, 111, 112], prices)
    discounted = peer.call("IQuotes.DiscountAsync", [total])
    require(discounted == 375, discounted)
    waiting = peer.start("IQuotes.WaitAsync", [])
    peer.on("Client.Ready", lambda _: None, after_reply=waiting.cancel)
    try:
        waiting.result()
        raise RuntimeError("Expected cancellation")
    except RpcError as error:
        require(error.code == -32001 and error.data["code"] == "Cancelled", error)
    print("Python quotes", prices, "discounted total", discounted)
