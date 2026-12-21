"""Integration test for the Mac supervisor using a generated profile only."""
import contextlib
import fcntl
import imaplib
import os
from pathlib import Path
import shutil
import signal
import sqlite3
import ssl
import subprocess
import sys
import tempfile
import time
from unittest.mock import patch

import desktop_account
from desktop import find_docker
from integration import docker, generate, here


def wait(check, timeout=40):
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        if check():
            return
        time.sleep(0.5)
    raise RuntimeError("Timed out waiting for the synthetic reader")


def test_docker_discovery():
    with tempfile.TemporaryDirectory() as tmp:
        home = Path(tmp)
        binary = home / ".docker/bin/docker"
        binary.parent.mkdir(parents=True)
        binary.touch(mode=0o700)
        with patch("desktop.shutil.which", return_value=None), patch("desktop.Path.home", return_value=home):
            assert find_docker() == str(binary)


def run():
    test_docker_discovery()
    with tempfile.TemporaryDirectory(prefix="OLK agent ") as tmp:
        root = Path(tmp).resolve()
        name = f"olk15-synthetic-{os.getpid()}"
        for script in ("desktop.py", "desktop_account.py", "desktop_agent.py", "init.py"):
            shutil.copyfile(here / script, root / script)
        (root / "bridge").symlink_to(here / "bridge", target_is_directory=True)
        subprocess.run([sys.executable, root / "init.py", "--live"], cwd=root, check=True)
        home = root / ".local/live"
        tls = ssl.create_default_context(cafile=str(home / "server/cert.pem"))
        password = (home / "password").read_text().strip()
        catalog = root / "Outlook.sqlite"
        with contextlib.closing(sqlite3.connect(catalog)) as db:
            generate(db, root)
            db.rollback()
            with patch.multiple(desktop_account, home=home, paused=home / "paused-start"):
                with patch.object(desktop_account, "dialog", return_value=""), contextlib.suppress(SystemExit):
                    desktop_account.select_account(catalog, None, [], "cancelled")
                assert (home / "paused-start").read_text() == "cancelled"
                command = ["dotnet", str(here / "bridge/bin/Release/net10.0/Bridge.dll")]
                with patch.object(desktop_account, "dialog", side_effect=lambda _, *items: items[0] if items[0].startswith("ID ") else "OK"):
                    assert desktop_account.select_account(catalog, None, command, "approved") == 1
            container = docker("create", "--name", name, "--read-only", "--cap-drop=ALL",
                               "-v", f"{home}/server:/config:ro", "-p", "127.0.0.1::19993",
                               "-e", f"OLK15_PROFILE_ROOT={root}", "olk15-imap-server:production")
            try:
                test_lifecycle(root, container, name, tls, password)
            finally:
                docker("rm", "-f", container)


def test_lifecycle(root, container, name, tls, password):
    def mailbox_signature():
        port = int(docker("port", container, "19993").split(":")[-1])
        try:
            with imaplib.IMAP4_SSL("127.0.0.1", port, ssl_context=tls, timeout=4) as client:
                client.login("archive", password)
                if client.select("Folder-10", readonly=True) != ("OK", [b"3"]):
                    return None
                status, uids = client.uid("SEARCH", None, "ALL")
                assert status == "OK"
                return client.response("UIDVALIDITY")[1], uids
        except (OSError, imaplib.IMAP4.error):
            return None

    def health_status():
        return docker("inspect", "-f", "{{.State.Health.Status}}", container)

    def reader_ready():
        return health_status() == "healthy" and mailbox_signature() is not None

    def idle():
        with (root / ".local/live/desktop.lock").open("a") as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                return True
            except BlockingIOError:
                return False

    docker("start", container)
    wait(lambda: health_status() == "unhealthy")
    result = subprocess.run(["docker", "exec", container, "/imap", "reader-status"],
                            capture_output=True, text=True, timeout=5)
    assert (result.returncode, result.stdout.strip()) == (1, "waiting-for-reader")
    assert mailbox_signature() is None
    docker("stop", "-t", "1", container)

    log = root / "supervisor.log"
    with log.open("w") as output:
        process = subprocess.Popen([sys.executable, "-u", "desktop_agent.py", name], cwd=root,
                                   stdout=output, stderr=subprocess.STDOUT)
    try:
        time.sleep(2)
        assert process.poll() is None and idle()
        docker("start", container)
        wait(reader_ready)
        signature = mailbox_signature()
        assert signature is not None
        assert docker("exec", container, "/imap", "reader-status") == "ready"
        assert log.read_text().count("Metadata rows=") == 1

        docker("restart", "-t", "1", container)
        wait(reader_ready)
        assert mailbox_signature() == signature
        assert log.read_text().count("Metadata rows=") == 1

        docker("stop", "-t", "1", container)
        wait(lambda: "Keeping the reader warm briefly." in log.read_text())
        assert not idle()
        docker("start", container)
        wait(reader_ready)
        assert mailbox_signature() == signature
        assert log.read_text().count("Metadata rows=") == 1

        processes = [line.split(maxsplit=2) for line in
                     subprocess.check_output(["ps", "-ax", "-o", "pid=,ppid=,comm="], text=True).splitlines()]
        launcher, = [int(pid) for pid, parent, _ in processes if int(parent) == process.pid]
        reader, = [int(pid) for pid, parent, command in processes
                   if int(parent) == launcher and Path(command).name == "dotnet"]
        os.kill(reader, signal.SIGKILL)
        wait(lambda: "Startup index restored=3 reconstructed=0" in log.read_text() and reader_ready())
        assert mailbox_signature() == signature

        docker("stop", "-t", "1", container)
        wait(idle, timeout=45)
        assert process.poll() is None
        ledger, = (root / ".local/live").glob("desktop-*.sqlite")
        ledger.unlink()
        with contextlib.closing(sqlite3.connect(root / "Outlook.sqlite")) as fixture:
            fixture.execute("UPDATE Mail SET Record_AccountUID=3 WHERE Record_AccountUID=1")
            fixture.commit()
        docker("start", container)
        stamp = docker("inspect", "-f", "{{.State.StartedAt}}", container)
        wait(lambda: "No eligible mail yet" in log.read_text())
        assert idle()
        assert process.poll() is None
        with contextlib.closing(sqlite3.connect(root / "Outlook.sqlite")) as fixture:
            fixture.execute("UPDATE Mail SET Record_AccountUID=1 WHERE Record_AccountUID=3")
            fixture.commit()
        wait(reader_ready, timeout=90)
        assert docker("inspect", "-f", "{{.State.StartedAt}}", container) == stamp
    finally:
        process.terminate()
        process.wait(timeout=15)
    assert idle()
    print("Reader readiness, warm restarts with stable UIDs, stop cleanup, and empty-scan recovery passed.")


if __name__ == "__main__":
    run()
