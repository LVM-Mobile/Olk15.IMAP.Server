# Olk15.IMAP

A local, read-only IMAP bridge for **classic Outlook for Mac**. A native .NET reader
opens OLK15 files on demand. A Go server in Docker exposes verified messages over
IMAPS for Mail-Archiver or another local client. This is experimental software.
The end-to-end tests use generated profiles. Verify coverage before relying on it
for a backup.

There is no Maildir, EML spool or attachment cache. The reader temporarily backs
up Outlook.sqlite for each scan and keeps a separate SQLite ledger of identifiers,
times and digests. Source files stay on the Mac. Only the authenticated IMAP client
should persist message bodies and attachments.

## Requirements

- macOS with Docker Desktop, Go 1.24 or newer, Make, Python 3.10+, OpenSSL and
  the .NET 10 SDK or newer with the .NET 10 runtime.
- The system sqlite3 and sandbox-exec tools for protected capture. The reader
  refuses to fall back to an unprotected capture.
- A trusted classic profile with a populated Mail table, Folders, Blocks and
  Mail_OwnedBlocks. Grant the reader only the file access it needs. Never run as root.

Run commands from the repository root. No sibling repository is required.

## Try the demonstration

```sh
make up
make smoke
dotnet run --file Interop.cs
make down
```

The demo uses one synthetic message and a binary attachment on 127.0.0.1:19993.
Its credentials are separate from live mode. The smoke test briefly changes
the synthetic input to check stale-read denial. Do not mount real files here.

## Serve an isolated test dataset

Use only a trusted, single-account test fixture. Set the Mac folder in
`.env` beside `compose.testdata.yaml`. The default is `../Olk15-TestData`.

```dotenv
OLK15_TEST_ROOT="/Users/Vladimir/Projects/Olk15-TestData"
```

In Docker Desktop open **Containers → olk15-imap → imap → Bind mounts**.
The host folder maps to `/test-data` read-only. The native macOS reader
uses the same host path resolved by Compose. The image contains no mail.
Stop the previous reader and rerun `make test-data` after changing the path.
A container restart alone cannot change a bind mount. Each path gets its own
UID ledger under `.local/`. The default folder keeps its original ledger.
For direct bridge commands prefix the command with `python3 testdata.py`
to apply the Compose settings.
Keep its offline `Outlook.copy.sqlite` and `Message Sources/` unchanged during
the run. The native reader opens the existing catalog read-only and indexes
sources at startup. Restart the reader to rescan.

Run `make test-data` in the foreground with the demo stopped. This reuses the
demo port, credentials and UID ledger, retaining the synthetic message in INBOX.
Run these checks in another terminal once the reader connects.

```sh
make verify-data
dotnet run --file Interop.cs -- --test-data
```

Include all folders in the test account sync. Folder numbers represent catalog
matches. Unmapped contains readable sources whose catalog association could
not be verified. Only use this fallback with isolated test data. Sources that
fail validation are withheld.

Recovered-Cache contains HTML reconstructed from catalog-linked test caches
without an available native source. Catalog-derived envelopes have
`X-Olk15-Envelope: catalog` and `X-Olk15-Folder-Id`. Calendar data is served
as a passive event.ics attachment with the original decoded bytes. The
server verifies the record, date, Message-ID
and attachment blocks and rebuilds messages in memory on FETCH. Each carries
`X-Olk15-Recovery: cached-html`. Cached HTML cannot preserve the original
transport bytes or every alternative representation. Exclude this folder if
you want only native messages. A later original may share the Message-ID and
be skipped by an archive that deduplicates on that field. Live mode does not
publish this folder. Folder hints from a matching sent time, size and
Message-ID remain diagnostic only. The test server locks the reader instance
to avoid competing UID updates. Stop an existing background reader before
starting a new one.

Stop the foreground reader with Ctrl-C and run
`docker compose -f compose.testdata.yaml down` to stop the server.

### Audit the partial fixture

Run `make audit-test-data` on macOS. This reads the configured test directory
and prints counts only. No IMAP connection, UID ledger or profile capture is
used. It checks classic block IDs against the catalog and compares decoded
attachments by SHA-256. A digest match alone cannot establish folder or message
ownership. Realignment candidates are tried in memory against surviving Base64
data. They are never published or written back. An unchanged framing result
does not establish the presence of a valid Date or Message-ID.

### Compare the test archive

The test-data check previews UID changes against an in-memory copy of the
test ledger. The running service reads a fixed generation until restarted.
Use only the dedicated test account and include INBOX and all test folders.

```sh
dotnet run --file CompareArchive.cs -- --self-test
dotnet run --file CompareArchive.cs -- --inventory
dotnet run --file CompareArchive.cs -- --roundtrip
```

The round trip simulates an EML ZIP in RAM with one message per Message-ID.
It tests the verifier itself. To compare a real Mail-Archiver EML ZIP stream,
pipe it into `dotnet run --file CompareArchive.cs -- --stdin`. An existing
test-only ZIP at `archive.zip` in the configured folder can instead be checked with
`--export`. No messages are extracted to disk. Limit the ZIP and its total
uncompressed size to 512 MiB and each entry to 128 MiB.

The comparison uses hashed Message-IDs, SHA-256 of decoded plain and HTML
bodies with normalized line endings, and a sorted list of decoded resource
hashes per message, including repetitions and resources in nested messages.
Conflicting source variants, missing or additional IDs, repeated export IDs,
and content changes produce a nonzero exit status. Mail-Archiver can rewrite
HTML and reconstruct MIME during export. Investigate differences before
concluding data loss. This does not certify raw headers or MIME byte identity.

