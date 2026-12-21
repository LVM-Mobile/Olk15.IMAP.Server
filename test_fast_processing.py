"""Generated macOS bridge fixtures. Use --scale for the larger inventory runs."""
from contextlib import contextmanager, closing
import hashlib
import json
import os
from pathlib import Path
import shutil
import socket
import sqlite3
import ssl
import struct
import subprocess
import sys
import tempfile
import time

from integration import here
from test_verified_cache import populate
from test_inventory import cache


def read_exact(connection, length):
    data = bytearray()
    while len(data) < length:
        chunk = connection.recv(length - len(data))
        if not chunk:
            raise EOFError
        data.extend(chunk)
    return bytes(data)


def request(connection, validity=0, uid=0):
    connection.sendall(struct.pack(">II", validity, uid))
    length, = struct.unpack(">I", read_exact(connection, 4))
    data = read_exact(connection, length)
    if validity and 1 < len(data) <= 32 and 0xc1 <= data[0] <= 0xc4:
        return b""
    if validity and data:
        assert hashlib.sha256(data[32:]).digest() == data[:32]
        return data[32:]
    return data


@contextmanager
def bridge(root, interrupt=False):
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    server = root / ".local/live/server"
    tls.load_cert_chain(server / "cert.pem", server / "key.pem")
    tls.load_verify_locations(server / "reader.pem")
    tls.verify_mode = ssl.CERT_REQUIRED
    with socket.create_server(("127.0.0.1", 0)) as listener:
        listener.settimeout(180)
        start = time.monotonic()
        command = ["dotnet", here / "bridge/bin/Debug/net10.0/Bridge.dll",
                   root / "Outlook.sqlite", "1", "--reconstruct", "--verified-cache"]
        env = dict(os.environ, OLK15_BRIDGE_PORT=str(listener.getsockname()[1]),
                   OLK15_DESKTOP_LEDGER=str(root / "ledger.sqlite"), OLK15_DESKTOP_RECONNECT="1")
        with (root / "bridge.log").open("w") as log:
            proc = subprocess.Popen(command, cwd=root, env=env, stderr=log)
        try:
            with tls.wrap_socket(listener.accept()[0], server_side=True) as conn:
                conn.settimeout(30)
                assert request(conn, 0, 2) == b"\x82"
                print(f"ready={time.monotonic()-start:.3f}s", flush=True)
                index = json.loads(request(conn))
                assert index["Version"] == 2
                if interrupt:
                    uid = index["Items"][0]["Uid"]
                    validity = index["Validity"]
                    conn.sendall(struct.pack(">II", validity, uid))
                    assert struct.unpack(">I", read_exact(conn, 4))[0] > 32
                    start = time.monotonic()
                    conn.close()
                    listener.settimeout(15)
                    with tls.wrap_socket(listener.accept()[0], server_side=True) as retry:
                        retry.settimeout(15)
                        assert request(retry, 0, 2) == b"\x82"
                        assert json.loads(request(retry)) == index
                        assert (root / "bridge.log").read_text().count("Catalog capture completed") == 1
                        print(f"reconnected={time.monotonic()-start:.3f}s")
                        yield retry, index
                else:
                    yield conn, index
        finally:
            proc.kill()
            proc.wait()
            for line in (root / "bridge.log").read_text().splitlines():
                if "issue=Inaccessible" not in line:
                    print(line)


def test_recent_before_backfill():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        shutil.copyfile(here / "init.py", root / "init.py")
        subprocess.run([sys.executable, "init.py", "--live"], cwd=root, check=True)
        with closing(sqlite3.connect(root / "Outlook.sqlite")) as db:
            populate(root, db)
            with bridge(root) as (_, original):
                first = original["Next"]
            for number, sent in [(14, 1000000000), (27, 1546300800)]:
                path = f"Messages/{number}.olk15Message"
                (root / path).write_bytes(cache(number, True, True, []))
                db.execute("""INSERT INTO Mail(Record_RecordID,Record_AccountUID,Record_FolderID,
                    PathToDataFile,Message_MessageID,Message_HasAttachment,Message_PartiallyDownloaded,
                    Message_TimeSent) VALUES (?,1,10,?,?,0,0,?)""",
                    (number, path, f"{number}@secret.test", sent))
            db.commit()
            with bridge(root) as (conn, _):
                # No client LIST is needed to advance the saved generation.
                with closing(sqlite3.connect(root / "ledger.sqlite")) as ledger:
                    for _ in range(50):
                        assert request(conn, 0, 2) == b"\x82"
                        time.sleep(.1)
                        arrivals = ledger.execute(
                            "SELECT record,uid FROM items WHERE active=1 AND uid>=? ORDER BY uid", (first,)).fetchall()
                        if len(arrivals) == 2:
                            break
                assert arrivals == [(27, first), (14, first + 1)], arrivals
                current = json.loads(request(conn))
                assert current["Validity"] == original["Validity"]
                assert current["Items"][:-2] == original["Items"]
                assert b"<27@secret.test>" in request(conn, current["Validity"], first)


