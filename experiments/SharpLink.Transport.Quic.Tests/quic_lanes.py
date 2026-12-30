"""Single- versus four-stream QUIC controls on dedicated connections."""

ARMS = ("quic-split", "quic-lanes")


def require(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def order(rounds):
    return [list(ARMS if i % 2 == 0 else reversed(ARMS)) for i in range(rounds)]


def topology(data, transport, sessions):
    require(transport in ARMS, "lanes requires dedicated QUIC sessions")
    batches = data.get("laneBatches")
    if transport == "quic-split":
        require(batches is None, "single-stream session reported lane traffic")
    else:
        require(isinstance(batches, list) and len(batches) == sessions and
                all(isinstance(b, dict) and isinstance(b.get("id"), str) for b in batches) and
                {b["id"] for b in batches} == set(data["sessionIds"]), "wrong lane batch session IDs")
        for direction, indices in (("sent", (0, 2, 3)), ("received", (0, 1, 3))):
            for entry in batches:
                values = entry.get(direction)
                require(isinstance(values, list) and len(values) == 4 and
                        all(type(n) is int and n >= 0 for n in values) and sum(values) > 0,
                        f"invalid {direction} lane counts")
            require(all(any(b[direction][i] > 0 for b in batches) for i in indices),
                    f"missing {direction} lane traffic for mixed RPC")
    return dict(dialAttempts=sessions, streamsOpened=sessions * (4 if transport == "quic-lanes" else 1),
                mapping=None, workers=None, initial=None)


def check_results(rows, plan):
    require(plan and len(plan) % 2 == 0 and plan == order(len(plan)), "unbalanced lane comparison")
    for name in ("probeSha256", "transportSha256", "cipherSuite", "physicalConnections", "concurrency"):
        require(len({row[name] for row in rows}) == 1, f"{name} changed across lane comparison")
    for row in rows:
        sessions = row["pool"]["sessions"]
        streams = sessions * (4 if row["arm"] == "quic-lanes" else 1)
        require(row["arm"] == row["transport"] and sessions == row["physicalConnections"] == row["dialAttempts"]
                and row["streamsOpened"] == streams, "lane result does not match its arm")
