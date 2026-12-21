"""Start the Mac reader for a locally configured Docker Desktop container."""
import argparse
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import select
import shutil
import signal
import socket
import subprocess
import sys
import threading
import time

from desktop_account import account_file, paused, select_account

project = Path(__file__).resolve().parent
image = "olk15-imap-server:production"
RECONNECT_GRACE = 30


def find_docker():
    command = shutil.which("docker")
    if command:
        return command
    bundled = Path("/Applications/Docker.app/Contents/Resources/bin/docker")
    for candidate in (Path.home() / ".docker/bin/docker", bundled):
        if candidate.is_file() and os.access(candidate, os.X_OK):
            return str(candidate)
    raise FileNotFoundError("Docker CLI not found; install Docker Desktop.")


def docker_command():
    return [find_docker(), "--context", "desktop-linux"]


def inspect_container(container):
    info, = json.loads(subprocess.check_output(
        [*docker_command(), "container", "inspect", container], timeout=6, stderr=subprocess.DEVNULL))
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
    expected = subprocess.check_output([*docker_command(), "image", "inspect", "--format", "{{.Id}}", image], text=True, timeout=6).strip()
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


def relay_diagnostics(pipe):
    # Docker CLI errors may contain local paths. Forward only known relay fields.
    pattern = re.compile(rb"relay stage=(?:dial|connect|stop)(?: direction=(?:stdin|reader))?"
                         rb" duration=[0-9.hms]+(?: exit_code=[01])?(?: error=[*a-zA-Z.<>]+)?"
                         rb"(?: retry=[0-9.hms]+)?")
    with pipe:
        for line in pipe:
            if pattern.fullmatch(line.strip()):
                print(line.decode("ascii").strip(), file=sys.stderr, flush=True)


def relay_reader(channel, container, reader, listener):
    started = time.monotonic()
    with channel:
        relay = subprocess.Popen([*docker_command(), "exec", "-i", container, "/imap", "relay"],
                                 stdin=channel, stdout=channel, stderr=subprocess.PIPE)
    diagnostics = threading.Thread(target=relay_diagnostics, args=(relay.stderr,), daemon=True)
    diagnostics.start()
    print(f"stage=exec elapsed_ms={int(1000*(time.monotonic()-started))}", file=sys.stderr, flush=True)
    try:
        while reader.poll() is None:
            try:
                return relay.wait(timeout=0.5)
            except subprocess.TimeoutExpired:
                # A new bridge connection means its previous TLS channel timed out.
                # Reap a wedged docker exec before attaching the next channel.
                if select.select([listener], [], [], 0)[0]:
                    print("stage=relay error=Superseded", file=sys.stderr)
                    return None
        return reader.returncode
    finally:
        if relay.poll() is None:
            relay.terminate()
            try:
                relay.wait(timeout=2)
            except subprocess.TimeoutExpired:
                relay.kill()
                relay.wait()
        diagnostics.join(timeout=1)
        print(f"stage=relay elapsed_ms={int(1000*(time.monotonic()-started))} exit={relay.returncode}",
              file=sys.stderr, flush=True)


def connect(command, container, ledger, container_name=None):
    with socket.create_server(("127.0.0.1", 0)) as listener:
        listener.settimeout(1)
        env = dict(os.environ, OLK15_BRIDGE_PORT=str(listener.getsockname()[1]),
                   OLK15_DESKTOP_LEDGER=str(ledger))
        env["OLK15_DESKTOP_RECONNECT"] = "1"
        started = time.monotonic()
        reader = subprocess.Popen(command, env=env)
        disconnected_at = None
        try:
            while reader.poll() is None:
                if container_name is not None:
                    try:
                        active = generation(container_name)
                    except (OSError, subprocess.SubprocessError):
                        active = None
                    if active is not None and active[0] != container:
                        return 0
                    if active is None:
                        if disconnected_at is None:
                            disconnected_at = time.monotonic()
                            print("Proxy stopped or unavailable. Keeping the reader warm briefly.", file=sys.stderr)
                        if time.monotonic() - disconnected_at >= RECONNECT_GRACE:
                            return 0
                        time.sleep(1)
                        continue
                    disconnected_at = None
                try:
                    channel, _ = listener.accept()
                    print(f"stage=accept elapsed_ms={int(1000*(time.monotonic()-started))}", file=sys.stderr, flush=True)
                except TimeoutError:
                    continue
                try:
                    relay_reader(channel, container, reader, listener)
                except OSError as error:
                    print(f"stage=exec error={type(error).__name__}", file=sys.stderr)
                if reader.poll() is not None:
                    return reader.returncode
                started = time.monotonic()
                print("Reader relay disconnected. Reconnecting with the existing index.", file=sys.stderr)
                time.sleep(0.5)
            return reader.returncode
        finally:
            if reader.poll() is None:
                reader.terminate()
            reader.wait()