## Connect a profile

Start the local server and enumerate numeric account IDs. Substitute the actual
path to the selected profile's catalog, preserving the quotes.

```sh
make live
catalog="$HOME/Library/Group Containers/UBF8T346G9.Office/Outlook/Outlook 15 Profiles/Main Profile/Data/Outlook.sqlite"
dotnet bridge/bin/Release/net10.0/Bridge.dll --probe "$catalog"
```

Select one account from the probe. Replace 1 with its ID. Leave this command
running while the client synchronizes.

```sh
dotnet bridge/bin/Release/net10.0/Bridge.dll "$catalog" 1 --reconstruct
```

Omit `--reconstruct` to allow only unchanged MIME. The reader reports eligible and
withheld counts before connecting. A missing reader, a failed scan or zero
eligible messages cannot silently present a successful empty inventory.

| Mail-Archiver setting | Live value |
| --- | --- |
| Provider | IMAP |
| Host for a native Mac client | 127.0.0.1 |
| Port on the Mac | 29993 |
| Encryption | Implicit TLS |
| Username | archive |
| Password | Generated in .local/live/password |
| Test certificate | .local/live/server/cert.pem |
| Folder selection | All folders, including Folder-&lt;id&gt; |
| Remote deletion and restore | Disable both |
| Store original messages | Recommended |

Copy the password with `pbcopy < .local/live/password` and clear the clipboard
after use. Trust the specific certificate in the client. Avoid disabling global
certificate checks. A containerized Mail-Archiver has its own loopback. Join
the client to the private `olk15-live_default` network and use DNS name
`imap` and container port 19993 with that certificate trusted in the client.
The separate reader channel uses mutual TLS on 127.0.0.1:19994.

The bridge presents folder IDs as flat mailbox names. INBOX is an empty
protocol root in live mode. Select all folders. INTERNALDATE is the time a
revision was first published, helping date-based clients discover old mail
that became available later. The original Date header is preserved.
Start with a full scan and schedule periodic full reconciliation. Check the
archive's duplicate policy before depending on revised messages sharing an ID.

To stop, interrupt the reader, then run `make stop-live`. Restart the reader
after recreating the container. Docker health indicates TLS readiness only.

## Optional LAN access from one trusted client

Docker continues to publish to loopback only. To reach the live mailbox from
another computer, set MAC_IP to this Mac's private IPv4 address and CLIENT_IP
to the archive server's IPv4 address. Use static addresses or DHCP reservations.
Stop the native reader before changing the certificate.

```sh
OLK15_LAN_IP="$MAC_IP" python3 init.py --live
docker compose -f compose.live.yaml up -d --force-recreate --wait
python3 lan.py "$MAC_IP" "$CLIENT_IP"
```

Keep the relay running. Start the reader in another terminal. Configure the
client for **implicit TLS** at the Mac address on port 29993. Transfer only
the public certificate `.local/live/server/cert.pem` to the client's trust
store, verifying its fingerprint. Do not copy the server key. The relay passes
encrypted traffic from the specified client and the Mac itself. It never
publishes the private reader port. Authentication is still required. Stop
the relay with Ctrl-C before changing the permitted addresses.

## Safety and limitations

- One profile path and account per instance. Use a separate working directory
  and stop the first instance before switching. Keep .local/live/uids.sqlite
  intact. Losing it requires a new client account or a full resync.
- First use creates random passwords and self-signed 90-day certificates under
  .local. To renew, stop both processes, move the live server/ directory and
  reader.pem and reader.key to protected storage, rerun make live, then trust
  the new certificate. Keep the ledger and password. Never publish .local.
- Classic linked cache and source files, a matching Message-ID, date and known
  attachment count are required. The initial policy accepts simple text or HTML
  bodies and flat mixed MIME with named Base64 attachments. Reconstruction can
  assemble detached attachments for a single text or HTML body. It verifies
  decoded hashes after MIME serialization. Cache-only, ambiguous, unsupported,
  signed or encrypted structures and incomplete messages may be withheld.
- A catalog snapshot cannot freeze external files. At fetch the service verifies
  file identities, timestamps and content against the selected revision.
  Outlook can evict data before it is backed up. No remote downloads occur.
- A background refresh starts on folder discovery or selection after five
  minutes or after a stale read. A subsequent discovery or selection picks
  up the new view. If refresh fails the prior view remains available, subject
  to per-fetch verification. Large profiles can take minutes to scan. One payload is processed at a time.
  Limits are 32 MiB per file, 64 MiB combined message input or output and
  32 MiB for the serialized metadata index. Allow free space for the catalog.
- Keep the service on loopback. It supports the MailKit archiving command
  subset, with no mailbox writes or general full-text search. Keep Outlook
  data and the generated credentials out of build contexts and support logs.

See [architecture and implementation status](docs/VirtualImapPlan.md) and
[third-party notices](THIRD-PARTY-NOTICES.md).

## Development checks

```sh
make test
make integration
```

The integration test creates an isolated Docker container, ephemeral credentials,
a generated two-account profile and a running SQLite writer. It runs the native
reader twice, checks exact attachment bytes, isolation, UID stability and stale
revision handling, then removes the container. No personal mailbox is required.
