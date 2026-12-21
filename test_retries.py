"""Generated Mac bridge profile, private TLS socket and disposable retry ledger."""
from contextlib import closing
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time

from test_fast_processing import bridge, here, populate, request


def stats(conn):
    return {k: int(v) for k, v in (pair.split("=") for pair in request(conn, 0, 3).decode().split())}


def run():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        shutil.copyfile(here / "init.py", root / "init.py")
        subprocess.run([sys.executable, "init.py", "--live"], cwd=root, check=True)
        with closing(sqlite3.connect(root / "Outlook.sqlite")) as db:
            populate(root, db)
            db.execute("UPDATE Mail SET Message_TimeSent=1546304523 WHERE Record_RecordID=21")
            db.commit()
            source = root / "Messages/21.olk15Message"
            original = source.read_bytes()
            source.write_bytes(b"invalid")
            with closing(sqlite3.connect(root / "ledger.sqlite")) as meta:
                def uid(record):
                    return meta.execute("SELECT uid FROM items WHERE active=1 AND record=?", (record,)).fetchone()[0]

                def failure(key):
                    return meta.execute("SELECT issue,attempts,next_at,last_at FROM retries WHERE uid=?", (key,)).fetchone()

                with bridge(root) as (conn, index):
                    validity = index["Validity"]
                    bad, good = uid(21), uid(1)
                    assert stats(conn)["pending"] == len(index["Items"])
                    for _ in range(5):
                        assert not request(conn, validity, bad)
                    initial = failure(bad)
                    assert initial[1] == 1 and initial[2] is None
                    assert stats(conn)["cache_hits"] == 4 and stats(conn)["quarantined"] == 1
                    assert request(conn, validity, good)
                    assert stats(conn)["verified"] == 1
                    # The cache HTML references a missing inline part. Force deadlines
                    # in this disposable database to exercise every backoff step.
                    missing = uid(25)
                    for attempts, delay in enumerate((300, 1800, 7200, 86400, 86400), 1):
                        assert not request(conn, validity, missing)
                        issue, count, due, last = failure(missing)
                        assert issue == "MissingPart" and count == attempts, failure(missing)
                        assert delay * .8 <= due-last <= delay * 1.2
                        assert not request(conn, validity, missing)
                        assert failure(missing)[1] == attempts
                        if attempts < 5:
                            meta.execute("UPDATE retries SET next_at=0 WHERE uid=?", (missing,))
                            meta.commit()
                    assert stats(conn)["deferred"] == 1
                    log = (root / "bridge.log").read_text()
                    assert "message_date=2019-01-01T04:02:03+03:00 folder=Recovered/Cache" in log
                    assert "message_id=21@secret.test attempts=1 next_retry=none cached=true" in log
                    assert "message_id=25@secret.test attempts=5 next_retry=20" in log
                    assert "from@secret.test" not in log

                with bridge(root) as (conn, index):
                    assert not request(conn, validity, bad)
                    assert failure(bad) == initial and stats(conn)["cache_hits"] == 1
                    # Simulate a due transient failure on a now readable message.
                    meta.execute("""INSERT INTO retries SELECT ?,fingerprint,'MissingPart',1,first_at,last_at,0
                                    FROM retries WHERE uid=?""", (good, bad))
                    meta.commit()
                    deadline = time.monotonic() + 20
                    while failure(good):
                        assert time.monotonic() < deadline
                        time.sleep(.25)
                    assert stats(conn)["recovered"] == 1
                    assert request(conn, validity, good)
                source.write_bytes(original)
                with bridge(root) as (conn, index):
                    deadline = time.monotonic() + 20
                    while uid(21) == bad:
                        assert time.monotonic() < deadline
                        request(conn)
                        time.sleep(.1)
                    assert failure(bad) is None
                    assert not request(conn, validity, bad)
                    assert b"<21@secret.test>" in request(conn, validity, uid(21))


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    run()
