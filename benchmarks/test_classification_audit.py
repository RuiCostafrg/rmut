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
        self.probe = f"Probe evidence {self.stable} {'8'*64} CS0019,CS0173 45.000\n"
        self.seed = self.inputs + self.edits + self.probe
        self.current = (self.seed.replace("D"*64, "0"*64)
                        + "Classification seed fingerprint reconstructed.\n"
                        + f"Classification evidence {self.changed} {'1'*64} compiled 50.000\n")

    def test_project_hits_need_both_project_witnesses_and_successful_compilations(self):
        key = f"{self.stable} {'2'*64}"
        witness = f"Verified project {key}\n"
        evidence = f"Classification evidence {key} compiled 50.000\n"
        seed = self.seed + witness + evidence
        fresh = self.current + witness + evidence
        edited = self.current.replace(self.edits.splitlines()[0], f"Reused compilation {self.stable} {'E'*64}")
        edited += f"Reused project {key}\n"
        self.assertEqual(compare_builds(seed, edited, "Message.cs", fresh)["reused_projects"], 1)
        for marker in (witness, evidence):
            for left, right in ((seed.replace(marker, ""), fresh), (seed, fresh.replace(marker, ""))):
                with self.assertRaises(ValueError):
                    compare_builds(left, edited, "Message.cs", right)

    def test_only_unchanged_files_contribute_to_projected_savings(self):
        self.assertEqual(compare_builds(self.seed, self.current, "Message.cs"),
                         dict(reused_probes=0, reused_projects=0, reused_compilations=0, reused_rejections=0, compiled_edit_seconds=0.1, rejected_edit_seconds=0.02,
                              compiled_probe_seconds=0, rejected_probe_seconds=0.045,
                              unchanged_probes=1, rejected_probes=1, probe_seconds=0.045,
                              unchanged_edits=2, rejected=1, selected_edits=1,
                              unchanged_request_seconds=0.12))

    def test_rejects_missing_duplicate_or_mismatched_evidence(self):
        for bad in [self.seed.replace("CS0161,CS0177", "CS0161"),
                    self.seed.replace("compiled", "unknown"), self.seed + self.edits,
                    self.seed.replace(self.shape, "3"*64), self.seed.replace("C"*64, "2"*64),
                    self.seed.replace("E"*64, "4"*64), self.inputs, self.current]:
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                compare_builds(bad, self.current, "Message.cs")


    def test_requires_matching_probe_sources_diagnostics_and_dependency_guard(self):
        marker = "Classification seed fingerprint reconstructed."
        for bad in [self.current.replace(marker, ""), self.current + marker,
                    self.current.replace(self.probe, ""), self.current + self.probe,
                    self.current.replace("8"*64, "9"*64), self.current.replace("CS0019,CS0173", "CS0019")]:
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                compare_builds(self.seed, bad, "Message.cs")

    def test_reuse_needs_success_in_seed_and_fresh_build(self):
        hit = f"Reused compilation {self.stable} {'E'*64}"
        edited = self.current.replace(self.edits.splitlines()[0], hit)
        result = compare_builds(self.seed, edited, "Message.cs", self.current)
        self.assertEqual(result["reused_compilations"], 1)
        self.assertEqual(result["unchanged_request_seconds"], 0.02)
        for fresh in (None, self.current.replace("compiled", "CS1001"), self.seed):
            with self.assertRaises(ValueError):
                compare_builds(self.seed, edited, "Message.cs", fresh)
        for bad in (edited + hit, edited.replace(hit, hit.replace(self.stable, self.changed)),
                    edited.replace(hit, hit.replace("E"*64, "F"*64))):
            with self.assertRaises(ValueError):
                compare_builds(self.seed, bad, "Message.cs", self.current)

    def test_reused_error_requires_every_code_from_both_independent_builds(self):
        hit = f"Reused compilation {self.stable} {'E'*64}"
        failure = f"Reused rejection {self.stable} {'F'*64} CS0161,CS0177"
        edited = self.current.replace(self.edits, f"{hit}\n{failure}\n")
        result = compare_builds(self.seed, edited, "Message.cs", self.current)
        self.assertEqual(result["reused_rejections"], 1)
        for bad in (edited + failure, edited.replace(",CS0177", ""), edited.replace("CS0161,CS0177", "compiled")):
            with self.assertRaises(ValueError):
                compare_builds(self.seed, bad, "Message.cs", self.current)
        for seed, fresh in ((self.seed.replace(",CS0177", ""), self.current),
                            (self.seed, self.current.replace(",CS0177", ""))):
            with self.assertRaises(ValueError):
                compare_builds(seed, edited, "Message.cs", fresh)

    def test_strict_hits_require_unique_matching_fresh_evidence(self):
        hit = f"Reused compilation {self.stable} {'E'*64}"
        marker = f"Reused strict {self.stable} {'8'*64} CS0019,CS0173"
        edited = self.current.replace(self.edits.splitlines()[0], hit) + marker + "\n"
        self.assertEqual(compare_builds(self.seed, edited, "Message.cs", self.current)["reused_probes"], 1)
        for bad in (edited + marker, edited.replace(marker, marker.replace(",CS0173", ""))):
            with self.assertRaises(ValueError):
                compare_builds(self.seed, bad, "Message.cs", self.current)
        for fresh in (self.current.replace(self.probe, ""), self.current.replace(",CS0173", "")):
            with self.assertRaises(ValueError):
                compare_builds(self.seed, edited, "Message.cs", fresh)
