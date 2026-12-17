# Incremental IMAP sync experiment

The benchmark uses the isolated test endpoint and reads only mailbox metadata.
It never marks a UID archived or changes the running sync policy.

Run from Olk15.IMAP with the test reader active.

```sh
python3 -B -m unittest test_benchmark_uid
python3 -B benchmark_uid.py --lan --since 17-Dec-2026 --previous 563
```

The example date and simulated previous UIDNEXT belong to the December test
fixture. Replace both when replaying a different snapshot. The test compares
a bounded server search against the matching subset of SEARCH ALL in every
folder. It sums RFC822.SIZE for the date candidates. This estimates the full
message bytes, excluding transport overhead. The three timed passes include
LIST and read-only EXAMINE on an authenticated connection. They exclude TLS,
login, database work, retention and job scheduling.

## Observations

The initial seven-folder snapshot contained 507 messages. SINCE matched 506
messages totalling 196,634,014 bytes. Replaying a previous UIDNEXT of 563
selected 71 messages. With no changes, the metadata passes took 30–53 ms
without any body fetches. The bridge allocates UIDs across folders, so one
addition may advance UIDNEXT in every folder. Empty range results are valid.

## Proposed Mail-Archiver change

1. Enable only for selected accounts. Persist one completed cursor per account,
   server identity and full folder name. Include UIDVALIDITY and the UIDNEXT
   sampled at folder open. Keep this state separate from SyncCheckpoint, which
   Mail-Archiver clears after a successful job. Serialize runs per account.
2. On first use, full resync, a lost or regressed cursor, UIDVALIDITY change,
   changed account settings or local archive reset, reconcile with SEARCH ALL.
   Never seed the cursor from a date-limited query. Leave the existing date
   path available when stable UIDs are unavailable.
3. On a clean unchanged pair skip message retrieval. Otherwise search the
   inclusive range from saved UIDNEXT through current UIDNEXT minus one.
   Do not add a date filter. Handle sparse UIDs, new folders and backdated
   imports. Recheck UIDVALIDITY on reconnect before using previously read UIDs.
4. Save the sampled cursor only after all selected messages were committed or
   confirmed duplicates. Do not advance it after cancellation, throttling,
   failed writes or unresolved placeholders. ArchiveEmailAsync can return
   false after a post-commit error as well as a duplicate. Distinguish those
   outcomes when original bytes are required. Replay safely after a crash.
5. Keep scheduled full reconciliation, explicit full resync, folder discovery,
   local retention and remote deletion policies independent of this shortcut.
   An unchanged UIDNEXT cannot prove local integrity or detect all removals.

## Server optimizations

The test bridge preserves UIDVALIDITY 1 for an existing populated legacy
ledger. A new ledger gets a random positive UIDVALIDITY above 1 on first
use and retains it on restart. Never reuse an old ledger for a different
source. A client must reconcile after a generation change.

The reader advertises conditional index support in its generation JSON.
Each connection starts with a full (0, 0) request. A subsequent (0, 1)
returns a single byte with value 1 for the same immutable buffer, or the
full replacement snapshot. Disconnects invalidate the directory. Older
readers without this capability still receive (0, 0) requests. No payloads
are cached. Every full FETCH is checked against its selected digest.

The directory partitions metadata by folder once. UID ranges use binary
search, sequence ranges use direct offsets, and overlapping spans merge
before FETCH. SEARCH intersects the ordered spans before evaluating dates
and sizes. A single UID lookup costs O(log n) in a folder with n messages.
Full date searches still scan that folder. Existing clients requesting all
recent messages still receive all their bodies.
