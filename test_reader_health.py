"""Synthetic WAL catalog only. Exercise the real Mac bridge and its private TLS protocol."""
from contextlib import closing
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time

from test_fast_processing import bridge, here, populate, request


def rejected_start(root):
    # A bad catalog must fail before attempting to open a relay, even with a saved ledger.
    env = dict(os.environ, OLK15_DESKTOP_LEDGER=str(root / "ledger.sqlite"),
               OLK15_BRIDGE_PORT="0", OLK15_DESKTOP_RECONNECT="0")
    result = subprocess.run(["dotnet", here / "bridge/bin/Debug/net10.0/Bridge.dll",
                             root / "Outlook.sqlite", "1", "--reconstruct", "--verified-cache"],
                            cwd=root, env=env, timeout=15, capture_output=True)
    assert result.returncode != 0 and b"stage=connect" not in result.stderr
    assert b"InvalidDataException" in result.stderr, result.stderr


def run():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        shutil.copyfile(here / "init.py", root / "init.py")
        subprocess.run([sys.executable, "init.py", "--live"], cwd=root, check=True)
        with closing(sqlite3.connect(root / "Outlook.sqlite")) as db:
            populate(root, db)
            db.executescript("ALTER TABLE Mail RENAME TO HiddenMail;")
            rejected_start(root)
            db.executescript("ALTER TABLE HiddenMail RENAME TO Mail;")
            with bridge(root) as (conn, initial):
                validity = initial["Validity"]
                ids = [row["Uid"] for row in initial["Items"]]
                assert initial["HealthV1"] and request(conn, 0, 6) == b"\x82"
                body = request(conn, validity, ids[0])
                assert body
                assert request(conn, 0, 1) == b"\x01"
                assert b"generation=" not in request(conn, 0, 3)
                diagnostics = request(conn, 0, 5)
                assert len(diagnostics) <= 1024 and b"degraded=0" in diagnostics
                assert b"validation_age_seconds=" in diagnostics
            db.executescript("ALTER TABLE Mail RENAME TO HiddenMail;")
            rejected_start(root)
            db.executescript("ALTER TABLE HiddenMail RENAME TO Mail;")
            with closing(sqlite3.connect(root / "ledger.sqlite")) as ledger:
                # Corrupt evidence must fail closed, never allocate replacement UIDs.
                original = ledger.execute("SELECT evidence FROM verification WHERE uid=?", (ids[0],)).fetchone()[0]
                ledger.execute("UPDATE verification SET evidence='{' WHERE uid=?", (ids[0],))
                ledger.commit()
                rejected_start(root)
                ledger.execute("UPDATE verification SET evidence=? WHERE uid=?", (original, ids[0]))
                ledger.commit()
                ledger.executescript("""CREATE TRIGGER reject_refresh BEFORE UPDATE ON items
                    WHEN NEW.active=2 BEGIN SELECT RAISE(ABORT, 'fixture'); END;""")
                with bridge(root) as (conn, restored):
                    assert restored["Validity"] == validity
                    assert [r["Uid"] for r in restored["Items"]] == ids
                    deadline = time.monotonic() + 10
                    while request(conn, 0, 2) != b"\x83":
                        assert time.monotonic() < deadline
                        time.sleep(.05)
                    assert b"degraded=1" in request(conn, 0, 5)
                    assert request(conn, validity, ids[0]) == body
                    ledger.executescript("DROP TRIGGER reject_refresh;")
                    deadline = time.monotonic() + 25
                    while request(conn, 0, 2) != b"\x82":
                        assert time.monotonic() < deadline
                        time.sleep(.2)
                    assert [r["Uid"] for r in json.loads(request(conn))["Items"]] == ids
                    assert request(conn, validity, ids[0]) == body

                    # A stream of requests should not suppress background work.
                    ledger.execute("INSERT INTO retries VALUES(?, '', 'Changed', 0, 0, 0, 0)", (ids[0],))
                    ledger.commit()
                    deadline = time.monotonic() + 5
                    while ledger.execute("SELECT 1 FROM retries WHERE uid=?", (ids[0],)).fetchone():
                        assert time.monotonic() < deadline
                        request(conn, 0, 1)
                    assert b"recovered=1" in request(conn, 0, 5)

                # Deferred rows retain identity. A restart during temporary loss
                # must never serve the old content against the changed catalog.
                db.executescript("UPDATE Mail SET Message_PartiallyDownloaded=1 WHERE Record_RecordID=1;")
                with bridge(root) as (conn, partial):
                    assert [r["Uid"] for r in partial["Items"]] == ids
                    assert not request(conn, validity, ids[0])
                    assert request(conn, 0, 2) == b"\x82"
                db.executescript("UPDATE Mail SET Message_PartiallyDownloaded=0 WHERE Record_RecordID=1;")
                with bridge(root) as (conn, recovered):
                    assert recovered["Validity"] == validity
                    assert [r["Uid"] for r in recovered["Items"]] == ids
                    assert request(conn, validity, ids[0]) == body


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    run()
