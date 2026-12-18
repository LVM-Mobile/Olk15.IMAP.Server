import logging
import os
import signal
import subprocess
import sys
import threading
import time
from pathlib import Path
from desktop import generation

NAME = "olk15.imap.server"
ROOT = Path(__file__).resolve().parent
POLL_INTERVAL = 5
MAX_BACKOFF = 60
SHUTDOWN_TIMEOUT = 5
stopping = threading.Event()
log = logging.getLogger("desktop_agent")


def request_stop(_signum, _frame):
    stopping.set()


def terminate(child):
    if child.poll() is not None:
        return
    child.terminate()
    try:
        child.wait(timeout=SHUTDOWN_TIMEOUT)
    except subprocess.TimeoutExpired:
        log.warning("Reader did not stop in time")
        try:
            os.killpg(child.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        except PermissionError:
            child.kill()
        child.wait()


def main(name):
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    for sig in (signal.SIGTERM, signal.SIGINT):
        signal.signal(sig, request_stop)
    active, child, state = None, None, None
    backoff, retry_at = POLL_INTERVAL, 0.0
    try:
        while not stopping.is_set():
            try:
                latest = generation(name)
            except (subprocess.SubprocessError, OSError):
                latest = None
            eligible = latest is not None
            if eligible != state:
                log.info("Watching container %s", "running" if eligible else "idle")
                state = eligible
            if latest != active:
                if child is not None:
                    terminate(child)
                    child = None
                active = latest
                backoff, retry_at = POLL_INTERVAL, 0.0
            if active is not None:
                if child is not None and child.poll() is not None:
                    status = child.returncode
                    child = None
                    log.warning("Reader exited (%s), retrying in %ss", status, backoff)
                    retry_at = time.monotonic() + backoff
                    backoff = min(backoff * 2, MAX_BACKOFF)
                if child is None and not stopping.is_set() and time.monotonic() >= retry_at:
                    try:
                        child = subprocess.Popen(
                            [sys.executable, "-u", "desktop.py", "--automatic", active[0]],
                            cwd=ROOT, start_new_session=True,
                        )
                    except (subprocess.SubprocessError, OSError):
                        log.warning("Reader start failed, retrying in %ss", backoff)
                        retry_at = time.monotonic() + backoff
                        backoff = min(backoff * 2, MAX_BACKOFF)
                    else:
                        log.info("Reader started")
            stopping.wait(POLL_INTERVAL)
    finally:
        if child is not None:
            terminate(child)
        log.info("Agent stopped")


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) == 2 else NAME)
