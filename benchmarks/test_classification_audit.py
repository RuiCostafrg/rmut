import hashlib
import unittest

from classification_audit import compare_builds


class ClassificationAuditTests(unittest.TestCase):
    def setUp(self):
        self.changed = hashlib.sha256(b"Message.cs").hexdigest().upper()
        self.stable = "A" * 64
        self.shape = "B" * 64
        self.inputs = (f"Classification input 0 {self.stable} {'C'*64}\n"
                       f"Classification input 1 {self.changed} {'D'*64}\n"
                       f"Exception message shape 1 {self.shape}\n")
        self.edits = (f"Classification evidence {self.stable} {'E'*64} compiled 100.000\n"
                      f"Classification evidence {self.stable} {'F'*64} CS0161,CS0177 20.000\n")
        self.seed = self.inputs + self.edits
        self.current = (self.seed.replace("D"*64, "0"*64)
                        + f"Classification evidence {self.changed} {'1'*64} compiled 50.000\n")

    def test_only_unchanged_files_contribute_to_projected_savings(self):
        self.assertEqual(compare_builds(self.seed, self.current, "Message.cs"),
                         dict(unchanged_edits=2, rejected=1, selected_edits=1,
                              unchanged_request_seconds=0.12))

    def test_rejects_missing_duplicate_or_mismatched_evidence(self):
        for bad in [self.seed.replace("CS0161,CS0177", "CS0161"),
                    self.seed.replace("compiled", "unknown"), self.seed + self.edits,
                    self.seed.replace(self.shape, "3"*64), self.seed.replace("C"*64, "2"*64),
                    self.seed.replace("E"*64, "4"*64), self.inputs, self.current]:
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                compare_builds(bad, self.current, "Message.cs")
