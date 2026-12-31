"""Exercise the schema-only TCP hop behind the gateway's --mount mode."""
from rpc import RpcClient, RpcError, http_call
from wire import post, require, websocket

CONTRACT = "JsonRpc.Gateway.IQuotes"
TOTAL = CONTRACT + ".TotalAsync"
WATCH = CONTRACT + ".WatchAsync"
DENIED = CONTRACT + ".MarkAsync"


def expect_denied(call):
    try:
        call(DENIED, [17])
    except RpcError as error:
        require(error.code == -32007, "Expected an authorization denial")
        return
    raise RuntimeError("The mounted service allowed a forbidden method")


def http(method, params):
    return http_call(post, method, params)


anonymous = post({"jsonrpc": "2.0", "id": 1, "method": "sharplink.schema.list"}, 401, False)
require(anonymous["error"]["code"] == -32005, "Anonymous discovery succeeded")
require(http("sharplink.schema.list", {}) == [CONTRACT], "Unexpected mount list")
schema = http("sharplink.schema.get", {"contract": CONTRACT})
require(schema["namespace"] + "." + schema["contractName"] == CONTRACT, "Wrong mounted contract")
require("MarkAsync" in {item["name"] for item in schema["methods"]}, "Missing declared method")
require(http("sharplink.schema.methods", [CONTRACT]) == [TOTAL], "Unexpected HTTP method set")
expect_denied(http)
require(http(TOTAL, {"cents": 250, "units": 3}) == 750, "Unexpected HTTP result")

with websocket() as transport:
    peer = RpcClient(transport)
    require(peer.call("sharplink.schema.methods", [CONTRACT]) == [TOTAL], "Unnegotiated streams exposed")
    peer.negotiate()
    methods = peer.call("sharplink.schema.methods", {"contract": CONTRACT})
    require(methods == [TOTAL, WATCH], "Unexpected WebSocket method set")
    expect_denied(peer.call)
    require(peer.call(TOTAL, [6, 7]) == 42, "Unexpected WebSocket result")
    require(list(peer.stream(WATCH, [110, 3])) == [110, 111, 112], "Unexpected mounted stream")

print("JSONRPC_TCP_MOUNT_OK (authenticated discovery, policy, HTTP, WebSocket, stream credit)")
