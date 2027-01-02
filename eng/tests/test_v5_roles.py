"""Negative checks on synthetic RFC-506 process receipts. No measurement data."""
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("roles", Path(__file__).resolve().parents[1] / "perf/v5/roles/replay.py")
roles = importlib.util.module_from_spec(spec)
spec.loader.exec_module(roles)
SHA = "a" * 40


def sample():
    zero = dict.fromkeys(roles.TYPES, 0)
    ready = dict(zero, SharpLinkNodeBuilder=1, SharpLinkRuntimeContextBuilder=1,
                 SharpLinkNode=1, SharpLinkRuntimeContext=1)
    modules = {f"SharpLink.{name}.dll": "a" * 64 for name in ("Client", "Server", "Runtime", "RoleProbe")}
    data = dict(commit=SHA, modules=modules, sessions=[3], rows=[])
    for mode in ("outbound", "bidirectional"):
        for side in ("listener", "dialer"):
            outgoing = side == "dialer"
            inbound = 0 if outgoing and mode == "outbound" else 3
            invoke = 3 if outgoing or mode == "bidirectional" else 0
            ids = dict(sessions=3, ids=3, owners=1, contexts=1, attached=3, sockets=3, transports=3,
                       writers=3, inbound=inbound, dialers=3 if outgoing else 0, invoke=invoke, receive=inbound, active=3)
            live = dict(ready, PeerSession=3, InboundDirection=inbound)
            empty = dict(ticks=10, constructors=ready.copy(), rss=100, handles=4, allocated=100, heap=40, fragmented=5)
            report = dict(port=6000, start=15, finish=30, before=empty, live=dict(empty, ticks=35, rss=124,
                          constructors=live.copy(), allocated=400), identities=ids, requests=0 if outgoing else 3,
                          replies=3 if outgoing else 0, closed=3, joined=3, registered=0, stopped=True, active=0, queued=0)
            data["rows"].append(dict(mode=mode, side=side, count=3, pid=100 + len(data["rows"]), initial=zero.copy(),
                                     frequency=100, cores=2, serverGc=False, runtime="10.0.16", report=report,
                                     after=dict(empty, ticks=50, constructors=live, allocated=500), reachableSessions=0))
    return data


class Replay(unittest.TestCase):
    def reject(self, change):
        data = sample()
        change(data["rows"])
        with self.assertRaises(ValueError):
            roles.replay(roles.dump(data), SHA)

    def test_absolute_measurements(self):
        endpoints = roles.replay(roles.dump(sample()), SHA)["endpoints"]
        self.assertEqual(len(endpoints), 4)
        self.assertEqual(endpoints[1]["heldMinusBefore"]["rss"], 24)
        self.assertEqual(endpoints[3]["intervalSeconds"], .15)

    def test_transient_construction(self):
        for name in ("ReversePeerTransport", "SharpLinkServerBuilder", "SharpLinkClientBuilder",
                     "SharpLinkRuntimeContext", "SharpLinkNodeBuilder", "InboundDirection"):
            with self.subTest(name=name):
                self.reject(lambda rows: rows[1]["report"]["live"]["constructors"].update({name: 3}))
        self.reject(lambda rows: rows[0]["after"]["constructors"].update(PeerSession=4))

    def test_mismatch_or_incomplete_release(self):
        self.reject(lambda rows: rows.pop())
        self.reject(lambda rows: rows[0].update(pid=101))
        self.reject(lambda rows: rows[0]["report"].update(requests=2))
        self.reject(lambda rows: rows[1]["report"].update(joined=2))
        self.reject(lambda rows: rows[2]["report"].update(registered=1))
        self.reject(lambda rows: rows[3]["report"].update(finish=35))
        self.reject(lambda rows: rows[0]["report"]["identities"].update(transports=2))
        self.reject(lambda rows: rows[1]["report"]["identities"].update(contexts=2))
        self.reject(lambda rows: rows[3]["report"]["identities"].update(receive=0))
        self.reject(lambda rows: rows[2]["report"]["live"].update(fragmented=100))
