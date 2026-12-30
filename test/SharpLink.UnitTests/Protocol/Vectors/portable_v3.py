"""Independent Protocol v3 conformance probe. Requires Python 3.9+ and no packages."""

import base64
import datetime as dt
import json
import socket
import struct
import sys
import uuid
from pathlib import Path


def require(condition, message):
    if not condition:
        raise ValueError(message)


def pack(layout, *values):
    return struct.pack("<" + layout, *values)


def i32(n):
    return pack("i", n)


def blob(data):
    return i32(len(data)) + data


def stamp(text):
    # Preserve the optional seventh digit which datetime would truncate.
    require(text.endswith("Z"), "expected UTC")
    whole, _, fraction = text[:-1].partition(".")
    require(len(fraction) <= 7, "invalid timestamp precision")
    delta = dt.datetime.fromisoformat(whole) - dt.datetime.min
    return pack("q", (delta.days * 86400 + delta.seconds) * 10000000 + int(fraction.ljust(7, "0")))


SCALARS = {1: "?", 2: "i", 3: "q", 4: "d", 11: "b", 12: "B", 13: "h", 14: "H",
           15: "I", 16: "Q", 17: "f"}


def encode(types, index, value):
    t = types[index]
    k = t["kind"]
    require(t.get("isPortable", True) and 1 <= k <= 21, "extension type")
    if k in SCALARS:
        return pack(SCALARS[k], value)
    if k == 20:
        return stamp(value)
    if k == 21:
        return uuid.UUID(value).bytes
    if k == 18:
        return encode(types, t["elementTypeIndex"], value)
    if k in (5, 6, 8, 19) and value is None:
        return i32(-1)
    if k == 5:
        data = value.encode()
        return pack("ii", ~len(data), len(value.encode("utf-16-le")) // 2) + data if data else i32(0)
    if k == 6:
        return blob(base64.b64decode(value, validate=True))
    if k == 8:
        return i32(len(value)) + b"".join(encode(types, t["elementTypeIndex"], item) for item in value)
    if k == 19:
        return i32(len(value)) + b"".join(encode(types, t["keyTypeIndex"], key) +
                                         encode(types, t["elementTypeIndex"], item)
                                         for key, item in value.items())
    if k == 9:
        element = t["elementTypeIndex"]
        kind = types[element]["kind"]
        if kind == 18:
            kind = types[types[element]["elementTypeIndex"]]["kind"]
        size = struct.calcsize("<" + {**SCALARS, 20: "q", 21: "16s"}[kind])
        align = 4 if size == 16 else size
        if value is None:
            return bytes(size + align)
        return b"\x01" + bytes(align - 1) + encode(types, element, value)
    fields = t["fields"]
    if k == 7:
        if value is None:
            return b"\xff"
        return pack("B", len(fields)) + b"".join(
            encode(types, f["typeIndex"], value[f["name"]]) for f in fields)
    require(k == 10, "expected an argument vector")
    fixed, framed = bytearray(), bytearray()
    for field in fields:
        data = encode(types, field["typeIndex"], value[field["name"]])
        if field.get("isLengthDelimited"):
            framed.extend(blob(data))
        else:
            fixed.extend(data)
    return bytes(fixed + framed)


def varuint(n):
    require(0 <= n <= 0xffffffff, "invalid varuint32")
    if n < 128:
        return bytes([n])
    return bytes([128 | (n & 127)]) + varuint(n >> 7)


def short(data):
    return varuint(len(data)) + data


def identity(p):
    return pack("qQQ", int(p["contractId"]), int(p["hashHigh"]), int(p["hashLow"]))


def registered_fingerprint_only():
    return bytes([255]) * 16 + pack("q", 2**63 - 1)


def target(p):
    if "registration" not in p:
        return bytes(24)
    return uuid.UUID(p["registration"]).bytes_le + pack("q", int(p["publication"]))


def route(p):
    return (int(p["generation"]) << 24) | p["slotIndex"]


def methods(p):
    return b"".join(pack("qQ", int(m["methodId"]), int(m["signatureHash"])) for m in p["methods"])


def ack(p):
    return (pack("q", p["status"]) + identity(p) +
            b"".join(uuid.UUID(p[key]).bytes_le for key in ("server", "registryEpoch", "physicalSession")) +
            pack("q", int(p["bindingId"])) + target(p) + i32(len(p["routes"])) +
            b"".join(pack("qQ", int(r["methodId"]), route(r)) for r in p["routes"]))


def payload(kind, p):
    if kind in (0, 1):
        limits = pack("iii", p["maxFramePayloadBytes"], p["streamReceiveWindowBytes"],
                      p["connectionReceiveWindowBytes"])
        if kind == 0:
            require(not p["compressionProfiles"] and not p["exposed"], "expected basic offer")
            body = (pack("HQQ", p["minorVersion"], int(p["supportedCapabilities"]),
                         int(p["requiredCapabilities"])) + limits +
                    pack("Q?B", int(p["responseCompressionPreferenceGeneration"]),
                         p["allowResponseCompression"], 0) + short(bytes.fromhex(p["authenticationHex"])))
            if p["desired"]:
                body += pack("HH", len(p["desired"]), 0)
                for d in p["desired"]:
                    body += identity(d) + target(d) + pack("?H", d["required"], len(d["methods"])) + methods(d)
            return body
        require(p["compressionProfile"] is None, "expected uncompressed reply")
        body = pack("HQ", p["minorVersion"], int(p["negotiatedCapabilities"])) + limits + b"\0"
        if p["bindings"]:
            body += pack("H", len(p["bindings"])) + b"".join(ack(b) for b in p["bindings"])
        return body
    if kind == 13:
        return (pack("qi", int(p["generation"]), len(p["contracts"])) +
                b"".join(identity(c) for c in p["contracts"]))
    if kind == 244:
        if p.get("requireRegisteredFingerprint"):
            require(not p["methods"] and "registration" not in p, "invalid strict bind")
            return identity(p) + registered_fingerprint_only()
        return identity(p) + target(p) + methods(p)
    if kind == 245:
        return ack(p)
    if kind == 246:
        return pack("q", int(p["bindingId"]))
    if kind == 6:
        return pack("B", p["reason"])
    data = b""
    if kind == 4:
        data = pack("Q", route(p))
    if kind == 10:
        data = pack("Q", int(p["lastAcceptedRequestId"]))
    if "streamId" in p:
        data += pack("H", p["streamId"])
    if "credit" in p:
        data += pack("I", p["credit"])
    if "timeBudgetTicks" in p:
        data += pack("q", int(p["timeBudgetTicks"]))
    if "metadata" in p:
        data += blob(varuint(len(p["metadata"])) + b"".join(
            short(h["key"].encode()) + short(h["value"].encode()) for h in p["metadata"]))
    if "message" in p:
        data += pack("HH", p["code"], p["detailCode"]) + short(p["message"].encode())
    if "int32" in p:
        data += i32(p["int32"])
    return data


def frame(kind, flags, request, data):
    lane = {4: 2, 5: 1, 7: 3, 8: 3, 13: 2, 244: 2, 245: 2, 246: 2}.get(kind, 0)
    return pack("BBBBiQ", 0x8a, kind, flags, lane, len(data), request) + data


def vectors():
    root = Path(__file__).parent
    for name in ("frames", "schema"):
        doc = json.loads((root / (name + "-v3.json")).read_bytes())
        require(doc["format"] == "sharplink.portable." + name + ".v3", "unexpected vector format")
        require(doc["protocolVersion"] == 3 and doc["vectors"], "missing vectors")
        for v in doc["vectors"]:
            if name == "frames":
                data = frame(v["type"], v["flags"], int(v["requestId"]), payload(v["type"], v["payload"]))
                require(data[3] == v["priority"] and len(data) == v["payloadLength"] + 16, v["name"])
            else:
                data = encode(doc["schema"]["types"], v["typeIndex"], v["value"])
            require(data == bytes.fromhex(v["hex"]), f'{v["name"]} produced {data.hex()}')
        print(f'{name}: {len(doc["vectors"])} vectors passed')


def exact(sock, n):
    data = bytearray()
    while len(data) < n:
        chunk = sock.recv(n - len(data))
        require(chunk, "unexpected end of stream")
        data.extend(chunk)
    return bytes(data)


def read(sock, expected, request, limit):
    while True:
        magic, kind, flags, lane, size, seq = struct.unpack("<BBBBiQ", exact(sock, 16))
        require(magic == 0x8a and lane <= 3 and 0 <= size <= limit, "invalid header")
        data = exact(sock, size)
        if kind == 2 and seq == 0 and flags == 0 and len(data) == 8:
            sock.sendall(frame(3, 0, 0, data))
            continue
        require(kind == expected and seq == request and flags == 0,
                f"unexpected frame {kind}, flags={flags}, id={seq}, data={data[:80].hex()}")
        return data


def live(port, schema, high, low, mixed_id):
    """Connect to the loopback test server with a trusted generated contract supplied on stdin."""
    types = schema["types"]
    require(all(t.get("isPortable", True) and 1 <= t["kind"] <= 21 for t in types), "nonportable schema")
    contract = schema["contractId"]
    with socket.create_connection(("127.0.0.1", port), timeout=5) as sock:
        capabilities = 0x2020  # PortableOnly + ContractManifest
        limit = 65536
        offer = pack("HQQiiiQBBB", 0, capabilities, capabilities, limit, 8192, 32768, 0, 0, 0, 0)
        sock.sendall(frame(0, 0, 0, offer))
        response = read(sock, 1, 0, limit)
        minor, selected, limit, stream, connection, compression = struct.unpack("<HQiiiB", response)
        require(minor == 0 and selected == capabilities and not compression, "profile downgrade")
        require(1024 <= limit <= 65536 and 0 < stream <= 8192 and stream <= connection <= 32768, "limits")

        catalog = read(sock, 13, 0, limit)
        generation, count = struct.unpack_from("<qi", catalog)
        require(generation >= 0 and 0 <= count and len(catalog) == 12 + count * 24, "manifest size")
        entries = list(struct.iter_unpack("<qQQ", catalog[12:]))
        require(all(c and (h or l) for c, h, l in entries) and
                all(a[0] < b[0] for a, b in zip(entries, entries[1:])), "manifest identities")
        owner = {c: (h, l) for c, h, l in entries}
        require(owner[contract] == (high, low), "wrong assembly fingerprint")

        # A contract with an extension method cannot obtain a grant, even with a matching fingerprint.
        mixed = pack("qQQ", mixed_id, *owner[mixed_id])
        sock.sendall(frame(244, 0, 1, mixed + bytes(24)))
        rejected = read(sock, 245, 1, limit)
        require(len(rejected) == 116 and rejected[:32] == pack("q", 2) + mixed and
                rejected[80:] == bytes(36), "extension contract should be incompatible")

        key = pack("qQQ", contract, high, low)
        sock.sendall(frame(244, 0, 2, key + registered_fingerprint_only()))
        receipt = read(sock, 245, 2, limit)
        require(receipt[:32] == bytes(8) + key and len(receipt) >= 116, "bind failure")
        require(receipt[32:80] == rejected[32:80] and
                all(any(receipt[i:i+16]) for i in (32, 48, 64, 88)), "invalid bind identities")
        slot, epoch = struct.unpack_from("<II", receipt, 80)
        publication, count = struct.unpack_from("<qi", receipt, 104)
        require(1 <= slot <= 1024 and epoch and publication > 0 and
                0 < count <= 65536 and len(receipt) == 116 + 16 * count, "invalid receipt")
        routes = dict(struct.iter_unpack("<qQ", receipt[116:]))
        slots = {r & 0xffffff for r in routes.values()}
        require(len(slots) == count and 0 not in slots and all(r >> 24 for r in routes.values()) and
                set(routes) == {m["methodId"] for m in schema["methods"]}, "incomplete method routes")

        parcel = {"Name": "A中🍎", "Data": "AP8Q", "Numbers": [11, -12], "Tags": {"a": "茶"},
                  "Rank": 2, "Limit": 7}
        values = {"UpdateAsync": ({"parcel": parcel, "delta": 35}, dict(parcel, Limit=42)),
                  "TimestampAsync": ({"value": "1970-01-01T00:00:00.0000001Z"}, "1970-01-01T00:00:00.0000001Z"),
                  "UuidAsync": ({"value": "00112233-4455-6677-8899-aabbccddeeff"}, "00112233-4455-6677-8899-aabbccddeeff")}
        for n, method in enumerate(schema["methods"]):
            request = 2 * n + 1
            args, expected = values[method["name"]]
            data = pack("Q", routes[method["methodId"]]) + encode(types, method["requestTypeIndex"], args)
            sock.sendall(frame(4, 128, request, data))
            reply = read(sock, 5, request, limit)
            wanted = encode(types, method["responseTypeIndex"], expected)
            require(reply == wanted, f'{method["name"]}: expected {wanted.hex()}, got {reply.hex()}')
        sock.sendall(frame(246, 0, 0, receipt[80:88]))
        print(f"native: {len(routes)} calls passed")


if __name__ == "__main__":
    vectors()
    if len(sys.argv) > 1:
        live(int(sys.argv[1]), json.load(sys.stdin.buffer), *map(int, sys.argv[2:]))
