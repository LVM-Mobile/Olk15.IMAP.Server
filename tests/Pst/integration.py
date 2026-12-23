"""Isolated generated PST -> bridge -> Go -> IMAPS regression."""
import email
from email.policy import default
import imaplib
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import ssl
import subprocess
import tempfile
import time

repo = Path(__file__).resolve().parents[2]


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return str(sock.getsockname()[1])


def main(root):
    instance = secrets.token_hex(5)
    state = root / "custom state"
    env = dict(os.environ, PST_INSTANCE=instance, PST_STATE_ROOT=str(state),
               PST_RELAY_PORT=free_port(), PST_IMAP_PORT=free_port())

    def run(*cmd):
        subprocess.run(cmd, check=True, cwd=root, env=env)

    for name in ["compose.pst.yaml", "Dockerfile", ".dockerignore", "init.py"]:
        shutil.copy(repo / name, root)
    run("python3", "init.py", "--pst", instance)
    home = state / ("pst-" + instance)
    assert not (root / ".local" / home.name).exists()
    (root / ".local/bin").mkdir(parents=True)
    shutil.copy(repo / ".local/bin/imap", root / ".local/bin")
    run("dotnet", repo / "tests/Pst/bin/Release/net10.0/PstTests.dll", "test.pst")
    reader = ["dotnet", repo / "pst/bin/Release/net10.0/Pst.dll"]
    run(*reader, "probe", "test.pst")
    missing = subprocess.run([*reader, "bind", "test.pst", "uninitialized"], cwd=root, env=env)
    assert missing.returncode == 2
    init = ["python3", "init.py", "--pst", instance]
    key = home / "reader.key"
    key.unlink()
    missing = subprocess.run([*reader, "bind", "test.pst", instance], cwd=root, env=env)
    assert missing.returncode == 2 and not (home / "manifest.json").exists()
    run(*init)
    assert key.exists()
    run(*reader, "bind", "test.pst", instance)
    manifest = (home / "manifest.json").read_bytes()
    # Install valid but near-expiry pairs to exercise renewal without changing the clock.
    pairs = [(home / "reader.pem", key, "client.cnf"),
             (home / "server/cert.pem", home / "server/key.pem", "tls.cnf")]
    for cert, private, config in pairs:
        run("openssl", "req", "-x509", "-key", private, "-out", cert, "-days", "1",
            "-config", home / config, "-sha256")
    short_lived = [cert.read_bytes() for cert, _, _ in pairs]
    run(*init)
    renewed = [cert.read_bytes() for cert, _, _ in pairs]
    assert all(a != b for a, b in zip(short_lived, renewed))
    run(*init)
    assert renewed == [cert.read_bytes() for cert, _, _ in pairs]
    assert manifest == (home / "manifest.json").read_bytes()
    shutil.copyfile(home / "server/key.pem", key)
    mismatch = subprocess.run([*reader, "serve", "test.pst", instance], cwd=root, env=env, timeout=10)
    assert mismatch.returncode == 2
    run(*init)
    assert (home / "reader.pem").read_bytes() != renewed[0]
    compose = ["docker", "compose", "-f", "compose.pst.yaml"]
    ctx = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
    try:
        run(*compose, "up", "--build", "--wait")
        previous = None
        for _ in range(2):
            process = subprocess.Popen([*reader, "serve", "test.pst", instance], cwd=root, env=env)
            try:
                with imaplib.IMAP4_SSL("127.0.0.1", int(env["PST_IMAP_PORT"]), ssl_context=ctx, timeout=10) as client:
                    client.login("archive", (home / "password").read_text().strip())
                    for attempt in range(40):
                        assert process.poll() is None
                        status, names = client.list()
                        if status == "OK":
                            break
                        time.sleep(.25)
                    assert status == "OK", names
                    folders = re.findall(rb"Folder-[A-F0-9]{8}", b" ".join(names))
                    assert len(folders) == 2, names
                    results = []
                    for folder in folders:
                        status, counts = client.select(folder, readonly=True)
                        assert status == "OK"
                        validity = client.response("UIDVALIDITY")[1]
                        status, ids = client.uid("SEARCH", None, "ALL")
                        assert status == "OK" and len(ids[0].split()) == int(counts[0])
                        status, data = client.uid("FETCH", ids[0].split()[-1], "(BODY.PEEK[])")
                        assert status == "OK"
                        wire = data[0][1]
                        msg = email.message_from_bytes(wire, policy=default)
                        assert msg.get_body().get_content().startswith("<b>HTML ")
                        assert next(msg.iter_attachments()).get_payload(decode=True) == bytes([0,1,2,255])
                        if int(counts[0]) == 1:
                            assert msg["Message-ID"] == "<xyz@example.test>"
                            assert msg["Reply-To"] == "eve@example.test"
                            assert len(msg["To"].addresses) == 2
                            assert int(msg["Date"].datetime.timestamp()) == 1577836800
                            status, hits = client.uid("SEARCH", None, "SENTON", "01-Jan-2020")
                            assert status == "OK" and hits == ids
                        results.append((folder, validity, ids, wire))
                    assert previous is None or previous == results
                    previous = results
            finally:
                process.terminate()
                process.wait(timeout=10)
        print("PST IMAPS restart passed")
    finally:
        run(*compose, "down", "--rmi", "local")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=repo / ".local") as tmp:
        main(Path(tmp))
