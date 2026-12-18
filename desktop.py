"""Start the Mac reader for a locally configured Docker Desktop container."""
import argparse
import fcntl
import hashlib
import json
import os
from pathlib import Path
import signal
import socket
import subprocess
import sys

from desktop_account import paused, select_account

project = Path(__file__).resolve().parent
image = "olk15-imap-server:production"
docker = ["docker", "--context", "desktop-linux"]


def inspect_container(container):
    info, = json.loads(subprocess.check_output(
        [*docker, "container", "inspect", container], timeout=6, stderr=subprocess.DEVNULL))
    return info


def generation(name):
    info = inspect_container(name)
    state = info["State"]
    if not state["Running"] or state["Restarting"] or state["Paused"]:
        return None
    if paused.exists() and paused.read_text() == state["StartedAt"]:
        return None
    return info["Id"], state["StartedAt"]


def settings(container):
    info = inspect_container(container)
    expected = subprocess.check_output([*docker, "image", "inspect", "--format", "{{.Id}}", image], text=True, timeout=6).strip()
    config = info["Config"]
    if (info["Image"] != expected or config["Cmd"] != ["desktop"] or
            config["Entrypoint"] != ["/imap"] or not info["State"]["Running"]):
        sys.exit("Start a container from the current desktop image first.")
    mounts = info["Mounts"]
    if (len(mounts) != 1 or mounts[0]["Type"] != "bind" or mounts[0]["Destination"] != "/config"
            or Path(mounts[0]["Source"]) != project / ".local/live/server"):
        sys.exit("Only mount this project's .local/live/server at /config.")
    env = dict(pair.split("=", 1) for pair in config["Env"])
    return info["Id"], env, info["State"]["StartedAt"]


def connect(command, container, ledger):
    with socket.create_server(("127.0.0.1", 0)) as listener:
        listener.settimeout(0.5)
        env = dict(os.environ, OLK15_BRIDGE_PORT=str(listener.getsockname()[1]),
                   OLK15_DESKTOP_LEDGER=str(ledger))
        reader = subprocess.Popen(command, env=env)
        try:
            while reader.poll() is None:
                try:
                    channel, _ = listener.accept()
                except TimeoutError:
                    continue
                listener.close()
                with channel:
                    return subprocess.call([*docker, "exec", "-i", container, "/imap", "relay"],
                                           stdin=channel, stdout=channel)
            return reader.returncode
        finally:
            if reader.poll() is None:
                reader.terminate()
            reader.wait()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("container", nargs="?", default="olk15.imap.server")
    parser.add_argument("--automatic", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--account", type=int, help="Account ID when omitted in Docker Desktop")
    parser.add_argument("--probe", action="store_true", help="List account IDs and exit")
    args = parser.parse_args()
    os.chdir(project)
    container, env, started = settings(args.container)
    catalog = Path(env["OLK15_PROFILE_ROOT"]) / "Outlook.sqlite"
    command = ["dotnet", "bridge/bin/Release/net10.0/Bridge.dll"]
    if args.probe:
        return subprocess.call([*command, "--probe", str(catalog)])
    configured = env.get("OLK15_ACCOUNT_ID")
    if configured and args.account is not None:
        sys.exit("Account already set in Docker Desktop.")
    account = int(configured) if configured else args.account
    if args.automatic:
        account = select_account(catalog, configured, command, started)
        if generation(container) != (container, started):
            sys.exit("Container changed during setup.")
    if account is None or not 0 < account < 2**63:
        sys.exit("Use --probe to list IDs, then supply --account ID or OLK15_ACCOUNT_ID.")
    command.extend([str(catalog), str(account)])
    if env["OLK15_RECONSTRUCT"] == "true":
        command.append("--reconstruct")
    key = hashlib.sha256(f"{catalog}\n{account}".encode()).hexdigest()
    home = project / ".local/live"
    with (home / "desktop.lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            sys.exit("A desktop reader is already running.")
        status = connect(command, container, home / f"desktop-{key}.sqlite")
        if args.automatic and status == 3:
            paused.write_text(started)
            print("No eligible mail. Reader paused until container restart.", file=sys.stderr)
        return status


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, signal.default_int_handler)
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)
