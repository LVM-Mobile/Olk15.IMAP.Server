"""Integration test for the Mac supervisor using a generated profile only."""
import contextlib
import fcntl
import imaplib
import os
from pathlib import Path
import shutil
import sqlite3
import ssl
import subprocess
import sys
import tempfile
import time
from unittest.mock import patch

import desktop_account
from integration import docker, generate, here


def wait(check, timeout=40):
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        if check():
            return
        time.sleep(0.5)
    raise RuntimeError("Timed out waiting for the synthetic reader")


def run():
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
    def ready():
        port = int(docker("port", container, "19993").split(":")[-1])
        try:
            with imaplib.IMAP4_SSL("127.0.0.1", port, ssl_context=tls, timeout=4) as client:
                client.login("archive", password)
                return client.select("Folder-10", readonly=True) == ("OK", [b"2"])
        except (OSError, imaplib.IMAP4.error):
            return False

    def idle():
        with (root / ".local/live/desktop.lock").open("a") as lock:
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                return True
            except BlockingIOError:
                return False

    process = subprocess.Popen([sys.executable, "-u", "desktop_agent.py", name], cwd=root)
    try:
        time.sleep(2)
        assert process.poll() is None and idle()
        docker("start", container)
        wait(ready)
        docker("restart", "-t", "1", container)
        wait(ready)
        docker("stop", "-t", "1", container)
        wait(idle)
        assert process.poll() is None
        docker("start", container)
        wait(ready)
        docker("stop", "-t", "1", container)
        wait(idle)
        (root / "Message Sources").rename(root / "Withheld Sources")
        docker("start", container)
        stamp = docker("inspect", "-f", "{{.State.StartedAt}}", container)
        wait(lambda: (root / ".local/live/paused-start").read_text() == stamp)
        wait(idle)
        assert process.poll() is None
    finally:
        process.terminate()
        process.wait(timeout=15)
    assert idle()
    print("Agent idle, start, restart, stop, reconnect and cleanup passed.")


if __name__ == "__main__":
    run()
