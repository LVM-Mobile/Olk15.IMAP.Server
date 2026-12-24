"""Offline diagnostic tests. Only generated files in a private temporary directory."""
import contextlib
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import struct
import subprocess
import tempfile
import unittest

from integration import generate

bridge = Path(__file__).resolve().parent / ".local/inventory-build/Bridge.dll"


def directory(fields):
    body = b"".join(value for _, value in fields)
    table = struct.pack("<III", len(fields), 12 + len(fields) * 8, len(body))
    return table + b"".join(struct.pack("<II", k, len(v)) for k, v in fields) + body


def block_id(number):
    return struct.pack("<II", 3, number).ljust(20, b"\0")


def descriptor(number, cid=b""):
    return directory([(0x1400012c, block_id(number)), (0x1e000140, cid)])


def cache(record, headers=False, html=True, descriptors=(), calendar=False):
    fields = [
        (0x1e000002, f"{record}@secret.test".encode()),
        (0x1f000001, "hidden subject".encode("utf-16le")),
        (0x0300001a, struct.pack("<I", 3)),
        (0x02000001, struct.pack("<H", 0)),
        (0x03000007, b"S" * 20),
        (0x0d000005, b"descriptor"),
    ]
    if html:
        content = html if isinstance(html, str) else "<html>private body</html>"
        fields.append((0x1f00001e, content.encode("utf-16le")))
    else:
        fields.append((0x1f000027, "secret preview".encode("utf-16le")))
    if headers:
        fields.append((0x1e000004, (
            f"From: a@secret.test\rTo: b@secret.test\rMessage-ID: <{record}@secret.test>\r"
            "Date: Tue, 1 Jan 2019 00:00:00 +0000\rSubject: secret\rContent-Type: text/html\r").encode()))
    if calendar:
        fields.append((0x1e000023, b"BEGIN:VCALENDAR\rEND:VCALENDAR"))
    if descriptors:
        sizes = struct.pack("<I", len(descriptors)) + b"".join(struct.pack("<H", len(d)) for d in descriptors)
        fields.append((0x0d000021, sizes + b"".join(descriptors)))
    header = struct.pack("<IIIII", 0xdd0, 0x7f01, 1, record, 3).ljust(40, b"\0")
    return header + directory(fields)



class InventoryTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        (self.root / "Messages").mkdir()
        self.db = sqlite3.connect(self.root / "Outlook.copy.sqlite")
        self.addCleanup(self.db.close)
        self.db.executescript("""
            CREATE TABLE Mail(Record_RecordID INTEGER, Record_AccountUID INTEGER,
                Record_FolderID INTEGER, PathToDataFile TEXT, Message_MessageID TEXT,
                Message_HasAttachment INTEGER DEFAULT 0, Message_TimeSent INTEGER DEFAULT 1546300800,
                Message_PartiallyDownloaded INTEGER DEFAULT 0, Message_SenderAddressList TEXT DEFAULT 'a@secret.test',
                Message_ToRecipientAddressList TEXT DEFAULT 'b@secret.test', Message_CCRecipientAddressList TEXT,
                Message_Hidden INTEGER DEFAULT 0, Message_IsOutgoingMessage INTEGER DEFAULT 0, Message_Size INTEGER);
            CREATE TABLE Folders(Record_RecordID INTEGER, Record_AccountUID INTEGER, Folder_ParentID INTEGER);
            CREATE TABLE Blocks(BlockID BLOB, BlockTag INTEGER, PathToDataFile TEXT);
            CREATE TABLE Mail_OwnedBlocks(Record_RecordID INTEGER, BlockID BLOB, BlockTag INTEGER);
            INSERT INTO Folders VALUES (10,1,-2),(20,2,-2);
        """)

    def invoke(self, *args, fail=False):
        self.db.commit()
        self.db.close()
        return self.scan(*args, fail=fail)

    def scan(self, *args, fail=False):
        result = subprocess.run(["dotnet", bridge, "--inventory-test-data", *args], cwd=self.root,
                                env=dict(os.environ, OLK15_TEST_ROOT=str(self.root)), capture_output=True, timeout=60)
        for marker in (b"secret", b"private body", str(self.root).encode(), b".olk15Message"):
            self.assertNotIn(marker, result.stdout + result.stderr)
        if fail:
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse(result.stdout)
            return
        self.assertEqual(result.returncode, 0, result.stderr)
        report = json.loads(result.stdout)
        self.assertTrue(report["StructureReasonsComplete"])
        for reasons, outcomes in (("SourceUnsupported", "NativeOutcomes"),
                                  ("NoSourceUnsupported", "NoSourceOutcomes"),
                                  ("CalendarFallbackUnsupported", "MissingFileCalendarOutcomes")):
            self.assertNotIn("Unclassified", report[reasons])
            self.assertEqual(sum(report[reasons].values()), report[outcomes].get("UnsupportedStructure", 0))
        return report

    def test_live_snapshot_matches_offline_counts(self):
        self.linked_cache([1], [descriptor(1, b"image@secret.test")])
        expected = self.invoke("1")
        catalog = self.root / "Outlook.sqlite"
        (self.root / "Outlook.copy.sqlite").rename(catalog)
        with contextlib.closing(sqlite3.connect(catalog)) as db:
            db.execute("PRAGMA journal_mode=WAL")
            db.execute("UPDATE Mail SET Message_HasAttachment=1")
            db.commit()
            before = {p.name: p.read_bytes() for p in (catalog, Path(str(catalog) + "-wal"))}
            result = subprocess.run(["dotnet", bridge, "--inventory-live", self.root, "1"],
                                    cwd=self.root, capture_output=True, timeout=90)
            self.assertEqual(result.returncode, 0, result.stderr)
            actual = json.loads(result.stdout)
            self.assertEqual(actual["NativeOutcomes"], expected["NativeOutcomes"])
            self.assertEqual(actual["NoSourceMissingFiles"]["AttachmentFlag"], {"Flagged": 1})
            self.assertEqual(before, {p.name: p.read_bytes() for p in (catalog, Path(str(catalog) + "-wal"))})
            self.assertFalse((self.root / ".local").exists())
            for marker in (b"secret", str(self.root).encode(), b".olk15Message"):
                self.assertNotIn(marker, result.stdout + result.stderr)

    def test_inventory(self):
        for i in range(1, 10):
            path = f"Messages/{i}.olk15Message"
            self.db.execute("INSERT INTO Mail VALUES (?,?,?,?,?,0,1546300800,?,'a@secret.test','b@secret.test',NULL,0,0,1)",
                            (i,1,10,path,f"{i}@secret.test",int(i == 3)))
            if i < 7:
                (self.root / path).write_bytes(cache(i if i != 5 else 42, headers=i == 1, html=i != 4))
        self.db.executescript("""
            UPDATE Mail SET Message_Hidden=1 WHERE Record_RecordID=6;
            UPDATE Mail SET PathToDataFile='Messages/../private.olk15Message' WHERE Record_RecordID=8;
            INSERT INTO Mail SELECT * FROM Mail WHERE Record_RecordID=9;
            INSERT INTO Blocks VALUES (x'AB',0x4D537263,'unlinked');
        """)
        def snapshot():
            return {p.name: hashlib.sha256(p.read_bytes()).digest() for p in self.root.rglob("*") if p.is_file()}
        self.db.commit()
        before = snapshot()
        report = self.invoke()
        self.assertEqual(before, snapshot())
        self.assertEqual(report["NativeOutcomes"], {"NoSource": 8, "Ambiguous": 2})
        self.assertEqual(report["CatalogUnownedSources"], 1)
        self.assertEqual(report["NoSourceOutcomes"], {"VerifiedTransportHeaders": 1, "VerifiedCatalogEnvelope": 1,
                         "Partial": 1, "PreviewOnly": 1, "IdentityMismatch": 1, "UnknownExpectation": 1,
                         "MissingCache": 1, "UnsafePath": 1})
        self.assertEqual(report["CandidateFields"]["SourceReference/20Bytes"], 5)
        self.assertEqual(report["CandidateFields"]["DownloadState/3"], 5)

    def test_shared_block_and_account_selection(self):
        self.db.executescript("""
            INSERT INTO Mail(Record_RecordID,Record_AccountUID,Record_FolderID) VALUES (10,1,10),(20,2,20);
            INSERT INTO Blocks VALUES(x'AA',0x4D537263,'Message Sources/a.olk15MsgSource');
            INSERT INTO Mail_OwnedBlocks VALUES(10,x'AA',0x4D537263),(20,x'AA',0x4D537263);
        """)
        self.db.commit()
        with self.subTest("unspecified"):
            result = subprocess.run(["dotnet", bridge, "--inventory-test-data"], cwd=self.root,
                                    env=dict(os.environ, OLK15_TEST_ROOT=str(self.root)), capture_output=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse(result.stdout)
        self.assertEqual(self.invoke("1")["NativeOutcomes"], {"Ambiguous": 1})

    def test_large_catalog(self):
        self.db.executemany("INSERT INTO Mail(Record_RecordID,Record_AccountUID,Record_FolderID) VALUES (?,1,10)",
                            ((i,) for i in range(1, 65868)))
        report = self.invoke()
        self.assertEqual(report["NoSourceOutcomes"], {"NoCacheLink": 65867})
        self.assertFalse((self.root / ".local").exists())

    def linked_cache(self, numbers, descriptors):
        path = "Messages/1.olk15Message"
        self.db.execute("INSERT INTO Mail(Record_RecordID,Record_AccountUID,Record_FolderID,PathToDataFile,"
                        "Message_MessageID) VALUES (1,1,10,?,'1@secret.test')", (path,))
        (self.root / path).write_bytes(cache(1, headers=True, descriptors=descriptors,
            html='<html><img src="cid:image%40secret.test"></html>'))
        for number in numbers:
            linked = f"Message%20Attachments/{number}.olk15MsgAttachment"
            self.db.execute("INSERT INTO Blocks VALUES (?,0x41747463,?)", (block_id(number), linked))
            self.db.execute("INSERT INTO Mail_OwnedBlocks VALUES (1,?,0x41747463)", (block_id(number),))

    def attachment(self, number, name):
        folder = self.root / "Message Attachments"
        folder.mkdir(exist_ok=True)
        header = struct.pack("<III", 0xdd0, 0x7f01, 2) + block_id(number) + b"cttA" + bytes(4)
        (folder / f"{name}.olk15MsgAttachment").write_bytes(header + b"fixture")

    def test_all_links_checked_after_first_missing(self):
        self.linked_cache([1, 2, 3, 4], [descriptor(1, b"<image@secret.test>"), descriptor(2),
                                         descriptor(3), descriptor(4)])
        self.attachment(2, "2")
        self.attachment(3, "moved")
        self.attachment(4, "copy1")
        self.attachment(4, "copy2")
        report = self.invoke()
        self.assertEqual(report["NoSourceOutcomes"], {"MissingFile": 1})
        audit = report["NoSourceMissingFiles"]
        self.assertEqual(audit["CatalogParts"], {"AbsentFromIndex": 1, "DirectHeaderMatch": 1,
                                             "RelocatedHeaderMatch": 1, "AmbiguousBlock": 1})
        self.assertEqual(audit["CacheAgreement"], {"ExactSet": 1})
        self.assertEqual(audit["MessagesByHtmlReference"], {"Unflagged/All": 1})
        self.assertEqual(audit["References"], {"MatchesOwner": 4})

    def test_alternate_cached_id_cannot_assign_attachment(self):
        self.linked_cache([1], [descriptor(7, b"image@secret.test")])
        self.attachment(7, "other")
        report = self.invoke()
        self.assertEqual(report["NoSourceOutcomes"], {"MissingFile": 1})
        audit = report["NoSourceMissingFiles"]
        self.assertEqual(audit["CacheAgreement"], {"DifferentSet": 1})
        self.assertEqual(audit["References"], {"UnmatchedPresent": 1})
        self.assertEqual(audit["AbsentPartsByHtmlReference"], {"Unconfirmed": 1})

    def test_restore_inline_and_regular_parts(self):
        self.linked_cache([1, 2], [descriptor(1, b"image@secret.test"), descriptor(2)])
        self.db.execute("UPDATE Mail SET Message_HasAttachment=1")
        self.db.commit()
        self.db.close()

        before = self.scan()["NoSourceMissingFiles"]
        self.assertEqual(before["MessagesByHtmlReference"], {"Flagged/Some": 1})
        self.attachment(1, "1")
        inline = self.root / "Message Attachments/1.olk15MsgAttachment"
        inline.write_bytes(inline.read_bytes()[:40] +
            b"Content-Type: image/png\rContent-ID: <image@secret.test>\r"
            b"Content-Disposition: inline; filename=image.png; size=3\r"
            b"Content-Transfer-Encoding: base64\r\rYWJj")
        partial = self.scan()
        self.assertEqual(partial["NoSourceOutcomes"], {"MissingFile": 1})
        self.assertEqual(partial["NoSourceMissingFiles"]["CatalogParts"],
                         {"DirectHeaderMatch": 1, "AbsentFromIndex": 1})
        self.attachment(2, "relocated")
        regular = self.root / "Message Attachments/relocated.olk15MsgAttachment"
        regular.write_bytes(regular.read_bytes()[:40] +
            b"Content-Type: application/octet-stream\r"
            b"Content-Disposition: attachment; filename=test.bin; size=3\r"
            b"Content-Transfer-Encoding: base64\r\rZGVm")
        restored = self.scan()
        self.assertEqual(restored["NoSourceOutcomes"], {"VerifiedTransportHeaders": 1})
        self.assertEqual(restored["Evidence"]["VerifiedWithRelocatedParts"], 1)
        self.assertEqual(restored["Evidence"]["VerifiedCacheParts"], 2)
        self.assertEqual(restored["RecoveryAttempts"], {"NoSource": 1})
        self.assertFalse(restored["NoSourceUnsupported"])

        regular.write_bytes(regular.read_bytes().replace(b"size=3", b"size=5"))
        rejected = self.scan()
        self.assertEqual(rejected["NoSourceOutcomes"], {"InvalidData": 1})
        self.assertEqual(rejected["CachePartFailures"], {"DeclaredLarger": 1})

    def test_invalid_nested_attachment_claims(self):
        malformed = directory([(0x1400012c, block_id(3)), (0x1400012c, block_id(4))])
        self.linked_cache([1, 2, 3, 4], [descriptor(1, b"image@secret.test"), descriptor(1),
                                         malformed, struct.pack("<III", 0xffffffff, 12, 0)])
        audit = self.invoke()["NoSourceMissingFiles"]
        self.assertEqual(audit["References"], {"MatchesOwner": 1, "RepeatedId": 1, "InvalidDescriptor": 2})
        self.assertEqual(audit["CacheAgreement"], {"Inconclusive": 1})
        self.assertEqual(audit["MessagesByHtmlReference"], {"Unflagged/None": 1})

    def test_image_metadata_and_encoded_html(self):
        image = directory([(0x1400012c, block_id(1)), (0x1e000140, b"image@secret.test"),
                           (0x1e00013f, b"image/png"), (0x1f000134, "photo.png".encode("utf-16le"))])
        self.linked_cache([1], [image])
        self.db.commit()
        for markup, kind in [('<img src="cid&#58;image%40secret.test">', "InlineImageCandidate"),
                             ('<a href="cid:image@secret.test">PDF</a>', "Ambiguous"),
                             ('<!-- <img src="cid:image@secret.test"> -->', "Ambiguous")]:
            (self.root / "Messages/1.olk15Message").write_bytes(cache(1, headers=True,
                descriptors=[image], html=f"<html>{markup}</html>"))
            self.assertEqual(self.scan()["NoSourceMissingFiles"]["MissingMessageKinds"], {kind: 1})

    def test_repeated_candidate_is_ambiguous(self):
        self.linked_cache([1, 2], [descriptor(i, b"image@secret.test") for i in [1, 2]])
        audit = self.invoke()["NoSourceMissingFiles"]
        self.assertEqual(audit["MissingPartKinds"], {"Ambiguous": 2})
        self.assertEqual(audit["MessagesByHtmlReference"], {"Unflagged/None": 1})

    def test_regular_attachment_candidate(self):
        item = directory([(0x1400012c, block_id(1)), (0x1e00013f, b"application/pdf"),
                          (0x1f000134, "sample.pdf".encode("utf-16le"))])
        self.linked_cache([1], [item])
        (self.root / "Messages/1.olk15Message").write_bytes(cache(1, headers=True, descriptors=[item]))
        audit = self.invoke()["NoSourceMissingFiles"]
        self.assertEqual(audit["MissingMessageKinds"], {"RegularAttachmentCandidate": 1})

    def test_cache_structure_reasons(self):
        self.linked_cache([1], [descriptor(1)])
        self.db.execute("UPDATE Mail SET Message_HasAttachment=1")
        self.db.commit()
        self.db.close()
        self.attachment(1, "1")
        f = self.root / "Message Attachments/1.olk15MsgAttachment"
        header = f.read_bytes()[:40]
        for kind, disposition, encoding, reason in [
            ("application/pkcs7-mime", "attachment", "8bit", "ProtectedAttachment"),
            ("application/pdf", "attachment", "quoted-printable", "Encoding/QuotedPrintable"),
            ("application/pdf", "attachment", "base64", "MissingFilename"),
            ("application/pdf", "inline", "base64", "InlineWithoutCid"),
            ("image/png", "inline\rContent-ID: <another@secret.test>", "base64", "UnreferencedInline"),
        ]:
            f.write_bytes(header + (f"Content-Type: {kind}\rContent-Disposition: {disposition}\r"
                                    f"Content-Transfer-Encoding: {encoding}\r\rYWJj").encode())
            report = self.scan("1")
            self.assertEqual(report["RecoveryAttempts"], {"NoSource": 1})
            self.assertEqual(report["NoSourceUnsupported"], {"Cache/" + reason: 1})
            self.assertFalse(report["CachePartFailures"])

        for payload, reason in [
            (b"Content-Type: message/rfc822\r\rSubject: secret\r\rhello", "NestedMessage"),
            (b"Content-Type: multipart/mixed; boundary=z\r\r--z\rContent-Type: text/plain\r\rhello\r--z--\r",
             "Multipart"),
        ]:
            f.write_bytes(header + payload)
            report = self.scan("1")
            self.assertEqual(report["NoSourceUnsupported"], {"Cache/" + reason: 1})
        # A header-only detached block has no content object.
        f.write_bytes(header + b"Content-Type: application/pdf\rContent-Disposition: attachment; filename=x\r"
                      b"Content-Transfer-Encoding: base64\r\r")
        report = self.scan("1")
        self.assertEqual(report["NoSourceUnsupported"], {"Cache/MissingContent": 1})

    def test_calendar_fallback_separate_from_source(self):
        self.linked_cache([], [])
        bid = block_id(7)
        self.db.execute("INSERT INTO Blocks VALUES (?,0x4D537263,'Message%20Sources/7.olk15MsgSource')", (bid,))
        self.db.execute("INSERT INTO Mail_OwnedBlocks VALUES (1,?,0x4D537263)", (bid,))
        data = cache(1, headers=True, html="<html><img src='cid:'></html>", calendar=True)
        (self.root / "Messages/1.olk15Message").write_bytes(data)
        report = self.invoke("1")
        self.assertEqual(report["NativeOutcomes"], {"MissingFile": 1})
        self.assertEqual(report["CalendarFallbackUnsupported"], {"Cache/Html/EmptyCid": 1})
        self.assertEqual(report["RecoveryAttempts"], {"Source": 1, "CalendarFallback": 1})
        self.assertFalse(report["NoSourceUnsupported"])

    def native_source(self, record=5):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        with contextlib.closing(sqlite3.connect(self.root / "Outlook.copy.sqlite")) as db:
            generate(db, self.root, native=True)
            db.rollback()  # generate leaves a deletion of record 1 pending
            db.execute("DELETE FROM Mail WHERE Record_RecordID != ?", (record,))
            db.execute("DELETE FROM Folders WHERE Record_AccountUID != 1")
            db.commit()
        return self.root / f"Message Sources/{record}.olk15MsgSource"

    def test_quoted_filename_cannot_supply_size_parameter(self):
        f = self.native_source()
        data = f.read_bytes().replace(b"filename=test.bin", b'filename="test; size=123; end.bin"')
        escaped = data.replace(b"test;", br'test\";')
        for payload, label in [(data, "Equal"), (escaped, "Equal"),
                               (data.replace(b"; size=3", b""), "Absent")]:
            f.write_bytes(payload)
            report = self.scan("1")
            self.assertEqual(report["NativeResourceSizes"], {f"Application/Base64/{label}/None": 1})
            self.assertEqual(report["NativeOutcomes"], {"Eligible": 1})

    def test_detached_body_shape_before_strict_rejection(self):
        f = self.native_source(1)
        prefix = f.read_bytes().split(b"Content-Type:", 1)[0]
        f.write_bytes(prefix + b"Content-Type: multipart/alternative; boundary=z\r\n\r\n"
                      b"--z\r\nContent-Type: text/plain\r\n\r\nhello\r\n--z--\r\n")
        report = self.scan("1")
        self.assertEqual(report["DetachedBodyShapes"], {"Alternative": 1})
        self.assertEqual(report["SourceUnsupported"], {"Strict/BodyMultipart": 1})

    def test_native_structure_reasons_and_shadow(self):
        f = self.native_source()
        data = f.read_bytes()
        prefix = data.split(b"Content-Type:", 1)[0]
        for payload, reason in [
            (data.replace(b"multipart/alternative", b"multipart/secret"), "Native/MultipartSubtype"),
            (prefix + b"Content-Type: application/octet-stream\r\rabc", "Native/NoBody"),
            (prefix + b"Content-Type: message/rfc822\r\rSubject: secret\r\rhello", "Native/NestedMessage"),
            (data.replace(b"<b>A B</b>", b"<img src='cid:%01'><img src='cid:'>"), "Html/CidControl"),
        ]:
            f.write_bytes(payload)
            report = self.scan("1")
            self.assertEqual(report["SourceUnsupported"], {reason: 1})
            self.assertEqual(report["RecoveryAttempts"], {"Source": 1})
            self.assertFalse(report["NativePartFailures"])
        f.write_bytes(data.replace(b"size=3", b"size=7").replace(b"<b>A B</b>", b"<img src='cid:'>"))
        report = self.scan("1")
        self.assertFalse(report["SourceUnsupported"])
        self.assertEqual(report["NativeSizeShadow"], {"Blocked/UnsupportedStructure": 1})

    def test_native_missing_image(self):
        f = self.native_source()
        f.write_bytes(f.read_bytes().replace(b"<b>A B</b>", b'<img src="cid:missing@test">'))
        self.assertEqual(self.invoke("1")["NativeOutcomes"], {"MissingPart": 1})

    def test_size_shadow_never_promotes_or_double_counts(self):
        f = self.native_source()
        data = f.read_bytes()
        for size, reason, bucket, shadow in [
            (3, "Equal", "None", None),
            (2, "DeclaredSmaller", "1-64", "OutsideScope"),
            (6, "DeclaredLarger", "1-64", "NeedsIndependentEvidence"),
            (67, "DeclaredLarger", "1-64", "NeedsIndependentEvidence"),
            (68, "DeclaredLarger", "65-256", "NeedsIndependentEvidence"),
            (65540, "DeclaredLarger", "65537+", "NeedsIndependentEvidence"),
        ]:
            f.write_bytes(data.replace(b"size=3", f"size={size}".encode()))
            report = self.scan("1")
            self.assertEqual(report["Version"], 5)
            self.assertEqual(report["NativeOutcomes"], {"MissingPart" if shadow else "Eligible": 1})
            self.assertEqual(report["NativePartFailures"], {reason: 1} if shadow else {})
            self.assertEqual(report["NativeSizeShadow"], {shadow: 1} if shadow else {})
            self.assertEqual(report["NativeResourceSizes"], {f"Application/Base64/{reason}/{bucket}": 1})
        for param, label in [(b"", "Absent"), (b"; size=broken", "Invalid"),
                             (b"; size=6; size=6", "Invalid")]:
            f.write_bytes(data.replace(b"; size=3", param))
            report = self.scan("1")
            self.assertEqual(report["NativeResourceSizes"], {f"Application/Base64/{label}/None": 1})
            self.assertNotIn("NeedsIndependentEvidence", report["NativeSizeShadow"])
        larger = data.replace(b"size=3", b"size=6")
        extra = larger[larger.index(b"--outer\rContent-Type: application"):].replace(
            b"application/octet-stream", b"secret/custom")
        f.write_bytes(larger.replace(b"--outer--\r", extra))
        report = self.scan("1")
        self.assertEqual(report["NativePartFailures"], {"DeclaredLarger": 1})
        self.assertEqual(report["NativeResourceSizes"], {
            "Application/Base64/DeclaredLarger/1-64": 1, "Other/Base64/DeclaredLarger/1-64": 1})
        f.write_bytes(larger.replace(b"<b>A B</b>", b'<img src="cid:missing@test">'))
        report = self.scan("1")
        self.assertEqual(report["NativeOutcomes"], {"MissingPart": 1})
        self.assertEqual(report["NativePartFailures"], {"DeclaredLarger": 1})
        self.assertEqual(report["NativeSizeShadow"], {"Blocked/InlineReference": 1})

    def test_strict_native_size_precedence(self):
        f = self.native_source()
        data = f.read_bytes()
        extra = data[data.index(b"--outer\rContent-Type: application"):].replace(b"YWJj", b"!!!!")
        for size, second, expected in [(3, False, "Eligible"), (3, True, "InvalidData"),
                                       (2, False, "MissingPart"), (6, False, "MissingPart"),
                                       (6, True, "MissingPart")]:
            case = data.replace(b"size=3", f"size={size}".encode())
            f.write_bytes(case.replace(b"--outer--\r", extra) if second else case)
            result = subprocess.run(["dotnet", bridge, "--check-test-recovery"], cwd=self.root,
                                    env=dict(os.environ, OLK15_TEST_ROOT=str(self.root)),
                                    capture_output=True, timeout=60)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(json.loads(result.stdout), {expected: 1})
        report = self.scan("1")
        self.assertEqual(report["NativeOutcomes"], {"MissingPart": 1})
        self.assertEqual(report["NativeSizeShadow"], {"Blocked/InvalidBase64": 1})

    def test_native_related_root_and_conflicts(self):
        f = self.native_source()
        prefix = f.read_bytes().split(b"Content-Type:", 1)[0]
        root = (b'Content-Type: multipart/related; boundary=rel; start="<root@test>"\r\r'
                b'--rel\rContent-Type: text/html\rContent-ID: <root@test>\r\r'
                b'<img src="cid:image@test">\r')
        image = (b'--rel\rContent-Type: image/png\rContent-ID: <image@test>\r'
                 b'Content-Transfer-Encoding: base64\r\rYWJj\r')
        for parts, status in [(image, "Eligible"), (image * 2, "Ambiguous"),
                              (image.replace(b"image/png", b"application/pdf"), "Ambiguous")]:
            f.write_bytes(prefix + root + parts + b"--rel--\r")
            self.assertEqual(self.scan("1")["NativeOutcomes"], {status: 1})

    def test_native_integration_fixture(self):
        with tempfile.TemporaryDirectory() as temp:
            self.root = Path(temp).resolve()
            with contextlib.closing(sqlite3.connect(self.root / "Outlook.copy.sqlite")) as db:
                generate(db, self.root, native=True)
                db.rollback()
            report = self.invoke("1")
            self.assertEqual(report["Records"], 12)
            self.assertEqual(report["NativeOutcomes"], {
                "Eligible": 4, "MissingFile": 1, "UnknownExpectation": 1, "MissingPart": 1,
                "InvalidData": 2, "ProtectedContent": 1, "IdentityMismatch": 2})
            self.assertEqual(report["NativePartFailures"], {"DeclaredLarger": 1, "InvalidBase64": 1})
            self.assertFalse(report["NoSourceOutcomes"])

    def test_partial_without_timestamp(self):
        self.db.executescript("""
            ALTER TABLE Mail DROP COLUMN Message_TimeSent;
            INSERT INTO Mail(Record_RecordID,Record_AccountUID,Record_FolderID,Message_PartiallyDownloaded)
                VALUES (1,1,10,1),(2,1,10,NULL);
        """)
        self.assertEqual(self.invoke()["NoSourceCacheByDownload"],
                         {"NoCacheLink/Partial": 1, "NoCacheLink/Unknown": 1})

    def test_wal_rejected(self):
        (self.root / "Outlook.copy.sqlite-wal").touch()
        self.invoke(fail=True)


if __name__ == "__main__":
    unittest.main()