def run(n):
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        shutil.copyfile(here / "init.py", root / "init.py")
        subprocess.run([sys.executable, "init.py", "--live"], cwd=root, check=True)
        with closing(sqlite3.connect(root / "Outlook.sqlite")) as db:
            part = populate(root, db)
            sample = part.read_bytes()
            moved = part.rename(part.with_name("moved.olk15MsgAttachment"))
            if n:
                db.executemany("""INSERT INTO Mail(Record_RecordID,Record_AccountUID,Record_FolderID,
                    PathToDataFile,Message_MessageID,Message_HasAttachment,Message_PartiallyDownloaded)
                    VALUES (?,1,10,?,?,0,0)""",
                    ((i, f"Messages/{i}.olk15Message", f"{i}@test") for i in range(1000, n+1000)))
                db.commit()
                for i in range(1000, n+1000):
                    if i % 1000 == 0:
                        folder = part.parent / str(i // 1000)
                        folder.mkdir()
                    path = folder / f"{i}.olk15MsgAttachment"
                    path.write_bytes(sample[:16] + struct.pack("<I", i) + sample[20:41])
            ledger = root / "ledger.sqlite"
            blocks = root / "ledger.sqlite.blocks"
            for attempt in range(3):
                with bridge(root) as (conn, index):
                    items = index["Items"]
                    assert len(items) == 17+n
                    validity = index["Validity"]
                    ids = [row["Uid"] for row in items]
                    if not attempt:
                        original = validity, ids
                        assert all(m["State"] == "unresolved" for m in items)
                        assert not blocks.exists()
                    else:
                        assert (validity, ids) == original
                        assert items[0]["State"] == "verified"
                    start = time.monotonic()
                    native = request(conn, validity, ids[0])
                    assert b"<1@test>" in native
                    print(f"first_fetch={time.monotonic()-start:.3f}s bytes={len(native)}")
                    uid = next(m["Uid"] for m in items if m["Folder"] == "Recovered/Cache")
                    assert not request(conn, validity, uid)
                    assert request(conn, validity, ids[0]) == native
                    if attempt == 0 and n >= 10000:
                        # Interrupt a partially checkpointed job.
                        deadline = time.monotonic()+60
                        while time.monotonic() < deadline:
                            if blocks.exists():
                                with closing(sqlite3.connect(blocks)) as metadata:
                                    try:
                                        if metadata.execute("SELECT COUNT(*) FROM blocks").fetchone()[0] >= 256:
                                            break
                                    except sqlite3.OperationalError:
                                        pass
                            time.sleep(.01)
                        else:
                            raise TimeoutError
                        continue
                    # Overall fixture deadline only. Each RPC retains its own socket timeout.
                    deadline = time.monotonic() + (1800 if n else 60)
                    while time.monotonic() < deadline:
                        time.sleep(.25)
                        if b"<20@secret.test>" in request(conn, validity, uid):
                            break
                    else:
                        raise TimeoutError
            if n:
                return
            with bridge(root, interrupt=True) as (conn, index):
                assert request(conn, validity, ids[0]) == native
            # Rehearse a pre-v2 verified ledger and restore its backup after the trial.
            backup = root / "legacy.sqlite"
            with closing(sqlite3.connect(ledger)) as meta:
                meta.execute("UPDATE verification SET folder='Recovered/TransportHeaders' WHERE uid=?", (uid,))
                meta.execute("UPDATE items SET revision='cache-v1/Recovered/TransportHeaders' WHERE uid=?", (uid,))
                meta.execute("UPDATE items SET active=0 WHERE digest=''")
                meta.execute("DELETE FROM verification WHERE uid IN (SELECT uid FROM items WHERE active=0)")
                meta.commit()
                with closing(sqlite3.connect(backup)) as copy:
                    meta.backup(copy)
            with bridge(root) as (conn, migrated):
                assert migrated["Validity"] == validity
                row, = [m for m in migrated["Items"] if m["Uid"] == uid]
                assert row["Folder"] == "Recovered/TransportHeaders" and row["State"] == "verified"
                assert request(conn, validity, ids[0]) == native
            shutil.copyfile(backup, ledger)
            with bridge(root) as (conn, restored):
                assert restored["Validity"] == validity
                assert [(m["Uid"], m["Folder"]) for m in restored["Items"]] == [
                    (m["Uid"], m["Folder"]) for m in migrated["Items"]]
                ids = [row["Uid"] for row in restored["Items"]]
            duplicate = part.with_name("duplicate.olk15MsgAttachment")
            duplicate.write_bytes(sample)
            with bridge(root) as (conn, index):
                assert not request(conn, validity, uid)
                deadline = time.monotonic()+30
                while "stage=discovery elapsed_ms=" not in (root / "bridge.log").read_text():
                    assert time.monotonic() < deadline
                    time.sleep(.1)
                assert not request(conn, validity, uid)
                assert request(conn, validity, ids[0]) == native
            duplicate.unlink()
            with closing(sqlite3.connect(ledger)) as meta:
                meta.execute("""CREATE TRIGGER fail_publish BEFORE UPDATE ON items
                    WHEN NEW.active=2 BEGIN SELECT RAISE(ABORT, 'fixture'); END""")
                meta.commit()
                with bridge(root) as (conn, index):
                    assert [m["Uid"] for m in index["Items"]] == ids
                assert meta.execute("SELECT count(*) FROM items WHERE active=1").fetchone()[0] == len(ids)
                meta.execute("DROP TRIGGER fail_publish")
                meta.commit()
            with bridge(root) as (conn, index):
                moved.write_bytes(sample[:-4] + b"eHl6")
                assert not request(conn, validity, uid)
                time.sleep(.5)
                assert not request(conn, validity, uid)
                for _ in range(300):
                    assert not request(conn, validity, uid)
                    updated = json.loads(request(conn))
                    if updated["Next"] > index["Next"]:
                        break
                    time.sleep(.1)
                assert uid not in [m["Uid"] for m in updated["Items"]]
                assert updated["Validity"] == validity


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Run without Python optimization")
    if len(sys.argv) == 1:
        test_recent_before_backfill()
    for size in ([1000, 10000, 100000] if sys.argv[1:] == ["--scale"] else [0]):
        run(size)
