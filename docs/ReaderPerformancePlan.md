# OLK15 reader performance and recovery plan

Draft for review · 23 December 2026 · Baseline `f2564d7`

**Goal** — Reduce repeated recovery work and keep foreground IMAP operations responsive while protecting message integrity. Start with failure classification and retry scheduling. Measure each change separately before increasing concurrency.

## Evidence and priorities

| Observation | Engineering decision |
| --- | --- |
| 5,302 active retry records included 2,966 replacement UIDs marked Changed. | Track pending revalidation separately from confirmed failures. |
| Of 1,325 MissingPart records, 1,303 had a decoded resource shorter than its MIME declaration, 12 had an unresolved inline reference and 10 had no pinned native source. | Classify the first failed check. A size difference alone cannot establish truncation or justify accepting the content. |
| Two metadata passes over 5,302 failed records took 303 and 314 seconds. A pass overlapping bulk export took 1,517 seconds. | Prioritize reducing filesystem operations. Test shared-storage contention separately. |
| Two warm in-memory trials on 67,373 unchanged rows took 1.22–1.29 s to load and 3.15–3.23 s to publish and encode, with about 763 MB of cumulative managed allocations per cycle. | Skip redundant writes and encoding before attempting a larger ledger redesign. |
| Local parsing of 10.89 GB across 22,792 files allocated 21.42 GB cumulatively. Median and p95 were 16.8 and 68.8 ms per group during concurrent checksum verification. | Benchmark parsing separately from remote I/O and full recovery. Allocation totals do not measure peak memory. |
| Indexed retry selection took about 0.005 ms versus 62 ms for a full statistics query on the backup. | Keep the due-time index. Move reporting off the foreground request path. |

The private export and detailed measurements stay outside version control. Use synthetic fixtures for regression tests. Compare the baseline and candidate on the same host, storage, fixture, runtime and cache state. The figures above describe different workloads and are not directly comparable speedups.

## Invariants for every change

- Open Outlook data read-only. Retain safe path checks, file identity, ownership, digest, MIME validation and resource limits. Never log message content, personal identifiers or source paths in new instrumentation.
- Preserve UIDVALIDITY, UIDNEXT monotonicity and the UID of unchanged messages in the same folder. A changed revision or move follows the existing UID replacement rules. A stale selection must never receive replacement bytes under an old UID.
- Retain one ledger writer, atomic generation publication, retry persistence and the last usable view after failed refresh. Keep filesystem I/O outside write transactions.
- Preserve plain CLI output, negotiated protocol 2 behavior and bounded JSON diagnostics. Keep OLK15 policy in the OLK15 reader. Test shared relay changes against the fixture and PST readers if present.

## Delivery sequence

### 0. Establish a repeatable baseline

- [ ] Add aggregate timers and counters for catalog capture, pinning, file opens, bytes read, parsing, retry selection, publication, encoding, foreground wait, queue age and successful recovery. Distinguish client calls, cached refusals and background attempts.
- [ ] Generate a small correctness fixture and a scale fixture with about 67,000 records, 5,300 failures, native and cache-only mail, large attachments and groups with 70–100 files. Include unchanged, repaired, moved, missing and malformed inputs.
- [ ] Record one cold and at least three warm runs, first FETCH, p50/p95 latency, allocations, peak RSS, rows written and time to observe a repair. Include continuous FETCH and a separate concurrent-copy run.

**Exit criterion** — Baseline and candidate can replay the same inputs and compare descriptors, output hashes, failure reasons and timings without production access.

### 1. P1 — Classify failures and avoid futile retries

Work in `bridge/Profile/NativeRecovery.cs`, `HtmlResources.cs`, `CacheRecovery.cs`, `bridge/Mailbox.cs` and `bridge/RetryLedger.cs`.

- [ ] Retain the compatible MissingPart response while recording an internal reason for declared-size mismatch, absent inline reference, attachment-count mismatch or missing dependency. Distinguish inaccessible storage and timeouts. Record counts and sizes only.
- [ ] Confirm repeatable failures once against unchanged evidence. Then wait for dependency or recovery-rule changes, a manual retry or a bounded periodic recheck. Keep transient I/O backoff and jitter. Preserve a path to recovery when the original path was absent.
- [ ] Replace build-wide ModuleVersionId invalidation with explicit rule versions by recovery class. Preserve existing deadlines and attempt history on compatible upgrades. Spread legacy fingerprint migration over time. Do not equate Changed with a recovery-rule upgrade.

**Exit criterion** — An unchanged mismatch survives restart and several retry intervals without repeated content reads after confirmation, except for scheduled revalidation. A repaired file becomes eligible within the defined sweep window. An unrelated build does not make the entire queue due. Every unresolved mismatch continues to fail explicitly.

