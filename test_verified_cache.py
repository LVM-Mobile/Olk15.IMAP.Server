"""IMAPS tests using a generated WAL profile and a disposable localhost container."""
import contextlib
import email
from datetime import datetime, timezone
from email.policy import default
import imaplib
from pathlib import Path
import shutil
import sqlite3
import ssl
import subprocess
import sys
import tempfile
import time

from desktop_account import account_file
from integration import docker, generate, here
from test_inventory import block_id, cache, descriptor

CACHE = "Recovered/Cache"


def populate(root, db):
    generate(db, root, native=True)
    db.rollback()
    db.executescript("""
        ALTER TABLE Mail ADD COLUMN Message_SenderAddressList TEXT DEFAULT 'from@secret.test';
        ALTER TABLE Mail ADD COLUMN Message_ToRecipientAddressList TEXT DEFAULT 'to@secret.test';
        ALTER TABLE Mail ADD COLUMN Message_CCRecipientAddressList TEXT;
        ALTER TABLE Mail ADD COLUMN Message_Hidden INTEGER DEFAULT 0;
        ALTER TABLE Mail ADD COLUMN Message_IsOutgoingMessage INTEGER DEFAULT 0;
        ALTER TABLE Mail ADD COLUMN Message_Size INTEGER DEFAULT 100;
    """)
    for number in range(20, 27):
        path = f"Messages/{number}.olk15Message"
        db.execute("""INSERT INTO Mail(Record_RecordID,Record_AccountUID,Record_FolderID,PathToDataFile,
            Message_MessageID,Message_HasAttachment,Message_PartiallyDownloaded,Message_Hidden)
            VALUES (?,1,10,?,?,?,?,?)""", (number, path, f"{number}@secret.test", int(number in (20, 22)),
                                           int(number == 23), int(number == 24)))
        html = '<html><img src="cid:gone@test"></html>' if number == 25 else True
        parts = []
        if number in (20, 22):
            parts.append(descriptor(number))
            db.execute("INSERT INTO Blocks VALUES (?,0x41747463,?)",
                       (block_id(number), f"Message%20Attachments/{number}.olk15MsgAttachment"))
            db.execute("INSERT INTO Mail_OwnedBlocks VALUES (?,?,0x41747463)", (number, block_id(number)))
        (root / path).write_bytes(cache(number, number not in (21, 24), html, parts))
    # A broken native source must never fall back to the otherwise valid cache.
    db.execute("INSERT INTO Blocks VALUES (?,0x4D537263,?)", (block_id(26), "Message%20Sources/26.olk15MsgSource"))
    db.execute("INSERT INTO Mail_OwnedBlocks VALUES (26,?,0x4D537263)", (block_id(26),))
    part = root / "Message Attachments/20.olk15MsgAttachment"
    part.write_bytes((root / "Message Attachments/1.olk15MsgAttachment").read_bytes()[:12] + block_id(20) +
                     b"cttA" + bytes(4) + b"Content-Type: application/octet-stream\r"
                     b"Content-Disposition: attachment; filename=test.bin; size=3\r"
                     b"Content-Transfer-Encoding: base64\r\rYWJj")
    db.commit()
    return part


def ids(client, folder, count=1):
    assert client.select(folder, readonly=True) == ("OK", [str(count).encode()])
    return client.response("UIDVALIDITY")[1][0], client.uid("SEARCH", None, "ALL")[1][0].split()


