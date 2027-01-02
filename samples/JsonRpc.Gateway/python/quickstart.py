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
    doubled = list(peer.stream("IMath.Double", {}, {"x": [3, 5, 8]}))
    require(doubled == [6, 10, 16], doubled)
    require(peer.upload("IMath.Sum", {}, {"y": [22], "x": [12, 8]}) == 42, "Unexpected input sum")
    differences = list(peer.stream("IMath.Subtract", {}, {"y": [4, 7], "x": [10, 2]}))
    require(differences == [6, -5], differences)
    require(not peer.streams and not peer.pending, "Stream calls not retired")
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
