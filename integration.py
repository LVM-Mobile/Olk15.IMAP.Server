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


def generate(db, root):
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
    db.commit()
    db.execute("BEGIN")
    db.execute("DELETE FROM Mail WHERE Record_RecordID=1")


def run(root, container):
    def port(n):
        return int(docker("port", container, str(n)).split(":")[-1])

    home = root / ".local/live"
    tls = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
    password = (home / "password").read_text().strip()
    catalog = root / "Outlook.sqlite"
    with contextlib.closing(sqlite3.connect(catalog)) as writer:
        generate(writer, root)
        before = (catalog.read_bytes(), Path(str(catalog) + "-wal").read_bytes())
        for attempt in range(2):
            proc = subprocess.Popen(["dotnet", str(here / "bridge/bin/Release/net10.0/Bridge.dll"),
                                      str(catalog), "1", "--reconstruct"], cwd=root,
                                     env=dict(os.environ, OLK15_BRIDGE_PORT=str(port(19994))))
            try:
                for _ in range(100):
                    if proc.poll() is not None:
                        raise RuntimeError("Reader quit unexpectedly")
                    with imaplib.IMAP4_SSL("127.0.0.1", port(19993), ssl_context=tls, timeout=10) as client:
                        client.login("archive",password)
                        if client.list()[0] == "OK":
                            break
                    time.sleep(.1)
                else:
                    raise RuntimeError("Reader not ready")
                with imaplib.IMAP4_SSL("127.0.0.1", port(19993), ssl_context=tls, timeout=10) as client:
                    client.login("archive",password)
                    assert client.select("Folder-10", readonly=True) == ("OK",[b"2"])
                    validity = client.response("UIDVALIDITY")[1][0]
                    ids = client.uid("SEARCH",None,"ALL")[1][0].split()
                    if attempt == 0:
                        old = (validity, ids)
                    else:
                        assert old == (validity, ids)
                    assert len(ids) == 2
                    for uid, record in zip(ids,[1,3]):
                        raw = client.uid("FETCH",uid,"(BODY.PEEK[])")[1][0][1]
                        msg = email.message_from_bytes(raw,policy=default)
                        assert msg["Message-ID"] == f"<{record}@test>"
                        assert next(msg.iter_attachments()).get_payload(decode=True) == b"abc"
                    if attempt == 1:
                        part = root / "Message Attachments/1.olk15MsgAttachment"
                        part.write_bytes(part.read_bytes()[:-4] + b"eHl6")
                        assert client.uid("FETCH",ids[0],"(BODY.PEEK[])")[0] == "NO"
                        for _ in range(100):
                            assert client.select("Folder-10",readonly=True)[0] == "OK"
                            new = client.uid("SEARCH",None,"ALL")[1][0].split()
                            if new != ids:
                                break
                            time.sleep(.1)
                        assert new[0] == ids[1] and int(new[1]) > int(ids[1])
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
        container = docker("run","--rm","-d","--read-only","--cap-drop=ALL",
                           "-v",f"{root}/.local/live/server:/config:ro",
                           "-p","127.0.0.1::19993","-p","127.0.0.1::19994","olk15-live-imap","bridge")
        try:
            run(root, container)
        finally:
            docker("stop", container)
