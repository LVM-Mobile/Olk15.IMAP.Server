# Multiple archive readers for the read-only IMAP server

Design • 2026-12-23 • [PST pilot implemented](Pst.md)

**Current implementation.** Separate .NET executables compile the same ReaderProtocol and ReaderRelay sources. This isolates dependency versions. The immutable PST pilot uses a memory snapshot and an atomic identity manifest instead of the proposed SQLite inventory. It rechecks all content at startup and uses flat folder IDs. The factory, advanced recovery, large-file support and wider release gates below remain proposals.

## Decision and scope

Register trusted, compiled-in .NET mailbox modules by explicit format ID. Keep one selected archive and one IMAP login per deployment. Run several deployments concurrently with distinct endpoints, credentials, certificates and state directories. This supports several formats and simultaneous readers without changing protocol 2. A unified login across archives is a separate feature with different identity and routing requirements.

Keep classic Outlook for Mac and add offline Unicode PST as the second format. EML directories and uncompressed MBOX are possible later modules. Live PST, OST, writable mailboxes and runtime DLL discovery are outside this first release.

| Option | Cost and consequence | Decision |
|---|---|---|
| Add a Go provider per format | Gives the IMAP process filesystem access and duplicates reader-side validation | Keep the Go fixture for demos |
| Compiled bridge modules | Reuse the relay, keep files on the reader host, review each dependency at build time | Default |
| Dynamically loaded assemblies | Requires versioning, distribution and trust controls. Code runs with reader permissions | Defer |
| Separate reader executable | Can isolate native parsers or support another language. Must implement the full transport contract | Future option with wire conformance tests |

## Current call paths and development patterns

The baseline includes the working tree's health and diagnostics changes. Recheck them when merging.

| Area | Current methods and ownership | Planned boundary |
|---|---|---|
| Go frontend | main.go selects fixtureSource or one remote. session.go calls provider.Index() (*index, error) and provider.Payload(uint32, item) ([]byte, error). provider.go partitions by folder and shares one resolved binding per unresolved item. | Preserve both methods. SELECT pins a folder view. A later FETCH must return those bytes or fail. |
| Relay | bridge/Program.cs opens a ledger, constructs TestMailbox or Mailbox, primes the index, then runs ServeRelayAsync over outbound pinned TLS. | Move selection to a factory and pass an opened mailbox into a format-independent relay loop. |
| Bridge API | bridge/Mailbox.cs defines IMailbox.IndexAsync() and FetchAsync(uint validity, uint uid). Program.cs also type-checks Mailbox for Schedule, Degraded, Diagnostics, Status, FailureFrame and FailureDetails. | Make these dependencies explicit. TestMailbox is a real compatibility case. |
| Outlook catalog | Mailbox.ReadCatalogAsync → MacCatalogCapture.CreateAsync → ProfileCatalog.Probe and Read or ReadInventory → Prepare, PinFiles, Eligible, Publish. | Keep catalog completeness, account selection, native/cache policy, Folder-N and Recovered/Cache inside OLK15. |
| Outlook content | Mailbox.FetchAsync → TimedRead, Read, Finish → LiveFiles.Candidates, Recover or RecoverCache → ProfileRecovery.Recover or RecoverCachedHtml. AttachmentDiscovery.Get supplies a fallback index. Olk15Item.Read parses individual blocks. | Keep ownership checks, file stamps, reconstruction, retry classification and limits in this module. |
| Persistence | Ledger.ReadPublished, Publish, Bind, RetryLedger.Fail, DueRetry and ClearFailure rely on long record IDs, Validation, LiveFiles.FileStamp and OLK15 policy. TestMailbox also uses Ledger. | Preserve existing schema and identity for both. Share descriptors and encoding first. |
| Reader repository | Olk15.Reader/src separates Olk15.Reader block parsing from Olk15.Profile recovery. Bridge.csproj compiles local bridge/Reader and bridge/Profile sources. | Retain standalone builds. Preserve the guarded opener and revision adaptations documented in THIRD-PARTY-NOTICES.md. Avoid placing IMAP interfaces in the parser. |
| Mail-Archiver | Services/Factories/ProviderEmailServiceFactory selects registered providers explicitly. Services/Providers has dedicated EML, MBox and Olk15 import services plus IMAP sync helpers. | Follow explicit dispatch and small interfaces. Keep import queues, EF state and MIME cleanup out of the reader. Validate through ordinary IMAP sync. |

## Proposed interfaces

Keep contracts internal to bridge/ for the first two formats. The following signatures describe the target after migration. Keep startup probes local and read-only.

