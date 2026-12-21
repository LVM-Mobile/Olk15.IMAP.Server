"""End-to-end macOS test with an isolated container, credentials and generated profile."""
import contextlib
import email
from email.policy import default
import imaplib
import os
from pathlib import Path
import shutil
import sqlite3
import ssl
import struct
import subprocess
import sys
import tempfile
import time

here = Path(__file__).resolve().parent


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True).strip()


def block(tag, payload, record=0):
    header = bytearray(40)
    struct.pack_into("<IIIII", header, 0, 0xdd0, 0x7f01, 1 if record else 2, record or 3, 3 if record else 0)
    header[32:36] = tag
    return header + payload


def native_cases(db, root):
    db.execute("ALTER TABLE Mail ADD COLUMN Message_TimeSent INTEGER DEFAULT 1546300800")
    db.execute("ALTER TABLE Mail ADD COLUMN Message_PartiallyDownloaded INTEGER DEFAULT 0")
    for record in range(5, 14):
        path = f"Message Sources/{record}.olk15MsgSource"
        cache = f"Messages/{record}.olk15Message"
        data = (f"Message-ID: <{record}@test>\rFrom: a@test\rTo: b@test\r"
                "Date: Tue, 1 Jan 2019 00:00:00 +0000\r"
                "Content-Type: multipart/mixed; boundary=outer\r\r"
                "--outer\rContent-Type: multipart/alternative; boundary=inner\r\r"
                "--inner\rContent-Type: text/plain\rContent-Transfer-Encoding: quoted-printable\r\rA=20B\r"
                "--inner\rContent-Type: text/html\r\r<b>A B</b>\r--inner--\r"
                "--outer\rContent-Type: application/octet-stream\r"
                "Content-Disposition: attachment; filename=test.bin; size=3\r"
                "Content-Transfer-Encoding: base64\r\rYWJj\r--outer--\r")
        if record == 7:
            data = data.replace("size=3", "size=4")
        if record == 8:
            data = data.replace("YWJj", "!!!!")
        if record == 9:
            data = data.replace("multipart/alternative", "multipart/signed")
        if record == 10:
            data = data.replace("10@test", "other@test")
        if record == 11:
            data = data.replace("--outer--", "")
        if record == 13:
            (root / cache).write_bytes(block(bytes(4), struct.pack("<IIIIIIHB",1,20,7,0x0d000021,7,1,1,1),record))
        payload = block(b"crSM", data.encode())
        payload[16] = record
        bid = bytes(payload[12:32])
        if record == 12:
            payload[16] = 0
        (root / path).write_bytes(payload)
        db.execute("INSERT INTO Mail VALUES (?,1,10,?,?,1,1546300800,?)",
                   (record, cache, f"{record}@test", int(record == 6)))
        db.execute("INSERT INTO Blocks VALUES (?,0x4D537263,?)", (bid,path.replace(" ", "%20")))
        db.execute("INSERT INTO Mail_OwnedBlocks VALUES (?,?,0x4D537263)", (record,bid))


def generate(db, root, native=False):
    db.executescript("""
        PRAGMA journal_mode=wal;
        CREATE TABLE Mail(Record_RecordID INTEGER PRIMARY KEY, Record_AccountUID INTEGER,
            Record_FolderID INTEGER, PathToDataFile TEXT, Message_MessageID TEXT, Message_HasAttachment INTEGER);
        CREATE TABLE Folders(Record_RecordID INTEGER PRIMARY KEY, Record_AccountUID INTEGER, Folder_ParentID INTEGER);
        CREATE TABLE Blocks(BlockID BLOB PRIMARY KEY, BlockTag INTEGER, PathToDataFile TEXT);
        CREATE TABLE Mail_OwnedBlocks(Record_RecordID INTEGER, BlockID BLOB, BlockTag INTEGER);
        INSERT INTO Folders VALUES (10,1,-2),(20,2,-2);
    """)
    for folder in ["Messages", "Message Sources", "Message Attachments"]:
        (root / folder).mkdir()
    for i, account in enumerate([1, 2, 1, 1], 1):
        cache = f"Messages/{i}.olk15Message"
        db.execute("INSERT INTO Mail VALUES (?,?,?,?,?,?)", (i,account,account*10,cache,f"{i}@test",1))
        (root / cache).write_bytes(block(bytes(4),struct.pack("<IIIIIIHB",1,20,7,0x0d000021,7,1,1,1),i))
        source = (f"Message-ID: <{i}@test>\r\nFrom: a@test\r\nTo: b@test\r\n"
                  "Date: Tue, 1 Jan 2019 00:00:00 +0000\r\nContent-Type: text/plain\r\n\r\nhello")
        part = ("Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=test.bin; size=3"
                "\r\nContent-Transfer-Encoding: base64\r\n\r\nYWJj")
        for tag,path,content in [(b"crSM",f"Message Sources/{i}.olk15MsgSource",source),
                                 (b"cttA",f"Message Attachments/{i}.olk15MsgAttachment",part)]:
            bid = tag + bytes([i])
            value = int.from_bytes(tag, "little")
            db.execute("INSERT INTO Blocks VALUES (?,?,?)",(bid,value,path.replace(" ","%20")))
            db.execute("INSERT INTO Mail_OwnedBlocks VALUES (?,?,?)",(i,bid,value))
            if i != 4 or tag != b"cttA":
                (root / path).write_bytes(block(tag, content.encode()))
    if native:
        native_cases(db, root)
    db.commit()
    db.execute("BEGIN")
    db.execute("DELETE FROM Mail WHERE Record_RecordID=1")


