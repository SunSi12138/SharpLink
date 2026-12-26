"""Replay synthetic smoke windows without launching the workload."""
import unittest

from summarize import plan, summarize


def smoke(label, witness):
    size = plan([label])[label]
    sample = dict(sample=0, operations=4, latencyTicks=[1, 3, 2, 4], elapsedTicks=16,
                  operationsPerSecond=250000, logicalMiBPerSecond=250000 * size / (1 << 20),
                  p50Us=2, p99Us=4, allocatedBefore=10, allocatedAfter=18,
                  allocatedBytesPerOperation=2, collections=[0, 0, 0], witness=witness)
    case = dict(id=label, logicalBytes=size, warmup=2, samples=[sample],
                sharpPackBytes=size if label.startswith("sharppack/") else None)
    return dict(schemaVersion=1, mode="smoke", concurrency=1, runtimeProfile="Balanced",
                allocationScope="process-managed", compressionProfile="zstd-rfc8878-w23-checksum/v1",
                filters=[label], cases=[case], frequency=1_000_000)


class ReplayTests(unittest.TestCase):
    quiet = dict(attempts=0, inputBytes=0, decoded=0, decodedInputBytes=0)
    attempted = dict(quiet, attempts=4, inputBytes=32800)
    decoded = dict(quiet, decoded=4, decodedInputBytes=160)

    def test_compression_and_fallback(self):
        for label, client, server in (("zstd/bytes-8k", self.attempted, self.decoded),
                                      ("zstd/random-8k", self.attempted, self.quiet),
                                      ("zstd/int", self.quiet, self.quiet),
                                      ("off/bytes-8k", self.quiet, self.quiet)):
            data = smoke("rpc/tcp/" + label, dict(client=client, server=server))
            self.assertEqual(list(summarize(data))[0][-3:], ["2", "4", "2"])
            for wrong in (None, dict(client=client, server=dict(server, decoded=1)),
                          dict(client=dict(client, inputBytes=-1), server=server)):
                data["cases"][0]["samples"][0]["witness"] = wrong
                with self.subTest(label=label, wrong=wrong), self.assertRaises(ValueError):
                    list(summarize(data))

    def test_spill_and_codec(self):
        data = smoke("transport/sharedmemory-64k/bytes-256k", dict(partialReads=4))
        self.assertEqual(len(list(summarize(data))), 1)
        data["cases"][0]["samples"][0]["witness"]["partialReads"] = 3
        with self.assertRaises(ValueError):
            list(summarize(data))
        data = smoke("sharppack/decode/order-8k", None)
        self.assertEqual(len(list(summarize(data))), 1)
        data["cases"][0]["sharpPackBytes"] = 8191
        with self.assertRaises(ValueError):
            list(summarize(data))


if __name__ == "__main__":
    unittest.main()