```csharp
internal interface IReaderModule
{
    string FormatId { get; }
    Task<ProbeResult> ProbeAsync(SourceSpec source, CancellationToken ct);
    Task<IMailbox> OpenAsync(ReaderOptions options, CancellationToken ct);
}

internal interface IMailbox : IAsyncDisposable
{
    Task<byte[]> IndexAsync();
    ValueTask<FetchResult> FetchAsync(uint validity, uint uid);
}

internal interface IReaderHealth
{
    bool Degraded { get; }
    string Diagnostics();
}

internal interface IRetryWork
{
    void Schedule(uint? foregroundUid);
    string Status();
}
```

- SourceSpec contains a local path and format ID. ProbeResult returns selectable opaque account IDs and counts. Keep legacy OLK15 probe JSON via an adapter. ReaderOptions adds selected account, instance state directory and validated format options. Reject duplicate IDs, unknown formats and incompatible flags before touching state.
- OpenAsync owns the source, exclusive instance lock and store until disposal. Dispose after stopping refresh/retry work and draining reads. Keep the mailbox alive across transport reconnects. Startup cancellation must release partially opened resources. Retain the current bounded fetch and RPC deadlines.
- IndexAsync returns immutable UTF-8 generation JSON. Reuse the exact array while unchanged. Extract a shared encoder from Mailbox.Encode with capability flags supplied by the host. Map descriptors to source locators before sorting by UID. Validate and encode inside the publication transaction, swap the view only after commit.
- FetchResult is a closed set of success with nonempty owned wire bytes, stale, or classified failure with bounded legacy and optional detailed frames. Convert existing failure fields at the OLK15 adapter first, then return them directly from the operation. The transport owns hashing, framing and negotiation. No shared mutable last-error state across requests.
- IReaderHealth supplies readiness and bounded diagnostics. IRetryWork is optional. Preserve heartbeat-triggered refresh after acknowledgement independently of retry support. Execute publish and bind on the single RPC owner. Background work returns candidates tagged with generation and is discarded when obsolete.
- Keep archive enumeration and recovery private to each format. The PST-specific API below can be implemented by either parser. Share a scanner only after another format demonstrates matching semantics.
- Add an immutable capabilities record to the opened mailbox for detailed failures and progress. Derive wire flags from it. Supply neutral stats when no retry worker exists. For desktop diagnostics implement the diagnostics.go allowlist with positive generation, validation_age_seconds and degraded=0 or 1 within 1024 ASCII bytes. Preserve legacy test behavior.

## Compatibility rules

- Keep big-endian request pairs and length-prefixed responses. With validity zero, support 0 full index, 1 conditional, 2 readiness (0x82 or degraded 0x83), 3 retry stats, 4 detailed failure opt-in, 5 diagnostics and 6 progress opt-in. Preserve existing progress and failure framing. Advertise only supported features. Reset all negotiation and sent-index state on each connection. First conditional request after reconnect returns a full index.
- Validate version 2, nonzero validity and next, strictly increasing positive UIDs below next, nonempty folders and at most 32 MiB of index JSON. Verified entries have a wire length from one byte through 64 MiB, exact size and SHA-256. Unresolved entries have zero size and empty digest. Successful FETCH includes the 32-byte digest prefix. Never substitute newer content. Preserve existing stale and classified error behavior.
- Keep the original OLK15 ledger path, catalog-newline-account binding, retry policy and UID allocation. Never migrate numeric IDs via lossy string hashes. No message bodies, attachment caches or source paths in diagnostics. Preserve the existing protected Mac capture requirement.

## PST reader selection

See the [PST library review](PstLibraryReview.md) for the comparison, package inspection and test protocol.

**Open-source prototype.** Start with Meziantou.Framework.Email 1.0.4. Its net10.0 package exposes node IDs and MAPI-to-MIME conversion. Verify bounded random access and the Pkcs dependency change before integration. Keep XstReader.Api plus MimeKit as a fallback.

**Commercial comparison.** Independentsoft.Pst 2.0.360 exposes explicit read-only stream access and lookup by entry ID. Compare it with the open-source prototype if licensing permits. Use Aspose.Email as a further reference only with a license suitable for fidelity testing.

**Decision gate.** No candidate has passed runtime testing. Retain OLK15 alone if the candidates cannot meet the release criteria. Keep experimental dependencies outside the default bridge build.

### PST-specific interfaces and data flow

Proposed local adapter methods, independent of the selected library's public names

