"""Read-only UID planning experiment on the isolated Olk15 test endpoint."""
import argparse
import imaplib
from pathlib import Path
import re
import ssl
import time

HOME = Path(__file__).resolve().parent / ".local"


def require(condition):
    if not condition:
        raise RuntimeError("Unexpected test server response or changed snapshot")


def plan(saved, current, *, full=False, incomplete=False):
    """Return a bounded inclusive UID range, 'all' for reconciliation, or None to skip."""
    validity, end = current
    if (full or incomplete or not saved or not validity or not end or
            not saved[1] or saved[0] != validity or saved[1] > end):
        return "all"
    if saved[1] == end:
        return None
    return f"{saved[1]}:{end-1}"


def folders(client):
    status, data = client.list()
    require(status == "OK")
    names = [row.rsplit(b" ", 1)[-1].strip(b'"').decode("ascii") for row in data]
    require("Recovered-Cache" in names and all(re.fullmatch(
        r"INBOX|Folder-[0-9]+|Unmapped|Recovered-Cache", name) for name in names))
    return names


def snapshot(client, name):
    require(client.select(name, readonly=True)[0] == "OK")
    pair = tuple(int(client.response(k)[1][0]) for k in ("UIDVALIDITY", "UIDNEXT"))
    require(min(pair) > 0)
    return pair


def search(client, *criteria):
    status, data = client.uid("SEARCH", None, *criteria)
    require(status == "OK")
    return set(map(int, data[0].split()))


def run(host, since, previous):
    context = ssl.create_default_context(cafile=str(HOME / "server/cert.pem"))
    with imaplib.IMAP4_SSL(host, 19993, ssl_context=context, timeout=30) as client:
        client.login("archive", (HOME / "password").read_text().strip())
        baseline = {}
        total = recent = byte_count = delta = 0
        for name in folders(client):
            current = snapshot(client, name)
            baseline[name] = current
            ids = search(client, "ALL")
            recent_ids = search(client, "SINCE", since)
            require(recent_ids <= ids and all(0 < uid < current[1] for uid in ids))
            total += len(ids)
            recent += len(recent_ids)
            if recent_ids:
                status, rows = client.uid("FETCH", ",".join(map(str, sorted(recent_ids))), "(UID RFC822.SIZE)")
                require(status == "OK")
                sizes = {int(re.search(rb"UID (\d+)", row)[1]): int(re.search(rb"RFC822.SIZE (\d+)", row)[1]) for row in rows}
                require(sizes.keys() == recent_ids)
                byte_count += sum(sizes.values())
            if previous:
                require(previous <= current[1])
                interval = plan((current[0], previous), current)
                found = search(client, "UID", interval) if interval else set()
                require(found == {uid for uid in ids if uid >= previous})
                delta += len(found)
        print(f"folders={len(baseline)} all={total} since={since} candidates={recent} MIME_bytes={byte_count}")
        if previous:
            print(f"simulated_previous_UIDNEXT={previous} candidates={delta}")
        for _ in range(3):
            start = time.monotonic()
            names = folders(client)
            require(set(names) == set(baseline))
            for name in names:
                require(plan(baseline[name], snapshot(client, name)) is None)
            print(f"unchanged LIST+EXAMINE={(time.monotonic()-start)*1000:.1f}ms body_fetches=0")
        require(client.logout()[0] == "BYE")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--lan", action="store_true")
    parser.add_argument("--since", required=True)
    parser.add_argument("--previous", type=int)
    args = parser.parse_args()
    require(re.fullmatch(r"[0-9]{1,2}-[A-Za-z]{3}-[0-9]{4}", args.since))
    require(args.previous is None or args.previous > 0)
    run((HOME / "lan-ip").read_text().strip() if args.lan else "127.0.0.1", args.since, args.previous)
