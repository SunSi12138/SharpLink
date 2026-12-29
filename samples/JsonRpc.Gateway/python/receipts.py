"""Exercise the signed order ID and unsigned quote ID without converting either to a float."""
from rpc import RpcError


def check_receipt(receipt, expected):
    if receipt != expected or any(type(value) is not int for value in receipt.values()):
        raise RuntimeError(f"Unexpected receipt: {receipt!r}")


def check_receipts(invoke):
    order_id, quote_id = -(2**63), 2**64 - 1
    named = invoke("IQuotes.ReceiptAsync", {"quoteId": quote_id, "orderId": order_id})
    check_receipt(named, {"OrderId": order_id, "QuoteId": quote_id})

    order_id, quote_id = 2**63 - 1, 2**53 + 1
    positional = invoke("IQuotes.ReceiptAsync", [order_id, quote_id])
    check_receipt(positional, {"OrderId": order_id, "QuoteId": quote_id})


def check_review(peer):
    original = {"OrderId": -(2**63), "QuoteId": 2**64 - 1}
    revision = {"OrderId": 2**63 - 1, "QuoteId": 2**53 + 1}
    method = "IQuotes.ReviewAsync"

    try:
        next(peer.stream(method, [None]))
        raise RuntimeError("Expected a null argument to be rejected")
    except RpcError as error:
        if error.code != -32602:
            raise

    def revise(params):
        check_receipt(params["receipt"], original)
        return revision

    peer.on("Client.Revise", revise)
    first, second = peer.stream(method, {"receipt": original})
    check_receipt(first, original)
    check_receipt(second, revision)

    # A null callback result fails after one committed item, without delivering an empty DTO.
    peer.on("Client.Revise", lambda _: None)
    items = peer.stream(method, [original])
    check_receipt(next(items), original)
    try:
        next(items)
        raise RuntimeError("A null callback produced an extra receipt")
    except RpcError as error:
        if error.code != -32603 or error.data["code"] != "DataLoss":
            raise