| Method | Contract |
|---|---|
| OpenReadOnlyAsync(snapshot, ct) | Return a disposable, single-owner store. Verify Unicode PST variant, file binding, limits and supported features. Reject OST, ANSI and password-protected inputs for v1. |
| EnumerateFoldersAsync(ct) | Stream folder key, parent, class and expected counts where available. Detect cycles, repeated keys and incomplete traversal. |
| EnumerateItemsAsync(folderKey, ct) | Stream opaque store-scoped entry keys, class and dates. Distinguish ordinary mail, associated items, search folders and non-mail objects. |
| ReadMessageAsync(entryKey, ct) | Resolve directly in the pinned store, verify identity and folder, expose headers, addresses, bodies, attachment metadata and bounded content streams. Dispose before advancing. |
| RenderAsync(message, policy, output, ct) | Produce deterministic MIME into a bounded sink. Return provenance, byte count and digest or a typed rejection. |
| DisposeAsync() | Stop pending operations and release handles and temporary metadata. No Outlook installation or automation. |

1. Accept an offline immutable PST snapshot outside the IMAP container. Use a protected read-only snapshot or equivalent enforced immutability. A read-only file handle alone cannot stop another writer. Bind the open store to the same snapshot used for hashing. Reject path substitution, source mutation and mismatched fingerprints. Refuse publication when the platform or library cannot provide the guarantee. No hot updates in v1.
2. Open a separate SQLite store under the instance lock. Bind format, store SHA-256, account and renderer policy version including runtime and dependency versions. Persist binary folder and message identifiers losslessly, validity, monotonic next UID, arrival, sent, size, digest and provenance. Never use subject, Message-ID, display name or file offset as identity. Derive a stable IMAP folder component from the folder key, reserve INBOX for the confirmed default inbox, and test hierarchy and sibling collisions. Exclude virtual search folders to avoid double enumeration.
3. Build a private staging inventory. Reconcile physical counts against accepted, excluded and quarantined items per folder. Reject duplicate keys, missing subtrees, unreadable tables or unexplained count mismatches. Abort on structural failures. Report explicit per-reason counts for unsupported or incomplete messages. Require review of exclusions before exposing a partial archive.
4. Prefer proven original complete MIME. Transport headers alone do not qualify. For reconstruction use deterministic header order, encoded words, CRLF, transfer encodings, collision-checked MIME boundaries and stable fallback dates/IDs. Preserve alternative bodies, related resources, filenames, Content-IDs and nested messages. Never fetch linked resources. Quarantine unsupported RTF-only, ambiguous attachments and signed/encrypted content lacking verified original bytes. Label reconstructed content in the inventory and operator report. Do not imply original signatures are valid.
5. Preflight every accepted message into a counting hash sink before initial publication. Persist metadata only. Atomically validate and commit descriptors and next UID together. Reuse committed metadata on restart only after fingerprint and policy checks. Re-render requested content into a bounded buffer, compare digest and length before sending anything. Return stale and mark degraded on mismatch. Never silently update a verified UID. Require explicit reprovisioning with a new client binding for archive or renderer replacement.
6. Measure cold scan cost separately from warm startup and random FETCH. Budget total nodes, folders, nesting, attachment count, decoded bytes, wall time and memory before enabling deployment. Stop on budget exhaustion without publishing a truncated view. Keep parser work off the RPC owner. Use an isolated worker with enforceable limits if cancellation or allocation cannot be bounded inside the library.

## Architecture review and decisions

Kimi reviewed the general design and a follow-up PST design summary as architect. The review covered proposals only. The decisions below incorporate the feedback and specify how to test it.

| Risk raised | Resolution and acceptance test |
|---|---|
| A byte array does not express a pinned generation | Keep protocol 2. Go already pins immutable folder descriptors in session.view. Use an internal immutable reader view containing generation ID, encoded index and UID map. Capture it per operation. Reject obsolete binds. Never reuse a UID within validity. Hold SELECT across refresh and reconnect, then fetch old UIDs and verify identical bytes or stale. A wire generation token would be needed if historical views had to stay fetchable. |
| Source replacement and ambiguous paths | Verify the same immutable object at open, scan and read. Test links, root swaps, aliases and modification during and after scanning. For a future EML reader define case and Unicode collision rules before mapping names. |
| Inconclusive scans retire valid UIDs | Only complete, stable scans can prove absence. Preserve OLK15 deferred mappings. PST replacement requires a new instance. Inject I/O and permission errors and compare the entire committed mapping before and after restart. |
| Resource exhaustion and retention | Use one scan per instance and a bounded queue. Retain old views only while Go sessions or in-flight operations reference them. Release on unselect, disconnect and completion. Exercise many refreshes, deep MIME, stuck reads and slow clients. Verify memory plateaus and shutdown finishes within configured limits. |
| Conversion changes content | Version the full rendering profile. Run golden fixtures with different locales, time zones, fresh processes and restarts. Compare exact sizes and hashes. A changed policy must refuse the old state. |
| Crash splits publication from persistence | Single writer lock per state directory. Use unique generation/key and validity/UID constraints. Stage under an unpublished generation, then commit the active pointer, mapping and counters in one durable SQLite transaction. Rebuild the in-memory view from that pointer on restart and discard abandoned staging rows. No external descriptor files. Kill before, during and after commit and before the view swap. Verify all-old or all-new results. |

