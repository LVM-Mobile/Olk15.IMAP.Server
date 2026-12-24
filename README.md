Simple IMAP Server to access email archive right from stored file.
Supported formats:
- Outlook 2016 for Macos (SQLite with OLK15 messages)
- [Offline Unicode PST pilot](docs/Pst.md) through a separate .NET reader, up to 512 MiB.

The instructions below cover the OLK15 reader.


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

### Live recovery inventory on macOS

Build the separate inventory bridge with
`dotnet build bridge -c Release -o .local/inventory-build`. With the configured
Desktop container running and its account already approved, run
`python3 desktop.py --inventory`. This uses a temporary private SQLite backup,
reads external files in place and prints aggregate JSON. Progress goes to
stderr. The scan does not publish mail or open the IMAP UID ledger. Allow
space for a catalog copy. External files can change during the scan, so
counts describe recovery candidates and cannot guarantee completeness.

### Offline recovery inventory

Run on macOS with a trusted, static test fixture. This command builds separately
from the installed reader and does not use Docker, the network, the UID ledger
or the live profile. Restore the bridge packages once before the offline build.

```sh
dotnet build bridge -c Release --no-restore -o .local/inventory-build
python3 test_inventory.py
OLK15_TEST_ROOT="../Olk15-TestData" dotnet .local/inventory-build/Bridge.dll --inventory-test-data
```

Append a positive numeric account ID for a multi-account fixture. The command
reads `Outlook.copy.sqlite` and rejects active WAL and rollback journals.
The test root comes from the process environment or the sibling fixture.
The command does not load Compose settings. Redirect stdout to an ignored
file under `.local/` to retain the aggregate JSON report.

- `NativeOutcomes` partitions the selected account's catalog rows before cache
  fallback. `NoSource` means no recognized source ownership link.
- `NoSourceOutcomes` and each `NoSource` matrix independently sum to that
  subset. Missing caches are expected in a partial fixture. A missing file
  after cache parsing can indicate an unavailable attachment.
- `MissingFileCalendarOutcomes` covers a separate subset of linked records
  with missing files, catalog addresses and calendar data. Never add it to
  the source-less denominator.
- A verified cache result passed reconstruction twice with matching output
  hashes. This does not establish original MIME fidelity, uniqueness by
  Message-ID, or acceptance by an archive. Nothing is published.
- Block counts are fixture-wide. Evidence counters overlap. Candidate field
  names are hypotheses from reverse engineering. Numeric buckets describe
  observed encodings and never override the catalog or prove completeness.

#### Unsupported MIME diagnostics

Inventory version 5 reports one fixed reason per final `UnsupportedStructure`
outcome. Each map sums to the corresponding existing outcome count.

| Reason map | Outcome map | Example reason |
| --- | --- | --- |
| `SourceUnsupported` | `NativeOutcomes` | `Native/MultipartSubtype` |
| `NoSourceUnsupported` | `NoSourceOutcomes` | `Cache/MissingFilename` |
| `CalendarFallbackUnsupported` | `MissingFileCalendarOutcomes` | `Cache/MissingHtml` |

`RecoveryAttempts` counts records entering source recovery, cache verification
without a source, or calendar fallback. Repeat verification reads do not add
attempts. Calendar fallback overlaps source attempts. A successful first
read followed by a failed verification remains `Changed`. An unsupported
check after a size mismatch stays in `NativeSizeShadow`.

`DetachedBodyShapes` counts source roots that reach strict inspection with
detached parts, including valid controls. These counts overlap outcomes.
Use them to distinguish multipart bodies blocked before reconstruction.
An unmapped rejection remains visible as `Unclassified`. The command prints
the aggregate JSON with `StructureReasonsComplete` set to false and exits 2.
Resolve the missing mapping before ranking fixes. The [recovery plan](docs/UnsupportedStructureRecoveryPlan.md)
describes the criteria for evaluating new formats.

#### Resource size diagnostics