verified_bridge = project / "bridge/bin/verified/Bridge.dll"


def recovery_flag(catalog, account):
    return account_file(catalog, account).with_suffix(".verified-cache")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("container", nargs="?", default="olk15.imap.server")
    parser.add_argument("--automatic", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("--account", type=int, help="Account ID when omitted in Docker Desktop")
    parser.add_argument("--probe", action="store_true", help="List account IDs and exit")
    parser.add_argument("--inventory", action="store_true", help="Report counts for the previously approved account")
    parser.add_argument("--verified-cache", choices=("on", "off"), help="Set verified recovery for the next start")
    args = parser.parse_args()
    if args.verified_cache and (args.automatic or args.probe or args.inventory or args.account is not None):
        parser.error("--verified-cache uses the approved Docker Desktop account")
    if args.inventory and (args.automatic or args.probe or args.account is not None):
        parser.error("--inventory uses the approved Docker Desktop account")
    os.chdir(project)
    container, env, started = settings(args.container)
    catalog = Path(env["OLK15_PROFILE_ROOT"]) / "Outlook.sqlite"
    command = ["dotnet", "bridge/bin/Release/net10.0/Bridge.dll"]
    if args.probe:
        return subprocess.call([*command, "--probe", str(catalog)])
    configured = env.get("OLK15_ACCOUNT_ID")
    if args.inventory or args.verified_cache:
        choice = account_file(catalog, configured)
        if not choice.is_file() or choice.is_symlink():
            sys.exit("No saved approval for this Desktop account.")
        account = choice.read_text().strip()
        if not account.isdecimal() or not 0 < int(account) < 2**63 or configured and int(configured) != int(account):
            sys.exit("Invalid or mismatched account selection.")
        if args.verified_cache:
            flag = recovery_flag(catalog, int(account))
            if args.verified_cache == "on":
                if env["OLK15_RECONSTRUCT"] != "true" or not verified_bridge.is_file():
                    sys.exit("Enable reconstruction and build the verified cache bridge first.")
                flag.touch(exist_ok=True)
            else:
                flag.unlink(missing_ok=True)
            print("Verified cache", args.verified_cache, "for the next reader start. Restart the container to apply.")
            return 0
        bridge = project / ".local/inventory-build/Bridge.dll"
        if not bridge.is_file():
            sys.exit("Build the inventory bridge first.")
        os.execvp("dotnet", ["dotnet", str(bridge), "--inventory-live", str(catalog.parent), account])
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
        if recovery_flag(catalog, account).is_file():
            if not verified_bridge.is_file():
                sys.exit("Build the verified cache bridge before starting this account.")
            command[1] = str(verified_bridge)
            command.append("--verified-cache")
    key = hashlib.sha256(f"{catalog}\n{account}".encode()).hexdigest()
    home = project / ".local/live"
    with (home / "desktop.lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            sys.exit("A desktop reader is already running.")
        print("Building the initial reader index. IMAP folders are unavailable until the reader connects.",
              file=sys.stderr, flush=True)
        return connect(command, container, home / f"desktop-{key}.sqlite",
                       args.container if args.automatic else None)


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, signal.default_int_handler)
    try:
        sys.exit(main())
    except KeyboardInterrupt:
        sys.exit(130)
