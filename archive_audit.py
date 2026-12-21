"""User-run reconciliation of an approved Desktop UID ledger with a read-only PostgreSQL snapshot."""
import argparse
import collections
import contextlib
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import sqlite3
import subprocess
import sys

import desktop
from desktop_account import account_file


def read_ledger(path, identity):
    expected = hashlib.sha256(identity.encode()).hexdigest().upper()
    with contextlib.closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.execute("PRAGMA trusted_schema=OFF")
        db.execute("BEGIN")
        if db.execute("SELECT stamp FROM binding WHERE id=1").fetchone() != (expected,):
            raise ValueError("Ledger binding mismatch")
        rows = db.execute("SELECT lower(digest),count(*) FROM items WHERE active=1 GROUP BY lower(digest)")
        counts = collections.Counter(dict(rows))
        if not counts or any(key != '' and not re.fullmatch('[a-f0-9]{64}', key or '') for key in counts):
            raise ValueError("Invalid or empty ledger")
        return counts


def source():
    _, env, _ = desktop.settings("olk15.imap.server")
    catalog = Path(env["OLK15_PROFILE_ROOT"]) / "Outlook.sqlite"
    configured = env.get("OLK15_ACCOUNT_ID")
    choice = account_file(catalog, configured)
    if not choice.is_file() or choice.is_symlink():
        raise ValueError("No saved approval")
    account = int(choice.read_text())
    if account <= 0 or (configured and account != int(configured)):
        raise ValueError("Account mismatch")
    identity = f"{catalog}\n{account}"
    key = hashlib.sha256(identity.encode()).hexdigest()
    return read_ledger(Path(".local/live") / f"desktop-{key}.sqlite", identity)


def parse(lines):
    archive = collections.Counter()
    stats = {}
    done = False
    for line in lines:
        line = line.strip()
        if line == "AUDIT_DONE":
            done = True
        elif line == "ACCOUNT_MISMATCH":
            raise ValueError("Expected one account matching name, IMAP server and port")
        elif line.startswith(("SUMMARY ", "PARTS ")):
            stats.update(json.loads(line.split(" ", 1)[1]))
        elif line.startswith("HASH "):
            if not re.fullmatch(r"HASH [a-f0-9]{64} [1-9][0-9]*", line):
                raise ValueError("Invalid digest row")
            _, digest, count = line.split()
            archive[digest] += int(count)
    if not done or "ArchivedRows" not in stats or "Attachments" not in stats:
        raise ValueError("Incomplete report")
    return stats, archive


def reconcile(ledger, stats, archive):
    published = sum(ledger.values())
    ledger = ledger.copy()
    unresolved = ledger.pop("", 0)
    verified = published - unresolved
    stored = stats["ArchivedRows"]
    seen = sum(archive.values())
    if seen > stored:
        raise ValueError("Unexpected archive count")
    result = dict(stats, Published=published, NetGap=published-stored,
                  UnresolvedRows=unresolved, VerifiedRows=verified,
                  RepeatedPublishedPayloadRows=verified-len(ledger), StoredImapHashes=seen,
                  RowsWithoutImapHash=stored-seen)
    if seen:
        matched = sum((ledger & archive).values())
        result.update(MatchedHashRows=matched, PublishedRowsWithoutMatchingHash=verified-matched,
                      StoredHashesOutsideLedger=seen-matched, DistinctPublishedHashesNotSeen=len(ledger.keys()-archive.keys()))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ssh", required=True, help="user@Ubuntu-host")
    parser.add_argument("--account", required=True, help="MailArchiver account name")
    parser.add_argument("--host", required=True, help="IMAP server address in MailArchiver")
    parser.add_argument("--port", type=int, default=29993)
    parser.add_argument("--verify-parts", action="store_true", help="Rehash shared attachment payloads on Ubuntu")
    args = parser.parse_args()
    os.chdir(desktop.project)
    ledger = source()
    sql = Path("archive_audit.sql").read_text()
    command = ["sudo", "-p", "Ubuntu sudo password: ", "-u", "postgres", "psql",
               "-XqAt", "-P", "pager=off", "-v", "ON_ERROR_STOP=1", "-d", "MailArchiver",
               "-v", "account=" + args.account, "-v", "host=" + args.host,
               "-v", f"port={args.port}", "-v", f"deep={int(args.verify_parts)}"]
    # Leave SSH attached to the terminal for sudo. Feed SQL separately to psql.
    remote = "printf '%s' " + shlex.quote(sql) + " | " + shlex.join(command)
    print("Reading archive statistics over SSH. No mailbox connection is needed.", file=sys.stderr, flush=True)
    if not sys.stdin.isatty():
        sys.exit("Run this command from an interactive terminal.")
    with subprocess.Popen(["ssh", "-t", "-o", "StrictHostKeyChecking=yes", "--", args.ssh, remote],
                          stdout=subprocess.PIPE) as proc:
        def lines():
            line = bytearray()
            while byte := proc.stdout.read(1):
                line.extend(byte)
                if line.endswith(b"Ubuntu sudo password: "):
                    print("Ubuntu sudo password: ", end="", file=sys.stderr, flush=True)
                    line.clear()
                if byte == b"\n":
                    row = line.decode(errors="replace")
                    if row.startswith("SUMMARY "):
                        print("Checking attachment storage...", file=sys.stderr, flush=True)
                        yield row
                        yield from (part.decode(errors="replace") for part in proc.stdout)
                        return
                    yield row
                    line.clear()
        stats, archive = parse(lines())
        if proc.wait():
            raise ValueError("SSH or SQL failed")
    result = reconcile(ledger, stats, archive)
    result["LedgerChangedDuringAudit"] = ledger != source()
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (OSError, sqlite3.Error, ValueError, subprocess.SubprocessError) as exc:
        sys.exit(f"Audit failed ({type(exc).__name__}). Check Desktop approval, SSH, sudo and account settings.")
