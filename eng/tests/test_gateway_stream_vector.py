"""Keep both stdio clients' input in lockstep with the RFC-523 example."""

from pathlib import Path
import unittest


ROOT = Path(__file__).resolve().parents[2]


class GatewayStreamVectorTests(unittest.TestCase):
    def test_first_duplex_vector_matches_the_nine_documented_messages(self):
        rfc = ROOT / "doc/rfc/5.0/RFC-523-jsonrpc-streams.md"
        sample = ROOT / "samples/JsonRpc.Gateway/double.jsonl"
        _, opening, rest = rfc.read_text(encoding="utf-8").partition("```jsonl\n")
        messages, closing, _ = rest.partition("\n```")
        self.assertTrue(opening and closing)
        self.assertEqual(len(messages.splitlines()), 9)
        self.assertEqual(sample.read_text(encoding="utf-8"), messages + "\n")


if __name__ == "__main__":
    unittest.main()