Inventory report version 4 adds four aggregate maps. The inventory reads no
independent reference archive and never publishes messages.

- `NativePartFailures` and `CachePartFailures` count the first failed part
  check per source or cache attempt. These are subsets of the existing
  outcomes. Cache attempts include the missing-file calendar fallback.
- `NativeResourceSizes` counts resources reached on the single-source
  native path, once per part before wire reconstruction. Keys give the
  media family, encoding group, declaration comparison and absolute byte
  difference range. `Application/Base64/DeclaredLarger/65-256` means the
  declared size exceeds decoded length by 65 to 256 bytes. The conservative
  `Invalid` bucket includes ambiguous, duplicate or unrecognized size syntax
  and disposition headers over 16 KiB. It does not declare the payload corrupt.
- `NativeSizeShadow` counts messages whose first native failure was a size
  mismatch. Inventory continues validation through part, CID and count
  checks. `Blocked/...` identifies the next failure. `OutsideScope` includes
  understated sizes and non-Base64 mismatches. `NeedsIndependentEvidence`
  means the observed mismatches involve larger declarations on validated
  Base64 parts. It does not certify completeness, nested framing or output
  fidelity. All three groups remain unavailable as `MissingPart`.

See the [recovery plan](docs/MissingPartRecoveryPlan.md) for evidence and
rollout requirements.

#### Missing attachment diagnostics

Report version 3 extends `NoSourceMissingFiles`. This section covers only
`NoSourceOutcomes.MissingFile`. It inspects all attachment links in each
affected record even when the first link already prevented reconstruction.

- `Messages` counts records. `CatalogParts` counts individual links. A direct
  or relocated header match only establishes the block ID and kind.
- `AbsentFromIndex` means the catalog path failed with a missing file or
  directory and the attachment index had no matching valid block header.
  This result applies only to the fixture being scanned.
- `CacheAgreement` compares the catalog ID set with candidate field
  `0x1400012c` inside the attachment list. Repeated IDs and malformed
  descriptors are inconclusive. An alternate cached ID cannot assign a file.
- `MessagesByHtmlReference` groups by the catalog attachment flag and how
  many absent parts have candidate Content-ID field `0x1e000140` matching
  a decoded HTML `cid:` reference. Coverage refers to absent parts only.
  `Unconfirmed` does not establish that a resource is a regular attachment.

- `MissingPartKinds` classifies absent links. An inline image candidate needs
  an image media type and a unique candidate ID in an HTML image context.
  A regular attachment candidate has a non-image type, a Unicode filename
  and no observed CID reference. A hyperlink alone cannot establish an image.
- `MissingMessageKinds` requires agreement on all block IDs and missing part
  kinds. Duplicate candidates, unresolved CIDs and conflicting evidence remain
  ambiguous. A header match does not establish payload integrity.
- HTML analysis uses AngleSharp offline. It checks common URI attributes,
  srcset and simple CSS url() references. It cannot establish completeness
  for Content-Location links or complex CSS.

The report contains counts only. Neither candidate field makes incomplete
messages eligible for publication.

### Compare the test archive

To check the live native-source recovery rules against the configured offline
fixture, run `python3 testdata.py dotnet bridge/bin/Release/net10.0/Bridge.dll --check-test-recovery`.
This prints aggregate counts and verifies each eligible revision twice without
publishing or changing the UID ledger. A partial fixture can have many catalog
rows with missing files.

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

## Docker Desktop on the Mac

Build the local image with `make desktop-image`, build the reader with
`dotnet build bridge -c Release`, and provision the local configuration
with `python3 init.py --live` on first use. The password stays in
`.local/live/password`. Never put passwords in container variables.

In Docker Desktop open Images, choose `olk15-imap-server:production`, then
Run and expand Optional settings. Reopen any dialog left open during a rebuild.

