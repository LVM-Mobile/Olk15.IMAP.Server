"""Use the Compose test mount as the native reader's working folder."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys

project = Path(__file__).resolve().parent


def configured_root():
    config = subprocess.check_output(
        ["docker", "compose", "-f", "compose.testdata.yaml", "config", "--format", "json"],
        cwd=project,
    )
    volumes = json.loads(config)["services"]["imap"]["volumes"]
    mount, = (v for v in volumes if v["target"] == "/test-data")
    if mount["type"] != "bind" or not mount["read_only"]:
        raise ValueError("Expected a read-only test folder")
    root = Path(os.path.abspath(mount["source"]))
    if not (root / "Outlook.copy.sqlite").is_file() or not (root / "Message Sources").is_dir():
        raise ValueError("Expected Outlook.copy.sqlite and Message Sources in OLK15_TEST_ROOT")
    return root


def ledger_path(root):
    name = "uids.sqlite"
    if root != project.parent / "Olk15-TestData":
        name = "uids-" + hashlib.sha256(str(root).encode()).hexdigest().upper() + ".sqlite"
    return project / ".local" / name


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit("Usage: python3 testdata.py COMMAND [ARG ...]")
    os.chdir(project)
    os.environ["OLK15_TEST_ROOT"] = str(configured_root())
    os.execvp(sys.argv[1], sys.argv[1:])