## Implementation plan and release gates

Each numbered change can be reviewed and reverted independently. Start the parser experiment before committing to a dependency.

1. **Freeze compatibility.** Capture synthetic OLK15 live, demo and test-data transcripts and sanitized ledger fixtures. Cover --probe, --test-data-check, inventory commands, verified cache, legacy clients, retry details, progress, health, conditional indexes and reconnect. Record baseline UIDVALIDITY, UIDNEXT, UIDs, arrivals and payload hashes. Run make test and the existing Python regression suites with generated data.
2. **Prove PST feasibility.** Build a standalone .NET 10 console spike on macOS including Apple Silicon. Use generated Unicode PSTs with more than 50 messages in one folder, duplicate Message-IDs, nested folders, international headers, HTML/CID, binary attachments, embedded mail, protected mail, malformed records and oversize output. Compare independent expected counts, decoded bodies and attachment hashes. Confirm opaque IDs resolve directly after reopen without rescanning the archive per FETCH. Record dependency versions, terms, peak RSS, cold scan throughput and median/p95 fetch latency. Reject candidates requiring source writes, Outlook or silent data loss.
3. **Extract the host.** Move wire DTOs and encoder to bridge/Protocol, contracts to bridge/Readers, and ServeRelayAsync to a relay class. Wrap Mailbox and TestMailbox before moving code. Keep inventory and audit commands separate. Replace concrete checks one at a time. Preserve positional OLK15 arguments and existing platform checks. Run baseline comparisons after each extraction. Check retry compatibility across rebuilds because RetryLedger.RetryPrefix uses the module version ID.
4. **Isolate deployment state.** Add a proposed Bridge serve --format pst --source PATH --instance ID and matching probe command. Resolve an allowlisted instance ID to private settings. Extend init.py and compose.live.yaml or provide a companion Compose file. Parameterize project name, loopback IMAPS and relay ports, certificate paths and state root. Keep existing defaults. Example assignments are OLK15 on 29993/19994 and PST on 39993/39994. Mount only each server configuration in its container. Reject shared writable state, wrong certificates, cross-bound accounts and conflicting ports. Leave the Outlook desktop chooser unchanged until a separate PST picker is tested.
5. **Implement PST publication and FETCH.** Add bridge/Readers/Pst with an adapter, renderer, inventory report and dedicated ledger. Start with an offline preflight command and then expose the committed view through IMailbox. Exercise cancellation, renderer drift, corrupt stores, missing state, duplicate starts, crash points and 32 MiB/64 MiB boundaries. Keep credentials, paths, message headers and content out of logs. Test that the source hash stays unchanged.
6. **Run interoperability and release checks.** Use make integration for the existing flow and extend the synthetic harness to start both deployments. Exercise LIST, SELECT, STATUS, UID SEARCH, partial and full FETCH, read-only rejection, reconnect and simultaneous clients. Sync two isolated Mail-Archiver accounts twice. Compare source coverage, expected exclusions, duplicate handling, attachment integrity and incremental behavior against the baseline. Verify disconnecting one reader leaves the other usable. Publish measured limits, setup, license notices and recovery steps in README.md before enabling PST.

**Rollback.** Stop only the new instance, retain its state for diagnosis and revert the module registration. Keep the legacy OLK15 command, credentials and ledger in place. Never point a PST client at an unrelated ledger. Treat loss of identity state as a new deployment with fresh client enrollment and full resync.

**If one endpoint becomes mandatory.** First support multiple logins by mapping each authenticated account to a dedicated provider, relay identity and health state. A single login merging sources would additionally require namespaced folders, persistent composite UID routing, per-source failure policy and tests for partial outages. Neither requires changing the low-level PST parser.
