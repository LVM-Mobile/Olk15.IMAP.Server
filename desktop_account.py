"""One-time macOS approval for a desktop profile and account."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys

home = Path(".local/live")
paused = home / "paused-start"


def dialog(source, *values):
    result = subprocess.run(["/usr/bin/osascript", "-e", source, *values],
                            capture_output=True, text=True)
    return result.stdout.strip() if result.returncode == 0 else ""


def account_file(catalog, configured):
    key = hashlib.sha256(f"{catalog}\n{configured or ''}".encode()).hexdigest()
    return home / f"account-{key}"


def select_account(catalog, configured, command, started):
    choice = account_file(catalog, configured)
    if choice.exists():
        return int(choice.read_text())

    def defer():
        paused.write_text(started)
        sys.exit("Reader paused until the next container restart.")

    approved = dialog("""
        on run argv
            set prompt to "Allow the Mac reader to open this Outlook catalog?" & return & item 1 of argv & return & item 2 of argv & return & "The selected account will be available over IMAPS when this container runs."
            display dialog prompt with title "OLK15 IMAP" buttons {"Cancel", "Continue"} default button "Cancel"
            return "OK"
        end run
    """, str(catalog), f"Account {configured}" if configured else "Choose an account after the scan.")
    if approved != "OK":
        defer()
    if configured:
        account = int(configured)
    else:
        try:
            summary = json.loads(subprocess.check_output([*command, "--probe", str(catalog)]))
        except subprocess.CalledProcessError:
            dialog('display alert "OLK15 IMAP" message "Cannot read the catalog. Check the Data folder and Mac access permissions, then restart the container."')
            defer()
        options = {f"ID {a['AccountId']}   •   {a['Messages']} messages   •   {a['Folders']} folders":
                   a["AccountId"] for a in summary["Accounts"] if (a["AccountId"] or 0) > 0}
        if not options:
            dialog('display alert "OLK15 IMAP" message "No mail account found. Check the selected profile, then restart the container."')
            defer()
        selected = dialog("""
            on run argv
                set answer to choose from list argv with title "OLK15 IMAP" with prompt "Select the Outlook account to share read-only"
                if answer is false then return ""
                return item 1 of answer
            end run
        """, *options)
        if selected not in options:
            defer()
        account = options[selected]
    choice.write_text(str(account))
    return account
