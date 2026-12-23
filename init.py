"""Create private local credentials and a synthetic OLK15 source on macOS."""
import hashlib
import ipaddress
import os
import re
import sys
import ssl
from pathlib import Path
import secrets
import subprocess
from email.message import EmailMessage
from email.policy import SMTP

os.umask(0o077)
root = Path(__file__).resolve().parent / ".local"
pst = len(sys.argv) == 3 and sys.argv[1] == "--pst"
if pst and not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,31}", sys.argv[2]):
    sys.exit("Invalid PST instance name")
if pst and os.environ.get("PST_STATE_ROOT"):
    root = Path(os.environ["PST_STATE_ROOT"])
    if not root.is_absolute():
        sys.exit("PST_STATE_ROOT must be an absolute directory")
    # A custom parent may be shared. Only the instance directory is private.
    root.mkdir(exist_ok=True, parents=True)
else:
    root.mkdir(exist_ok=True)
    root.chmod(0o700)
live = pst or sys.argv[1:] == ["--live"]
test_data = sys.argv[1:] == ["--test-data"]
if sys.argv[1:] and not (live or test_data):
    sys.exit("Usage: init.py [--live|--test-data|--pst INSTANCE]")
if live:
    root = root / ("pst-" + sys.argv[2] if pst else "live")
    root.mkdir(exist_ok=True)
    root.chmod(0o700)
server = root / "server"
server.mkdir(exist_ok=True)
password = root / "password"
if not password.exists():
    with password.open("x") as out:
        out.write(secrets.token_urlsafe(32) + "\n")
(server / "digest").write_bytes(hashlib.sha256(password.read_bytes().strip()).digest())
lan = None if pst else os.environ.get("OLK15_LAN_IP" if live else "OLK15_DEMO_LAN_IP")
extra = ""
if lan:
    ip = ipaddress.IPv4Address(lan)
    if not ip.is_private or ip.is_loopback or ip.is_unspecified:
        sys.exit("Expected a private LAN address")
    extra = f",IP:{ip}"


def needs_renewal(certificate, key):
    if not certificate.is_file() or not key.is_file():
        return True
    try:
        # Validate both the key and its association with the certificate.
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(certificate, key, password=lambda: "")
    except (OSError, ValueError):
        return True
    check = subprocess.run(["openssl", "x509", "-in", str(certificate), "-noout",
                            "-checkend", str(7 * 86400)], capture_output=True)
    return check.returncode != 0


cert = server / "cert.pem"
if needs_renewal(cert, server / "key.pem") or (lan and not (root / "lan-ip").exists()) or (
        lan and (root / "lan-ip").read_text().strip() != lan):
    config = root / "tls.cnf"
    config.write_text(f"""[req]
distinguished_name = dn
prompt = no
x509_extensions = extensions
[dn]
CN = localhost
[extensions]
subjectAltName = DNS:localhost,DNS:imap,DNS:host.docker.internal,IP:127.0.0.1{extra}
extendedKeyUsage = serverAuth
""")
    subprocess.run(["openssl", "req", "-x509", "-nodes", "-newkey", "rsa:2048",
                    "-sha256", "-days", "90", "-config", str(config),
                    "-keyout", str(server / "key.pem"), "-out", str(server / "cert.pem")],
                   check=True, stderr=subprocess.PIPE)

    if lan:
        (root / "lan-ip").write_text(lan)

# Docker's non-root UID differs from the host UID. Only the two child trees
# are mounted. Their parent on the host stays mode 0700.
server.chmod(0o755)
for name in ["digest", "cert.pem", "key.pem"]:
    (server / name).chmod(0o644)
if live or test_data:
    if needs_renewal(root / "reader.pem", root / "reader.key"):
        config = root / "client.cnf"
        config.write_text("""[req]
distinguished_name = dn
prompt = no
x509_extensions = extensions
[dn]
CN = olk15-reader
[extensions]
extendedKeyUsage = clientAuth
""")
        subprocess.run(["openssl", "req", "-x509", "-nodes", "-newkey", "rsa:2048",
                        "-sha256", "-days", "90", "-config", str(config),
                        "-keyout", str(root / "reader.key"), "-out", str(root / "reader.pem")],
                       check=True, stderr=subprocess.PIPE)
    (server / "reader.pem").write_bytes((root / "reader.pem").read_bytes())
    (server / "reader.pem").chmod(0o644)
    if live:
        location = root if pst else Path(".local/live")
        print(f"IMAPS account archive initialized. Password file: {location / 'password'}")
        sys.exit(0)

source = root / "source"
source.mkdir(exist_ok=True)
source.chmod(0o755)
fixture = source / "demo.olk15MsgSource"
if not fixture.exists() or not (server / "fixture.sha256").exists():
    msg = EmailMessage(policy=SMTP)
    msg["From"] = "reader@example.invalid"
    msg["To"] = "archive@example.invalid"
    msg["Subject"] = "OLK15 local test"
    msg["Date"] = "Wed, 01 Jan 2025 00:00:00 +0000"
    msg["Message-ID"] = "<smoke@example.invalid>"
    msg.set_content("Synthetic IMAP test.")
    msg.add_attachment(b"OLK15\x00\xff", maintype="application", subtype="octet-stream", filename="test.bin")
    msg.set_boundary("olk15-smoke")
    header = bytearray(40)
    header[:8] = bytes.fromhex("d00d0000017f0000")
    header[8], header[12] = 2, 3
    header[32:36] = b"crSM"
    fixture.write_bytes(header + msg.as_bytes())
    fixture.chmod(0o644)
    pin = server / "fixture.sha256"
    pin.write_bytes(hashlib.sha256(fixture.read_bytes()).digest())
    pin.chmod(0o644)
print("Local account archive initialized. Password file: .local/password")
