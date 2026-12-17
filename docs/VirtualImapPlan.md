# Virtual read-only IMAP for classic Outlook on Mac

Decision and implementation plan · 17 December 2026

## Decision

Use [go-imap v2](https://pkg.go.dev/github.com/emersion/go-imap/v2@v2.0.0-beta.10)
for the Docker protocol adapter. Keep production Outlook access in a native
macOS .NET service using Olk15.Profile and Olk15.Reader. Read message bodies
and attachments from the original profile on demand. Only the Outlook SQLite
catalog may be copied, when required for a consistent bounded scan.

**Storage invariant** — no Maildir, exported EML directory, profile copy,
filesystem snapshot, persistent MIME cache, temporary attachment files or
message queue with payloads. Mail-Archiver owns the backup. The bridge keeps
only small identifiers and revision information, credentials and optionally a
short-lived catalog backup. Request buffers live in memory. Avoid payload logs,
protocol transcripts, crash dumps and disk-backed request buffering. Operating
system swap and memory diagnostics require separate host controls.

## Standalone implementation status

The [live setup](../README.md#connect-a-profile) runs a Go IMAP server in a
read-only container and a .NET reader on macOS. The following sections describe
the design targets and release criteria. The current implementation differs
from those targets in several ways.

- One account is bound to the ledger. Folder IDs are exposed as flat names
  with an empty INBOX. An account-wide UID allocator permits gaps across folders.
  Ledger loss, clock rollback and profile replacement require manual intervention.
- One mutually authenticated connection carries requests serially. The request
  is two big-endian uint32 values (UIDVALIDITY, UID). Both zero request JSON
  metadata. A uint32 length precedes each response. Zero means unavailable.
  The two programs ship together. No version negotiation or paging yet.
- SELECT pins the session's UID list. The reader retains the most recently
  published generation. FETCH must reproduce its dependency and MIME digests.
  Changes in file identity or metadata during reading cause refusal. Ownership
  comes from the captured catalog and is refreshed at scan time. There is no
  per-FETCH live catalog join or atomic filesystem guarantee.
- The reader uses Darwin no-follow opens and rejects nonregular or hard-linked
  dependencies. No Outlook path is sent to Docker. The test suite verifies a
  generated WAL-backed profile, a second account, a missing part, restart,
  stale revisions and attachment reconstruction. Testing on representative
  real accounts, Apple Silicon and an actual Mail-Archiver deployment remains open.

The [Docker demonstration](../README.md) is a separate mode. It reads one generated
test block, verifies its digest on every fetch and offers the stored MIME over
TLS. It has no production mailbox connection. Never mount a real Outlook Data
tree into the demo.

## Server comparison

The selection prioritizes custom on-demand access, protocol compatibility,
minimal deployment and maintenance. These are engineering judgments. Only
the Go demonstration and the discarded Dovecot experiment were run here.

| Candidate | Read OLK15 on demand | Engineering and operational cost | Decision |
| --- | --- | --- | --- |
| [go-imap imapserver](https://pkg.go.dev/github.com/emersion/go-imap/v2/imapserver) | A Session implementation controls search, selection, fetch and all writes | Small static Go binary. Beta API needs version pinning, interoperability and regression tests | Selected |
| [Dovecot CE](https://doc.dovecot.org/2.4.4/installation/docker.html) with [Maildir](https://doc.dovecot.org/2.4.4/core/config/mailbox_formats/maildir.html) | Requires materialized mail in the standard setup | Mature ACL, indexing and protocol support. A custom storage driver or FUSE layer creates a separate integration project | Excluded by storage requirement |
| [pymap](https://github.com/icgood/pymap) | Custom backend possible | Python runtime and backend contracts in addition to the .NET reader. No measured footprint advantage here | Reserve alternative if Go fails compatibility |
| Custom C# wire server | Full control | Must own IMAP grammar, literals, pipelining, TLS state and compatibility. MailKit is the client | Reject for initial implementation |

Local Docker Desktop on Intel Mac reported 5,882,016 bytes for the Go scratch
image and 172,411,998 bytes for the official Dovecot 2.4.4 image. Idle Go
memory samples were 5–7 MiB. The native reader, real folder indexes and large
messages are outside those measurements. No throughput comparison is implied.
Run a native Apple Silicon test before claiming support there.

## Production boundaries

```mermaid
flowchart LR
    subgraph Mac
        DB[(Outlook.sqlite + WAL)]
        Files[Original OLK15 files]
        Reader[Native .NET profile service]
        State[(UID metadata)]
        Reader -->|read-only catalog| DB
        Reader -->|open verified dependencies| Files
        Reader --> State
    end
    subgraph Docker
        Adapter[Go IMAPS adapter]
    end
    Reader -->|host-initiated authenticated duplex connection| Adapter
    Archiver[Mail-Archiver] -->|IMAPS read only| Adapter
    Archiver --> Archive[(Archive)]
```

The Mac service is responsible for file access, schema interpretation, policy,
folder mapping, revision checks and deterministic MIME. The Docker process
is responsible for TLS, authentication, IMAP state, ranges and encoding.
Keep the only production Data path in the Mac service. This avoids delegating
macOS SQLite locking or Outlook profile permissions to a Linux bind mount.
Revoke the demo fixture mount when switching providers.

Use a separate loopback-published port for an outbound connection from the
Mac service to the adapter. Authenticate both peers with pinned mTLS. Use a
versioned, length-prefixed request/response protocol over this connection.
Start with one outstanding request and a bounded queue. Do not expose a
general-purpose file API. Expire sessions and return UNAVAILABLE on disconnect.
Never make a failed profile look like an empty mailbox.

### Programming patterns and ownership

| Pattern | Concrete application | Invariant |
| --- | --- | --- |
| Ports and adapters | Go session depends on a mailbox interface. Implement fixture and Mac RPC adapters. The .NET service depends on catalog and MIME interfaces | No Outlook paths or SQL in IMAP command handlers |
| Adapter | Map existing ProfileCatalog descriptors and Olk15Item results to immutable record descriptors | One parser implementation owns OLK15 format decisions |
| Strategy | Select verified native output or explicit deterministic reconstruction. Reject uncertain output | No preview promoted to complete mail |
| Repository and unit of work | Native service commits folder mappings, UID allocation, revisions and tombstones in one SQLite transaction | No reused UID or partially published generation |
| Immutable snapshot | SELECT pins a metadata generation and ordered UID vector, with leases and bounded lifetime | Sequence numbers stay stable during a selected session |
| Decorator | Add per-account checks, response limits, deadlines, cancellation and aggregate metrics around the provider | No bypass through partial fetch or error paths |
| Dependency injection | Compose real and synthetic providers at startup. Use fake writers and clocks in tests | No runtime flag that substitutes demo data when a real read fails |

The Go provider interface separates the generated fixture and native reader.
The fixed UID and synthetic block slice are limited to the demo provider.

### Provider contract to implement

| Operation | Inputs | Outcome |
| --- | --- | --- |
| OpenAccount | authenticated identity, protocol version | account-bound lease and supported features |
| ListFolders | lease, generation | opaque folder keys, escaped segments, delimiter, selectable state |
| Select | lease, folder key | generation lease, UIDVALIDITY, UIDNEXT, count |
| Page | lease, generation, after UID, limit | ascending UIDs, internal dates, sizes, revision handles |
| Fetch | lease, generation, UID, expected revision, requested sections | verified length, digest, one bounded MIME response or typed error |
| Release / Cancel | lease, request ID | free resources even on socket loss |

Reject invalid lengths before allocation. Include an explicit protocol version,
correlation ID and deadline. Accept only server-issued handles. Reauthorize
each lookup. Never accept host paths, SQL or a client-selected account ID.
Keep date and UID searches metadata-only. Resolve envelope and body structure
in RAM when requested. Scope internal digests to the private service.

## Architecture review and release blockers

### Critical — A committed catalog cannot freeze the files

Keep Outlook running. Prefer short transactions through a verified read-only
helper. Use the existing protected MacCatalogCapture SQLite online backup when
a consistent scan would otherwise hold a long transaction. Capture once per
refresh, share the generation and dispose promptly. Bound disk, time and WAL
growth. Never use immutable mode on a live file, force checkpoints, recover
the source, or delete WAL, SHM or journals. See [SQLite online backup](https://www.sqlite.org/backup.html)
and [read-only WAL constraints](https://www.sqlite.org/wal.html#read_only_databases).

ProfileRecovery.ReadOffline assumes a static tree. Add a separate live
dependency reader before enabling production. Pin directory handles. Reject
symlinks, path traversal, nonregular files, duplicate physical files and
ambiguous ownership. Capture identity and digest for every dependency. Recheck
the complete ownership set, file identity, size and timestamps after reading.
Compare the produced bytes to the published digest. A newer catalog can
invalidate a read but cannot supply replacement pieces under the old revision.
Re-scan from scratch on conflict. Never silently serve revised bytes.

No amount of rechecking guarantees a point-in-time filesystem snapshot. If
Outlook evicts a file before backup, the bridge may permanently lose access.
Expose this as an unresolved record and keep the last archive result. Never
claim guaranteed backup of server-only or evicted messages.

### Critical — Stable IMAP identity without a payload store

[IMAP UID semantics](https://www.rfc-editor.org/rfc/rfc9051.html#section-2.3.1.1)
require immutable identity. Keep a small, private SQLite ledger of generated
metadata only. This is new bridge state, separate from the optional catalog
copy. It contains no subjects, addresses, MIME, filenames or attachments.

- Map profile incarnation, account and folder keys to UIDVALIDITY and next UID.
  Store opaque record keys, dependency/output digests, policy version, internal
  date, byte length, UID, generation and retirement state.
- During discovery, verify eligible bytes in bounded memory, hash and discard.
  Reuse unchanged verified metadata after dependency checks. Re-read and
  verify bytes at FETCH. This trades additional I/O for zero payload storage.
- Reserve a new ascending UID for a newly ready or changed item. Retire the
  old UID. A move retires the source mapping and allocates a destination UID.
  Message-ID alone cannot identify records. Never recycle tombstones.
- If an old selection requests bytes now unavailable, return tagged NO before
  a literal starts. Close on mid-response failure. Require reselection on
  generation expiry. Never substitute newer bytes or a zero-length success.
- Keep UIDVALIDITY stable across ordinary restarts. On ledger loss, reset or
  UID exhaustion require a strictly newer validity epoch before publishing.
  Use an independently retained monotonic epoch or block until a newer value
  is established. Test clock rollback, restore and interrupted transactions.

### High — Retrieval cost and partial delivery

Start with one in-flight message, a 32 MiB per-file limit and 64 MiB combined
input/output budgets matching the reader. Measure both processes' peak RSS
including MIME parsing, Go section extraction and IPC buffers. Reject work
before allocation when over budget. Avoid simultaneous full copies in both
processes by transferring verified chunks with backpressure. No disk fallback.
One fetch may reuse a verified buffer for several sections. Each later FETCH
revalidates. Rate limit failed logins, cap connections and set read deadlines.
Disable unnecessary capabilities. Reject unsupported searches explicitly.

### High — Archive correctness

Mail-Archiver opens folders read-only but uses DeliveredAfter for incremental
discovery. An older item becoming available later can be skipped. Use a full
scan for initial validation. Add UID-based discovery tied to UIDVALIDITY and
periodic reconciliation in a separate Mail-Archiver change. Never advance a
checkpoint over an unresolved failed UID without a retry queue. Verify
duplicate handling when a better revision shares Message-ID. Preserve prior
backups on source deletion. Disable retention and restore for these accounts
in both UI and service code. The IMAP service must deny writes independently.

## Implementation and test sequence

| Milestone | Work and acceptance |
| --- | --- |
| 0. Local protocol demonstration — implemented | TLS, single-user login, NAMESPACE, LIST, STATUS, EXAMINE, read-only SELECT, date and UID queries, raw and partial FETCH. Verify actual MailKit 4.17.0 discovery and attachment bytes. Deny STORE, APPEND, COPY, CREATE and other mutations. |
| 1. Provider boundary | Move all fixture assumptions behind the contract. Test two accounts, duplicate IDs, Unicode paths, empty folders, UID gaps, range endpoints, wildcard handling and cross-account denial. |
| 2. Native live reader | Implement protected catalog access and live dependency checks from the Reader design. Exercise committed WAL, writer activity, replacement during every read phase, disappearing files and access denial on disposable Mac profiles. No writes in Data. |
| 3. Identity and publication | Add the metadata ledger, deterministic output policies, tombstones and atomic generation publication. Replay crash, ledger reset, policy change, moves, late attachments and duplicate Message-ID cases. |
| 4. Private transport | Implement authenticated duplex RPC, explicit error mapping, cancellation and memory accounting. Disconnect at every response boundary. Fail closed on peer or lease mismatch. |
| 5. Production IMAP adapter | Replace the fixture with the RPC provider. Test MailKit folder enumeration, UID SEARCH, date fallback, BODYSTRUCTURE, sections, flags, reconnect and partial downloads against independent expected EML hashes. |
| 6. Archive integration | Run a disposable Mail-Archiver/PostgreSQL stack. Validate initial backup, repeat sync, delayed historical delivery, interrupted sync, restore rejection, attachment hashes and source removal. Only the archive stores mail. |
| 7. Release gate | Test Intel and Apple Silicon, quantify scan duration, WAL growth, peak RSS, fetch latency and unresolved counts. Inspect host staging, Docker mounts, image layers and logs for payload leakage. Require zero unauthorized writes and zero wrong-UID deliveries. |

## Validation evidence and scope

The local smoke test checks TLS, wrong-user rejection, full and partial fetch,
binary attachment equality, date search and write denial. The .NET check uses
MailKit 4.17.0 and compares raw bytes with Olk15.Reader. Adding NAMESPACE fixed
a real discovery failure. Go tests cover stale and missing files and search
boundaries. Run the [local commands](../README.md) to reproduce them.

Production acceptance remains open. The partial local Reader fixture had no complete cache/source pair. Use a dedicated test profile with
independently verified messages and detached parts. Passing the demo says
nothing about actual account coverage, synchronization speed or recoverability.
