from rpc import RpcClient
from wire import require, websocket

with websocket("/rpc/peer") as ws:
    peer = RpcClient(ws)
    accepted = []
    peer.on("Client.Discount", lambda args: args["subtotal"] // 2)
    peer.on("Client.Accepted", lambda args: accepted.append(args["cents"]))
    peer.read()
    peer.read()
    require(accepted == [375], accepted)
    print("Python confirmed discount", accepted[0])
