## Compare a Desktop publication to MailArchiver

Run from the project directory on the Mac with the already approved container
running. Use an SSH host you have previously verified. The remote login must
be allowed to run psql as postgres against the local MailArchiver database.

```sh
python3 archive_audit.py --ssh user@ubuntu --account ACCOUNT --host IMAP_IP --port 29993
```

Add `--verify-parts` to rehash shared attachment payloads on the database host.
This can be I/O intensive. Run during a quiet period. The default checks
attachment references and byte lengths. The logical byte total counts shared
attachments once per reference. Legacy inline payloads lack a reference hash.

The command reads the approved account's active SQLite UID ledger in read-only
mode. It does not open Outlook, connect to IMAP or change grants. The SQL uses
a read-only repeatable-read transaction restricted to one matching account.
Stored IMAP SHA-256 values travel over SSH to the Mac for in-memory comparison.
Only counts and a ledger-change flag are printed. Run the Python wrapper only.
The underlying SQL emits per-hash data that should stay private.

A net gap alone cannot identify failures. Identical payloads may repeat in
different folders. Matching hashes compare recorded metadata, without
re-reading the archived raw bytes. Rows without an IMAP hash cannot be
compared this way. Repeated Message-IDs alone do not prove deduplication.
If the ledger changed, repeat after sync settles. This compares current
snapshots and cannot reconstruct the history of a particular sync job.

Protocol 2 publishes candidates before reading their content. The report
counts them in `Published` and separates `UnresolvedRows` from `VerifiedRows`.
Only verified payloads participate in hash comparisons. An unresolved row
does not establish an archive failure.
