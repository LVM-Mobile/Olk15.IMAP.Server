"""Install or remove the current user's Docker Desktop reader LaunchAgent."""
import argparse
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys

from desktop import find_docker

project = Path(__file__).resolve().parent
label = "local.olk15.desktop-reader"
domain = f"gui/{os.getuid()}"
plist = Path.home() / "Library/LaunchAgents" / f"{label}.plist"


def job():
    paths = []
    try:
        paths.append(str(Path(find_docker()).parent))
    except FileNotFoundError as error:
        sys.exit(str(error))
    binary = shutil.which("dotnet")
    if not binary:
        sys.exit("Missing dotnet")
    paths.append(str(Path(binary).parent))
    log = str(project / ".local/desktop-agent.log")
    return {
        "Label": label,
        "ProgramArguments": [sys.executable, "-u", str(project / "desktop_agent.py")],
        "WorkingDirectory": str(project),
        "EnvironmentVariables": {"PATH": ":".join([*paths, "/usr/bin:/bin:/usr/sbin:/sbin"])},
        "RunAtLoad": True,
        "KeepAlive": True,
        "LimitLoadToSessionType": "Aqua",
        "ThrottleInterval": 15,
        "StandardOutPath": log,
        "StandardErrorPath": log,
        "Umask": 0o077,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--remove", action="store_true")
    args = parser.parse_args()
    if sys.platform != "darwin" or os.getuid() == 0:
        sys.exit("Run from the logged-in Mac user account.")
    if plist.exists():
        existing = plistlib.loads(plist.read_bytes())
        if existing["WorkingDirectory"] != str(project):
            sys.exit("Another installation owns this job.")
    if not args.remove:
        data = plistlib.dumps(job())
        for name in ("desktop_agent.py", "bridge/bin/Release/net10.0/Bridge.dll"):
            if not (project / name).is_file():
                sys.exit(f"Missing {name}")
    target = f"{domain}/{label}"
    if subprocess.run(["launchctl", "print", target], capture_output=True).returncode == 0:
        subprocess.run(["launchctl", "bootout", target], check=True)
    if args.remove:
        plist.unlink(missing_ok=True)
        return
    plist.parent.mkdir(parents=True, exist_ok=True)
    (project / ".local").mkdir(mode=0o700, exist_ok=True)
    plist.write_bytes(data)
    subprocess.run(["plutil", "-lint", str(plist)], check=True)
    subprocess.run(["launchctl", "bootstrap", domain, str(plist)], check=True)


if __name__ == "__main__":
    main()
