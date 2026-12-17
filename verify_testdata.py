"""Read-only end-to-end verification for the local test-data server."""
from email.parser import BytesHeaderParser, BytesParser
import hashlib
import imaplib
from pathlib import Path
import re
import sqlite3
import ssl
import sys
from testdata import configured_root, ledger_path

home = Path(__file__).resolve().parent / ".local"
context = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
host = (home / "lan-ip").read_text().strip() if "--lan" in sys.argv else "127.0.0.1"
ledger = sqlite3.connect(ledger_path(configured_root()).as_uri() + "?mode=ro", uri=True)
expected = {uid+1: digest.lower() for uid, digest in ledger.execute(
    "SELECT uid,digest FROM items WHERE active=1")}
validity = ledger.execute("SELECT validity FROM test_generation WHERE id=1").fetchone()[0] if ledger.execute(
    "SELECT 1 FROM sqlite_master WHERE type='table' AND name='test_generation'").fetchone() else 1
ledger.close()
expected[1] = hashlib.sha256((home / "source/demo.olk15MsgSource").read_bytes()[40:]).hexdigest()
seen = set()
native_ids, cache_ids = set(), set()
total = 0
envelopes = calendars = 0


def check(ok, reason):
    if not ok:
        raise RuntimeError(reason)


with imaplib.IMAP4_SSL(host, 19993, ssl_context=context, timeout=60) as client:
    client.login("archive", (home / "password").read_text().strip())
    status, folders = client.list()
    check(status == "OK", "LIST failed")
    for line in folders:
        name = line.rsplit(b" ", 1)[-1].strip(b'"').decode("ascii")
        check(re.fullmatch(r"INBOX|Folder-[0-9]+|Unmapped|Recovered-Cache", name), "Unexpected mailbox")
        status, counts = client.select(name, readonly=True)
        check(status == "OK", "EXAMINE failed")
        status, result = client.uid("SEARCH", None, "ALL")
        check(status == "OK", "SEARCH failed")
        ids = result[0].split()
        check(len(ids) == int(counts[0]), "Search count mismatch")
        check(int(client.response("UIDVALIDITY")[1][0]) == validity > 0, "Generation mismatch")
        if name == "INBOX":
            check(ids == [b"1"], "Fixture identity changed")
        print(name, len(ids), flush=True)
        for uid in ids:
            key = int(uid)
            check(key not in seen and key in expected, "Unexpected UID")
            status, data = client.uid("FETCH", uid, "(BODY.PEEK[])")
            check(status == "OK", "FETCH failed")
            raw = data[0][1]
            check(hashlib.sha256(raw).hexdigest() == expected[key], "MIME bytes changed")
            headers = BytesHeaderParser().parsebytes(raw.partition(b"\r\n\r\n")[0])
            mid = (headers.get("Message-ID") or "").strip().strip("<>").lower()
            if name == "Recovered-Cache":
                check(headers.get("X-Olk15-Recovery") == "cached-html", "Missing cache marker")
                check(mid and mid not in cache_ids, "Missing or duplicate cache ID")
                if headers.get("X-Olk15-Envelope") == "catalog":
                    envelopes += 1
                    check(headers.get("X-Olk15-Folder-Id", "").isdigit(), "Missing origin folder")
                    mail = BytesParser().parsebytes(raw)
                    for part in mail.walk():
                        if part.get_filename() == "event.ics":
                            check(part.get_content_disposition() == "attachment", "Expected passive ICS")
                            check(part.get_payload(decode=True).startswith(b"BEGIN:VCALENDAR"), "Invalid ICS")
                            calendars += 1
                cache_ids.add(mid)
            else:
                native_ids.add(mid)
            seen.add(key)
            total += len(raw)
check(len(seen) > 1 and seen == set(expected), "Missing records")
check(not native_ids.intersection(cache_ids), "Cache shadows a native message")
print(f"Unique IDs: native={len(native_ids)}, cache={len(cache_ids)}")
print(f"Catalog envelopes={envelopes} calendars={calendars}")
print(f"Verified {len(seen)} complete IMAP responses, {total} bytes")