def exercise(root, container, home, part):
    tls = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
    port = int(docker("port", container, "19993").split(":")[-1])
    password = (home / "password").read_text().strip()
    command = [sys.executable, "desktop.py", container]
    baseline = None
    for phase in ("off", "on", "warm", "restart", "off"):
        if phase == "restart":
            part = part.rename(part.with_name("relocated.olk15MsgAttachment"))
        elif phase != "warm":
            subprocess.run(command + ["--verified-cache", phase], cwd=root, check=True)
        diagnostics = root / f"reader-{phase}.log"
        with diagnostics.open("w") as log:
            proc = subprocess.Popen(command, cwd=root, stderr=log)
        try:
            with imaplib.IMAP4_SSL("127.0.0.1", port, ssl_context=tls, timeout=15) as client:
                client.login("archive", password)
                deadline = time.monotonic() + 90
                while True:
                    status, rows = client.list()
                    if status == "OK":
                        break
                    assert proc.poll() is None and time.monotonic() < deadline, diagnostics.read_text()
                    time.sleep(.25)
                listing = b" ".join(rows)
                native = ids(client, "Folder-10", 12)
                if phase == "off":
                    assert b"Recovered" not in listing
                    if baseline is not None:
                        assert native == baseline
                    baseline = native
                    continue
                assert baseline == native
                assert CACHE.encode() in listing
                found = ids(client, CACHE, 5)
                for uid, number in zip(found[1], (20, 21)):
                    for _ in range(120):
                        status, data = client.uid("FETCH", uid, "(BODY.PEEK[])")
                        if status == "OK" and data and isinstance(data[0], tuple):
                            break
                        client.select(CACHE, readonly=True)
                        time.sleep(.1)
                    assert status == "OK" and data and isinstance(data[0], tuple), diagnostics.read_text()
                    msg = email.message_from_bytes(data[0][1], policy=default)
                    assert msg["X-Olk15-Recovery"] == "cached-html"
                    assert msg["Message-ID"] == f"<{number}@secret.test>"
                    assert (msg["X-Olk15-Envelope"] == "catalog") == (number == 21)
                    if number == 20:
                        assert next(msg.iter_attachments()).get_payload(decode=True) == b"abc"
                if phase == "on":
                    previous = found
                elif phase == "warm":
                    assert previous == found
                    before_ready = diagnostics.read_text().split("Reader connected.")[0]
                    assert "Startup index restored=17 reconstructed=0" in before_ready
                    assert "stage=discovery" not in before_ready and "stage=fetch" not in before_ready
                    ledger, = home.glob("desktop-*.sqlite")
                    with contextlib.closing(sqlite3.connect(f"{ledger.as_uri()}?mode=ro", uri=True)) as metadata:
                        assert metadata.execute("SELECT COUNT(*) FROM verification").fetchone() == (17,)
                        assert metadata.execute(
                            "SELECT COUNT(*) FROM verification WHERE evidence LIKE '%@secret.test%'"
                        ).fetchone() == (0,)
                else:
                    assert previous == found
                    # A temporary missing attachment must retain its published UID for retry.
                    uid = found[1][0]
                    missing = part.with_suffix(".missing")
                    part.rename(missing)
                    assert client.uid("FETCH", uid, "(BODY.PEEK[])")[0] == "NO"
                    assert ids(client, CACHE, 5) == previous
                    missing.rename(part)
                    part.write_bytes(part.read_bytes()[:-4] + b"eHl6")
                    for _ in range(150):
                        assert client.uid("FETCH", uid, "(BODY.PEEK[])")[0] == "NO"
                        now = ids(client, CACHE, 5)
                        if now != previous:
                            break
                        time.sleep(.1)
                    assert now[0] == previous[0] and now[1][:-1] == previous[1][1:]
                    assert int(now[1][-1]) > int(previous[1][-1])
                    today = datetime.now(timezone.utc).strftime("%d-%b-%Y")
                    assert client.uid("SEARCH", None, "SINCE", today)[1][0].split() == now[1]
                    assert client.uid("SEARCH", None, "SENTSINCE", today)[1] == [b""]
        finally:
            proc.terminate()
            proc.wait(timeout=15)


def run():
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        for name in ("init.py", "desktop.py", "desktop_account.py"):
            shutil.copyfile(here / name, root / name)
        (root / "bridge").symlink_to(here / "bridge", target_is_directory=True)
        subprocess.run([sys.executable, "init.py", "--live"], cwd=root, check=True)
        home = root / ".local/live"
        catalog = root / "Outlook.sqlite"
        (root / account_file(catalog, "1")).write_text("1")
        with contextlib.closing(sqlite3.connect(catalog)) as db:
            part = populate(root, db)
            before = [f.read_bytes() for f in (catalog, Path(str(catalog) + "-wal"))]
            container = docker("run", "--rm", "-d", "--read-only", "--cap-drop=ALL",
                               "-v", f"{home}/server:/config:ro", "-p", "127.0.0.1::19993",
                               "-e", f"OLK15_PROFILE_ROOT={root}", "-e", "OLK15_ACCOUNT_ID=1",
                               "olk15-imap-server:production")
            try:
                exercise(root, container, home, part)
            finally:
                docker("stop", "-t", "1", container)
            assert before == [f.read_bytes() for f in (catalog, Path(str(catalog) + "-wal"))]
    print("Verified folders, metadata-only restart, stable UIDs, deferred retry, and late publication passed.")


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    run()