| Setting | Value |
| --- | --- |
| Container name | `olk15.imap.server` |
| Host port for 19993/tcp | `29993` |
| Only volume | Absolute path to this project's `.local/live/server` at `/config`, read-only where supported |
| OLK15_PROFILE_ROOT | Absolute Mac Data directory containing Outlook.sqlite, without shell quotes |
| OLK15_ACCOUNT_ID | Optional positive numeric account ID |
| OLK15_USERNAME | Defaults to `archive` |
| OLK15_RECONSTRUCT | Defaults to `true`. Set `false` for unchanged MIME only |
| OLK15_READ_ONLY | Always `true` |

A host port without an IP binding can listen on all interfaces. Restrict
access to the intended client and use a certificate valid for the host
address. The Compose workflow below supports loopback-only publication.
Do not run both workflows on the same IMAP port.

Only the Mac reader opens Outlook files. Keep the profile outside the
container. Docker Desktop stores the host path as plain text in container
settings. The desktop launcher reads those settings from the running container
in the desktop-linux context. It ignores the project's .env file.

### Start and stop with Docker Desktop

Install once as the logged-in Mac user with `python3 install_agent.py`.
The LaunchAgent watches `olk15.imap.server` in Docker Desktop. Start that
container to connect. The first time, confirm the catalog path on the Mac.
Leave the ID unset to choose an account from the list of IDs and counts.
Cancel to pause until the next container restart. The reader remembers the
choice for that catalog and account setting under `.local/live/`. To choose
another account, recreate the container with its explicit numeric ID.

The agent starts at login and watches the container. A brief stop or Docker
restart disconnects IMAP, but the Mac reader keeps its index in memory for up
to 30 seconds. When the same container returns in that window, the relay
reconnects without a new scan. A longer stop, a replacement container, or a
reader exit starts a metadata reconciliation against the saved ledger. If the initial scan finds no eligible mail,
the agent retries automatically.

Docker Desktop reports the container healthy once the reader is ready. Run
`docker exec olk15.imap.server /imap reader-status` to check directly. The
loopback-only health endpoint reads a timestamped sample from the authenticated
reader connection. An index response alone cannot establish readiness.
On startup, a failed catalog check prevents the reader from connecting.
The Desktop agent retries with backoff. A failed refresh keeps the last
validated view available and reports `degraded` until a refresh succeeds.
Both degraded and expired samples fail Docker health checks.
The reader advances due metadata refreshes after acknowledging the ping.
The agent log at `.local/desktop-agent.log` records indexing and reconnects.
Run `docker exec olk15.imap.server /imap retry-status` for message recovery
counts. Add `--json` for aggregate diagnostics and validation age.
See [reader retries](docs/ReaderRetries.md) for schedules, quarantine,
background recovery and the effect on archive sync progress.

The agent finds the Docker Desktop CLI even when its directory is missing
from the login agent's PATH. It does not start Docker or containers. Use
`python3 install_agent.py --remove` to uninstall. Reinstall after moving
the project. The manual launcher is an alternative to the agent.

When upgrading an older Desktop deployment, rebuild the image and the Mac
bridge together, then recreate the container with its existing settings.
If verified-cache recovery is enabled, rebuild the verified bridge too:

```sh
make desktop-image
dotnet build bridge -c Release
dotnet build bridge -c Release -o bridge/bin/verified  # Only for verified cache
```

### Manual reader

If the account ID is unknown, leave it unset, start the container and run
`python3 desktop.py --probe` on the Mac. Use `python3 desktop.py --account ID`
with the selected number. If the ID is already configured, use
`python3 desktop.py`. Append the container name if you chose a different name.
Keep this process running during synchronization. The relay retries after a restart of the same container. Each profile and account has a separate desktop UID ledger.

The reader channel runs through `docker exec -i` with mutual TLS and no
published reader port. Use `python3 integration.py --desktop` to verify the
current image with an isolated generated catalog and temporary credentials.

### Metadata startup and deferred reads

