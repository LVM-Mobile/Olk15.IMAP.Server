"""Generated metadata only. No Docker Desktop, SSH or mailbox access."""
import collections
import hashlib
from pathlib import Path
import sqlite3
import tempfile
import unittest

from archive_audit import parse, read_ledger, reconcile


class AuditTests(unittest.TestCase):
    def test_counts_repeated_occurrences_and_excludes_retired_rows(self):
        with tempfile.TemporaryDirectory() as root:
            path = Path(root) / "ledger.sqlite"
            db = sqlite3.connect(path)
            db.executescript("CREATE TABLE binding(id, stamp); CREATE TABLE items(digest, active);")
            db.execute("INSERT INTO binding VALUES(1,?)", (hashlib.sha256(b"test").hexdigest().upper(),))
            db.executemany("INSERT INTO items VALUES(?,?)", [(v * 64, int(v != 'E')) for v in "AABDE"])
            db.commit()
            db.close()
            with self.assertRaises(ValueError):
                read_ledger(path, "wrong account")
            ledger = read_ledger(path, "test")
            archive = collections.Counter({x * 64: 1 for x in "abc"})
            report = reconcile(ledger, {"ArchivedRows": 3}, archive)
            self.assertEqual(report["NetGap"], 1)
            self.assertEqual(report["MatchedHashRows"], 2)
            self.assertEqual(report["RepeatedPublishedPayloadRows"], 1)
            self.assertEqual(report["PublishedRowsWithoutMatchingHash"], 2)
            self.assertEqual(report["StoredHashesOutsideLedger"], 1)
            self.assertEqual(report["DistinctPublishedHashesNotSeen"], 1)

    def test_unresolved_candidates_are_not_hash_mismatches(self):
        ledger = collections.Counter({"": 8, "a" * 64: 1})
        report = reconcile(ledger, {"ArchivedRows": 1}, collections.Counter({"a" * 64: 1}))
        self.assertEqual(report["UnresolvedRows"], 8)
        self.assertEqual(report["PublishedRowsWithoutMatchingHash"], 0)
        self.assertEqual(report["RepeatedPublishedPayloadRows"], 0)
        self.assertEqual(ledger[""], 8)

    def test_incomplete_or_wrong_account(self):
        for rows in [["ACCOUNT_MISMATCH"], ["AUDIT_DONE"], ['SUMMARY {"ArchivedRows":1}'], ["HASH invalid 1"]]:
            with self.assertRaises(ValueError):
                parse(rows)

    def test_no_capture_does_not_imply_missing_mail(self):
        stats, archive = parse(['SUMMARY {"ArchivedRows":1}', 'PARTS {"Attachments":0}', 'AUDIT_DONE'])
        report = reconcile(collections.Counter({"a" * 64: 1}), stats, archive)
        self.assertEqual(report["RowsWithoutImapHash"], 1)
        self.assertNotIn("MatchedHashRows", report)
