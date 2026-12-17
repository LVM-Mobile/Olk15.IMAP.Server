"""Test the local fixture only. Never print credentials or message contents."""
import email
import imaplib
import ssl
from email.policy import default
from pathlib import Path

root = Path(__file__).resolve().parent / ".local"
context = ssl.create_default_context(cafile=str(root / "server/cert.pem"))
password = (root / "password").read_text().strip()


def connect():
    return imaplib.IMAP4_SSL("127.0.0.1", 19993, ssl_context=context, timeout=10)


def check(condition, reason):
    if not condition:
        raise RuntimeError(reason)


with connect() as client:
    try:
        client.login("other", password)
    except imaplib.IMAP4.error:
        pass
    else:
        raise RuntimeError("Unknown user authenticated")

with connect() as client:
    client.login("archive", password)
    check(client.list()[0] == "OK", "LIST failed")
    check(client.select("INBOX", readonly=True)[0] == "OK", "EXAMINE failed")
    validity = client.response("UIDVALIDITY")[1][0]
    status, data = client.uid("SEARCH", None, "ALL")
    check(status == "OK" and data[0], "No fixture")
    uid = data[0].split()[0]
    status, data = client.uid("FETCH", uid, "(BODY.PEEK[])")
    check(status == "OK", "Fetch failed")
    raw = data[0][1]
    fixture = root / "source/demo.olk15MsgSource"
    check(raw == fixture.read_bytes()[40:], "MIME mismatch")
    message = email.message_from_bytes(raw, policy=default)
    check(next(message.iter_attachments()).get_payload(decode=True) == b"OLK15\x00\xff", "Attachment mismatch")
    check(client.uid("FETCH", uid, "(BODY.PEEK[]<0.24>)")[1][0][1] == raw[:24], "Partial fetch mismatch")
    check(uid in client.uid("SEARCH", None, "SINCE", "01-Jan-2000")[1][0].split(), "SINCE failed")
    # Change one byte of our generated fixture while the same UID is selected.
    # The server must read again and reject the changed revision before a literal.
    with fixture.open("r+b") as synthetic:
        synthetic.seek(40)
        first = synthetic.read(1)
        try:
            synthetic.seek(40)
            synthetic.write(bytes([first[0] ^ 1]))
            synthetic.flush()
            status, data = client.uid("FETCH", uid, "(BODY.PEEK[])")
            check(status == "NO" and not any(isinstance(v, tuple) for v in data),
                  "Changed source returned data for a stale UID")
        finally:
            synthetic.seek(40)
            synthetic.write(first)
    check(client.uid("FETCH", uid, "(BODY.PEEK[])")[1][0][1] == raw, "Fixture restore failed")
    try:
        client.select("INBOX")
    except imaplib.IMAP4.readonly:
        client.select("INBOX", readonly=True)
    else:
        raise RuntimeError("SELECT did not report READ-ONLY")
    for action, reply in [
        ("STORE", client.uid("STORE", uid, "+FLAGS", r"(\Deleted)")),
        ("COPY", client.uid("COPY", uid, "INBOX")),
        ("APPEND", client.append("INBOX", None, None, raw)),
        ("CREATE", client.create("Forbidden")),
    ]:
        check(reply[0] == "NO", action + " accepted")
    print("IMAPS read and write-denial checks passed. UIDVALIDITY", int(validity), "UID", int(uid))