def interrupt_client(port, tls, username, password, validity, uid):
    """Simulate loss of the client path after reading one byte of a literal."""
    class Interrupted(imaplib.IMAP4_SSL):
        interrupted = False

        def read(self, size):
            if size > 1:
                assert len(super().read(1)) == 1
                self.interrupted = True
                self.shutdown()
                raise ConnectionResetError("fixture client disconnected")
            return super().read(size)

    client = Interrupted("localhost", port, ssl_context=tls, timeout=15)
    try:
        client.login(username, password)
        assert client.select("Folder-10", readonly=True)[0] == "OK"
        assert client.response("UIDVALIDITY")[1][0] == validity
        try:
            client.uid("FETCH", uid, "(BODY.PEEK[])")
        except (ConnectionResetError, imaplib.IMAP4.abort):
            assert client.interrupted
        else:
            raise AssertionError("interrupted FETCH succeeded")
    finally:
        if not client.interrupted:
            client.shutdown()


def run(root, container, desktop=False):
    username = "fixture-user" if desktop else "archive"
    def port(n):
        return int(docker("port", container, str(n)).split(":")[-1])

    home = root / ".local/live"
    tls = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
    password = (home / "password").read_text().strip()
    catalog = root / "Outlook.sqlite"
    with contextlib.closing(sqlite3.connect(catalog)) as writer:
        generate(writer, root, native=desktop)
        expected = [1,3,4,5,7,8,9,10,11,12,13] if desktop else [1,3,4]
        before = (catalog.read_bytes(), Path(str(catalog) + "-wal").read_bytes())
        if desktop:
            result = subprocess.check_output([sys.executable, "desktop.py", "--probe", container],
                                             cwd=root, text=True)
            assert '"AccountId":1' in result and '"AccountId":2' in result
        for attempt in range(2):
            if desktop:
                proc = subprocess.Popen([sys.executable, "desktop.py", container], cwd=root)
            else:
                proc = subprocess.Popen(["dotnet", str(here / "bridge/bin/Release/net10.0/Bridge.dll"),
                                          str(catalog), "1", "--reconstruct"], cwd=root,
                                         env=dict(os.environ, OLK15_BRIDGE_PORT=str(port(19994))))
            try:
                deadline = time.monotonic() + 90
                while time.monotonic() < deadline:
                    if proc.poll() is not None:
                        raise RuntimeError("Reader quit unexpectedly")
                    with imaplib.IMAP4_SSL("127.0.0.1", port(19993), ssl_context=tls, timeout=10) as client:
                        client.login(username,password)
                        if client.list()[0] == "OK":
                            break
                    time.sleep(.1)
                else:
                    raise RuntimeError("Reader not ready")
                with imaplib.IMAP4_SSL("127.0.0.1", port(19993), ssl_context=tls, timeout=10) as client:
                    client.login(username,password)
                    assert client.select("Folder-10", readonly=True) == ("OK",[str(len(expected)).encode()])
                    validity = client.response("UIDVALIDITY")[1][0]
                    ids = client.uid("SEARCH",None,"ALL")[1][0].split()
                    if attempt == 0:
                        old = (validity, ids)
                    else:
                        assert old == (validity, ids)
                    assert len(ids) == len(expected)
                    for uid, record in zip(ids,expected):
                        if record not in (1, 3, 5, 13):
                            assert client.uid("FETCH", uid, "(UID FLAGS INTERNALDATE)")[0] == "OK"
                            status, reason = client.uid("FETCH", uid, "(BODY.PEEK[])")
                            assert status == "NO"
                            if record == 10:
                                assert b"[CANNOT]" in reason[0] and b"IdentityMismatch" in reason[0], reason
                                assert b"sent=2019-01-01T03:00:00+03:00" in reason[0], reason
                                assert b"10@test" not in reason[0]
                                status, cached = client.uid("FETCH", uid, "(ENVELOPE)")
                                assert status == "NO" and cached == reason, cached
                            continue
                        raw = client.uid("FETCH",uid,"(BODY.PEEK[])")[1][0][1]
                        if record == 1:
                            first = raw
                        msg = email.message_from_bytes(raw,policy=default)
                        assert msg["Message-ID"] == f"<{record}@test>"
                        if record in (5,13):
                            assert msg.get_body(("plain",)).get_content() == "A B"
                        assert next(msg.iter_attachments()).get_payload(decode=True) == b"abc"
                    if desktop and attempt == 0:
                        interrupt_client(port(19993), tls, username, password, validity, ids[0])
                        assert docker("exec", container, "/imap", "reader-status") == "ready"
                        counts = docker("exec", container, "/imap", "retry-status")
                        assert "quarantined=" in counts and "deferred=" in counts, counts
                        logs = subprocess.check_output(["docker", "logs", container],
                                                       stderr=subprocess.STDOUT, text=True)
                        detail = next(line for line in logs.splitlines()
                                      if "issue=IdentityMismatch cached=true quarantined=true" in line)
                        assert "failed_at=" in detail and "message_date=2019-01-01T03:00:00+03:00" in detail
                        assert 'folder="Folder-10" message_id="10@test" attempts=1 next_retry=none' in detail
                        assert any("issue=MissingPart" in line and "attempts=1 next_retry=20" in line
                                   for line in logs.splitlines())
                        with imaplib.IMAP4_SSL("127.0.0.1", port(19993), ssl_context=tls, timeout=15) as retry:
                            retry.login(username, password)
                            assert retry.select("Folder-10", readonly=True)[0] == "OK"
                            assert retry.response("UIDVALIDITY")[1][0] == validity
                            status, data = retry.uid("FETCH", ids[0], "(RFC822.SIZE BODY.PEEK[])")
                            assert status == "OK" and data[0][1] == first
                            assert f"RFC822.SIZE {len(first)}".encode() in data[0][0]
                    if attempt == 1:
                        part = root / "Message Attachments/1.olk15MsgAttachment"
                        part.write_bytes(part.read_bytes()[:-4] + b"eHl6")
                        assert client.uid("FETCH",ids[0],"(BODY.PEEK[])")[0] == "NO"
                        deadline = time.monotonic() + 90
                        while time.monotonic() < deadline:
                            assert client.select("Folder-10",readonly=True)[0] == "OK"
                            new = client.uid("SEARCH",None,"ALL")[1][0].split()
                            if new != ids:
                                break
                            time.sleep(.25)
                        assert new[:-1] == ids[1:] and int(new[-1]) > int(ids[-1]), (ids, new)
                        assert client.select("Folder-20",readonly=True)[0] == "NO"
            finally:
                proc.terminate()
                proc.wait(timeout=10)
        assert before == (catalog.read_bytes(), Path(str(catalog) + "-wal").read_bytes())
    print("WAL, account isolation, attachment, UID restart and changed revision checks passed.")


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        shutil.copyfile(here / "init.py", root / "init.py")
        subprocess.run([sys.executable,str(root / "init.py"),"--live"],check=True)
        desktop = sys.argv[1:] == ["--desktop"]
        if desktop:
            for setting in ["OLK15_ACCOUNT_ID=-1", "OLK15_PROFILE_ROOT=relative",
                            "OLK15_READ_ONLY=false", "OLK15_RECONSTRUCT=yes", "OLK15_USERNAME="]:
                failed = subprocess.run(["docker", "run", "--rm", "--network=none",
                                         "-v", f"{root}/.local/live/server:/config:ro",
                                         "-e", f"OLK15_PROFILE_ROOT={root}", "-e", setting,
                                         "olk15-imap-server:production"],
                                        capture_output=True, text=True, timeout=15)
                assert failed.returncode == 1 and setting.split("=")[0] in failed.stderr, failed.stderr
            for script in ("desktop.py", "desktop_account.py"):
                shutil.copyfile(here / script, root / script)
            (root / "bridge").symlink_to(here / "bridge", target_is_directory=True)
            options = ["-e",f"OLK15_PROFILE_ROOT={root}", "-e","OLK15_ACCOUNT_ID=1",
                       "-e","OLK15_USERNAME=fixture-user","olk15-imap-server:production"]
        else:
            options = ["-p","127.0.0.1::19994","olk15-live-imap","bridge"]
        container = docker("run","--rm","-d","--read-only","--cap-drop=ALL",
                           "-v",f"{root}/.local/live/server:/config:ro",
                           "-p","127.0.0.1::19993", *options)
        try:
            if desktop:
                assert "19994" not in docker("port", container)
            run(root, container, desktop)
        finally:
            docker("stop", container)
