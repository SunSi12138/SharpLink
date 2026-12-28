#!/usr/bin/env python3
"""Install deterministic probes in a disposable source copy. Never run on a shipping build."""

from pathlib import Path
import argparse


def insert(source, anchor, addition):
    if source.count(anchor) != 1:
        raise ValueError(f"Expected a unique anchor: {anchor!r}")
    pos = source.index(anchor)
    return source[:pos] + addition + source[pos:]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, required=True, help="Disposable SharpLink checkout")
    root = parser.parse_args().root.resolve()
    pending = root / "src/SharpLink.Runtime/Pending"
    table = pending / "OutboundPendingTable.cs"
    pool = pending / "OutboundPendingTable.Pools.cs"
    producers = pending / "OutboundPendingTable.InputProducers.cs"
    tests = root / "test/SharpLink.UnitTests/Runtime/PendingProducerGenerationProbe.cs"
    body, calls, inputs = (file.read_text() for file in (table, pool, producers))
    if tests.exists() or "PauseProducerProbe" in body:
        raise ValueError("Use an uninstrumented checkout")
    body = insert(body, "    public bool Contains(long id)", """    [ThreadStatic] internal static Action<object?>? ProducerProbePause;
    [ThreadStatic] internal static Action? ProducerProbeDetached;
    private static bool PauseProducerProbe(object? observed)
    {
        ProducerProbePause?.Invoke(observed);
        return false;
    }

""")
    # Both arms have captured the slot and have not yet read its ID.
    if "public bool MatchesSlot(" in calls:
        calls = insert(calls, "                Volatile.Read(ref _id) == id &&",
                       "                !PauseProducerProbe(this) &&\n")
    else:
        body = insert(body, "        return call is not null && call.Id == id;",
                      "        PauseProducerProbe(call);\n")
    start = body.index("    public CancellationToken GetProducerCancellationToken(")
    end = body.index("    public bool TryGetProducerDeadline(", start)
    token = body[start:end]
    if "lock (call.CompletionGate)" in token:
        token = insert(token, "            lock (call.CompletionGate)",
                       "            PauseProducerProbe(call);\n")
    else:
        token = insert(token, "        if (call is null || call.Id != id)",
                       "        PauseProducerProbe(call);\n")
    body = body[:start] + token + body[end:]
    # First detach the previously observed slot, then resume the terminal
    # owner immediately before the in-gate slot read, preserving operand order.
    start = inputs.index("    internal PendingInputProducer? RetainInputProducer(")
    end = inputs.index("    internal void ReleaseInputProducer(", start)
    retain = insert(inputs[start:end], "        lock (call.CompletionGate)",
                    "        ProducerProbeDetached?.Invoke();\n")
    retain = insert(retain, "!ReferenceEquals(Volatile.Read(ref slot), call)",
                    "PauseProducerProbe(call) || ")
    inputs = inputs[:start] + retain + inputs[end:]
    probe = Path(__file__).with_name(tests.name).read_bytes()
    for path, text in ((table, body), (pool, calls), (producers, inputs)):
        path.write_text(text)
    tests.write_bytes(probe)


if __name__ == "__main__":
    main()