### 2. P1 — Bound metadata reconciliation

Work in `Mailbox.Prepare`, `PinFiles`, `LiveFiles` and `AttachmentDiscovery`.

- [ ] Replace unconditional invalidation of all failed rows with a deduplicated set of new, changed, due and explicitly invalidated records. Publish new arrivals before older backfill.
- [ ] Maintain a rotating, fair sweep for missed events and relocated files. Persist the cursor or resume fairly after restart. Start with a proposed 30-minute maximum recheck interval under normal storage conditions. Report overdue coverage.
- [ ] Share a bounded I/O budget across metadata, discovery and retries. Reserve foreground capacity. Pause extra background work under sustained storage pressure. Retain fetch-time checks before and after reading.

**Exit criterion** — On a stable fixture with no due failures, target at least 80% fewer pinning opens over a complete sweep window than repeated full rescans. Verify repair detection with notifications disabled, no starvation under continuous FETCH, and no removal after an incomplete scan.

### 3. P2 — Publish only changed ledger state

Work in `bridge/Ledger.cs` and `bridge/Mailbox.cs`.

- [ ] Compare the prepared generation with the latest committed bindings, including FETCH resolutions and retry changes made during the scan. Separate successful validation time from descriptor changes.
- [ ] Skip redundant item writes and index serialization when the published descriptors are unchanged. Persist changed evidence and reconcile retries even if the wire index can be reused.
- [ ] Stage changed, inserted and retired rows, validate the resulting generation and commit once. Keep the old view on cancellation, validation failure or SQLite rollback.

**Exit criterion** — Replaying an identical catalog produces zero item or verification rewrites and identical index bytes. Target at least 75% lower warm publication time and allocations. Test a binding during refresh, crash before commit, folder move, source replacement and restart from the prior ledger format.

### 4. P2 — Reduce MIME copies and repeated parsing

Work in `bridge/Reader/Internal/MimePayloadParser.cs`, `bridge/Profile/ProfileRecovery.cs`, `bridge/Mailbox.cs` and the relay. The working tree moves relay code from `Program.cs` to `ReaderRelay.cs`. Check equivalent parser changes in the sibling Olk15.Reader repository.

- [ ] Carry the validated date and final payload digest with the exact immutable byte buffer. Retain independent proxy verification. Invalidate cached metadata whenever output bytes change.
- [ ] Validate Base64 in bounded chunks with strict whitespace, padding, truncation and chunk-boundary tests. Preserve original bytes, CR-only offsets and protected-content behavior.
- [ ] Re-run the allocation profile before changing normalization or introducing pooling. Never return pooled storage while a MIME entity or relay still references it.

**Exit criterion** — Byte-identical successful output, identical rejection of malformed inputs and no size-limit regression. Target 25% lower managed allocations on the same large-message fixture without worsening foreground p95.

### 5. P3 — Keep diagnostics available under load

- [ ] Publish bounded aggregate counters with a generation and sample age. Refresh outside the per-FETCH path while preserving single-writer ownership. Mark stale samples explicitly. Never infer health from cached counters.
- [ ] Exercise busy, disconnected, degraded and recovering states. Retain the 1,024-byte JSON limit, legacy output and absolute RPC deadlines.

**Exit criterion** — A ten-minute continuous FETCH run has no false health resets. Target p99 under 250 ms for the local status endpoint. Test the actual HTTP endpoint separately from the in-memory health sample.

## Verification and release

Run the following checks after each applicable increment from the server checkout on macOS. Add the new phase-specific cases to the fixture suites.

```sh
dotnet build bridge
go test -race -count=1 ./...
go vet ./...
python3 test_reader_health.py
python3 test_retries.py
python3 test_fast_processing.py
python3 test_fast_processing.py --scale
OLK15_HEALTH_SOAK=1 go test -timeout 13m -count=1 -run '^TestFetchHealth$' -v
```

1. Attach a before/after table and compatibility results to each change. Treat numerical targets as proposed engineering goals. Block release on data-integrity or UID regressions.
2. Stage matching bridge and proxy binaries against an isolated fixture. Verify legacy interoperability and rollback before any production cutover.
3. For an approved deployment, retain the previous binaries and back up the quiescent ledger. Confirm TLS, readiness, UIDVALIDITY, sample digests, queue progress and downstream archive reconciliation.
4. Roll back binaries on mismatched content, unexplained UID churn, lost retry state or persistent readiness failures. Keep the latest compatible ledger. Never restore an older UID sequence after clients have observed newer UIDs.

**First implementation batch** — Phase 0 instrumentation and phase 1 failure classification, followed by retry policy behind a separately testable change. Keep metadata, ledger and MIME optimizations in later batches so their effects can be measured independently.
