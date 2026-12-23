# Offline PST pilot

Use a trusted, closed Unicode PST on the Mac. This experimental reader reconstructs MIME from Outlook properties. Keep the original archive. It cannot certify original message bytes, signatures or complete recovery. Use an isolated IMAP account for evaluation.

## Provision one archive

From the repository root with .NET 10, Python 3, OpenSSL, Go, Make and Docker Desktop available, replace the example path and instance name.

```sh
export PST_INSTANCE=sample
export PST_STATE_ROOT="$PWD/.local"
archive="/path/to/offline.pst"
dotnet build pst -c Release
dotnet pst/bin/Release/net10.0/Pst.dll probe "$archive"
python3 init.py --pst "$PST_INSTANCE"
dotnet pst/bin/Release/net10.0/Pst.dll bind "$archive" "$PST_INSTANCE"
make build
docker compose -f compose.pst.yaml up --build --wait
dotnet pst/bin/Release/net10.0/Pst.dll serve "$archive" "$PST_INSTANCE"
```

Set PST_STATE_ROOT to the same absolute directory for init.py, Compose and the reader. It defaults to the repository’s .local directory when launched from the repository root. Use a private directory outside version control. Review the counts before binding. If unsupported items exist, both bind and serve require an explicit trailing `--allow-partial`. Structural errors always stop publication. Do not use partial mode to certify a backup.

Connect over IMAPS to localhost port 39993 as `archive`. The password file is `$PST_STATE_ROOT/pst-INSTANCE/password` and the certificate is `$PST_STATE_ROOT/pst-INSTANCE/server/cert.pem`. Trust only that certificate for this test account. The PST stays on the reader host. Only the server configuration directory is mounted in Docker. Include every `Folder-XXXXXXXX` folder in the client. The synthetic INBOX is empty. Physical folders with mail are addressed by hexadecimal node ID, without original names or hierarchy.

Stop the reader with Ctrl-C and use `docker compose -f compose.pst.yaml down`. On restart, restore the same environment, rerun `python3 init.py --pst "$PST_INSTANCE"`, then start Compose and serve again. Run bind only once. To run another archive, use a unique lowercase instance name, credentials and unused loopback ports by exporting PST_IMAP_PORT and PST_RELAY_PORT in the same shell before Compose and serve. The default relay port is 39994. Keep each client account tied to one instance.

## Credential renewal and upgrades

Initialization automatically replaces missing or mismatched key pairs and renews certificates expiring within seven days. It preserves healthy pairs, passwords and the manifest. Certificates last 90 days. For continuously running instances, schedule a maintenance restart in the last week before expiry. Stop the reader and Compose before renewal. After server certificate rotation, update the IMAP client’s pinned certificate from the instance directory. The running process does not rotate certificates in place.

The pst-v2 mapping includes the published UID, arrival time and UIDVALIDITY. Earlier pilot manifests cannot establish this binding. For a pst-v1 archive, keep the old instance intact and provision a new instance and client account for a full resync.

## Limits and failure behavior

- The reader loads the entire file into private memory, verifies a second read, and retains that snapshot until exit. A file changed on disk cannot change the active view. Every startup re-renders the complete inventory. Budget memory beyond the file size for parser objects, MIME and attachments. Only use small archives. The pilot caps the file at 512 MiB, ordinary items at 100,000, folders at 10,000, depth at 64, attachments per message at 1,024, wire messages at 64 MiB and the index at 32 MiB. These limits do not bound total process memory.
- Only ordinary IPM.Note items with supported by-value attachments are candidates. Search folders and associated hidden records are outside the inventory. Non-mail, protected classes, embedded messages, linked attachments and RTF-only messages are excluded conservatively. Protected-content detection is incomplete. Check dates, addresses, formatting, attachments and coverage independently. Password-protected files, OST and ANSI PST are unsupported.
- Reconstruction fills missing address, threading and message ID fields from parsed transport headers. Sent time uses MAPI submission time, then the transport Date, then delivery time. Items with no usable timestamp or malformed required fallback fields are excluded. Protected MIME detection uses media types, ignoring subject text and filenames.
- A per-instance manifest stores hashes, renderer identity, UIDVALIDITY and first publication time. It contains no messages. UIDs are the global ranks of sorted folder and message node IDs. The digest of this ordered mapping includes the published validity, UIDs, arrivals, rendered digests, sizes, folders and sent times. FETCH renders again and verifies the binding. No MIME spool is created.
- Keep the private instance directory intact. A missing, corrupt or incompatible manifest prevents serving. A changed archive, renderer, runtime version or rendered mapping requires a fresh instance, client account and full sync. Never delete or regenerate state in place to force a match.
- Run `make test-pst` for generated archive checks and `make integration-pst` for a disposable Docker IMAPS restart test. These use synthetic data only. See the [architecture plan](MultiReaderPlan.md) and [library comparison](PstLibraryReview.md) for additional release criteria.

## Implementation review

Kimi contributed the atomic manifest approach and reviewed the PST module. The relay addresses messages by validity and UID alone, so the implementation assigns UIDs globally across the sorted folder and message pairs. A per-folder counter would make requests ambiguous.

| Finding | Resolution |
|---|---|
| Instance path and first bind | Pin an absolute state root for launchers. Require init.py to provision credentials first. A missing instance produces an explicit error. |
| Partial conversion | Track unsupported MIME structures and conversion limits separately within the excluded count. Preserve fatal handling of structural failures. |
| Later render errors | Return stale for expected conversion or read failures and verify the whole wire digest. Retain the snapshot without keeping a second cache of rendered bodies. |
| Timestamp interpretation | Convert local times to UTC and assume UTC only for unspecified MAPI times. |

The tests use Meziantou's writer to create the input. They cover transport and consistency, but a reader and writer from the same package may share assumptions. Test independently exported Outlook archives before relying on coverage.