Build the proxy and both Mac bridge variants together. Protocol 2 carries a
state per descriptor. An unresolved row has no known wire size or digest.
LIST, EXAMINE, UID, flags and internal dates use the published directory.
A size filter or RFC822.SIZE may require the first content read. BODY,
BODYSTRUCTURE and ENVELOPE request content for the selected UID. The bridge
checks source evidence and binds exact length and SHA-256 in a transaction.
The proxy checks the entire response before starting the IMAP literal.

The Mac ledger holds metadata only. Back it up with the reader stopped before
trying the upgrade on a fixture. To roll back the fixture, stop the reader and
restore that copy and the matching proxy and bridge binaries together. Never
reuse a rolled-back UID sequence with clients that observed later generations.

On warm startup the reader matches the saved index against one protected
catalog capture. It reuses existing evidence and checks it on FETCH. New
record IDs and recent sent dates take priority over older unpublished rows.
Desktop heartbeats advance completed refreshes between syncs. A complete refresh can remove rows. A failed refresh retains the last
committed view. Missing files and unsupported messages can appear as candidates.
A failed FETCH returns NO with a reason when available. For `[UNAVAILABLE]`
allow time for the scheduled retry. For `[CANNOT]` check the issue in the
[recovery guide](docs/ReaderRetries.md) before retrying. Reselect after a
source change to find replacement UIDs. A successful FETCH confirms delivery
only. Verify the archive independently.

Attachment discovery starts only on a missing direct attachment with a block
ID. One background worker checkpoints paths, block IDs and file stamps beside
the ledger in a .blocks database. It rechecks coverage before using unique
matches. The retry worker can resume deferred reads. Direct references remain available.
Run `dotnet build bridge` and `python3 test_fast_processing.py` on macOS for
the generated relay fixtures. Add `--scale` for the larger inventory runs.
See [fixture results and limitations](docs/FastProcessing.md).

In a synthetic sync with MailArchiver 2612.1, Quick Sync archived an older
message when the bridge first published it. MailArchiver skipped a changed
version with the same Message-ID, subject, and sent date even after the
bridge assigned a new UID.

### Verified cache folders (optional)

Recovery is off by default. Keep the approved container running while changing
the setting. Build the separate Mac bridge once, then enable it for that
profile and account.

```sh
dotnet build bridge -c Release -o bridge/bin/verified
python3 desktop.py --verified-cache on
```

Restart the container in Docker Desktop to apply. Keep `OLK15_RECONSTRUCT`
set to `true`. Wait for `Reader connected` in `.local/desktop-agent.log`
before syncing. To disable, run `python3 desktop.py --verified-cache off`
and restart. Disabling hides recovery folders and retires their UIDs on the
next successful reconciliation. Existing archived copies remain intact.

The fixture trial places new candidates in `Recovered/Cache`. Existing
`Recovered/TransportHeaders` and `Recovered/CatalogEnvelope` assignments
remain stable. Verify folder selection and Quick and Full Sync in disposable
MailArchiver before deploying this trial. Only records with zero native sources
qualify. Failed native reads never switch to cached HTML. The projection
preserves Message-ID and includes `X-Olk15-Recovery: cached-html`. A catalog
envelope also carries `X-Olk15-Envelope: catalog`.
It cannot recover original transport bytes or prove that Outlook downloaded
every MIME alternative. Archiving a projection may cause a later original
with the same Message-ID to be skipped. Partial recovery stays disabled.

With both Release and verified builds installed, run
`python3 test_verified_cache.py` for the isolated IMAPS regression test.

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
The automatic reader retries an empty initial catalog. The previous UID ledger is preserved.

For a single complete native source, the live reader checks the unique catalog
ownership, classic block ID, download status, Message-ID and MIME structure.
A missing cache file is allowed for this case. Existing caches must still match.
Mixed, related and alternative bodies are supported. CR-only normalization
requires reconstruction enabled and matching headers, decoded body and resource
hashes. Unlinked sources stay excluded. For direct use of the verified build,
append `--verified-cache` after `--reconstruct` to opt into cache recovery.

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
