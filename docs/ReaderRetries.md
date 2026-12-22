# Desktop IMAP reader retries

The Mac bridge owns message recovery. The Go proxy reports the result to
IMAP clients. Both components should be upgraded together. Existing desktop
ledgers acquire a retry table and a due-time index on first use. Keep the
ledger with its profile and account across upgrades. No mail database
migration or client configuration change is required.

## Observing progress

Run these commands from the IMAP Server checkout on the Mac.

```sh
docker --context desktop-linux exec olk15.imap.server /imap reader-status
docker --context desktop-linux exec olk15.imap.server /imap retry-status
docker --context desktop-linux logs --since 15m --follow olk15.imap.server
tail -f .local/desktop-agent.log
```

The first command checks the latest reader health sample. The second asks the bridge
for aggregate counters using the existing authenticated channel. A busy
channel can return a temporary error. Docker also logs a sample each minute
when the channel is free. Look for `stage=retries`. The Mac log records
actual reads as `stage=fetch` with elapsed time and either a byte count or
an issue. Cached refusals increment a counter and appear in both logs. Treat
these logs as private because Message-IDs can identify mail. The reader
omits subjects, senders, recipients, bodies and source paths.

| Counter | Meaning |
| --- | --- |
| active | Published UIDs in the current account |
| verified | Bound payload digest and no outstanding failure |
| pending | Awaiting first verification or due for another attempt |
| deferred | Retry deadline in the future |
| quarantined | Automatic timed retries suspended for this revision |
| due | Subset of pending with an expired retry deadline |
| oldest_seconds | Age of the oldest outstanding failure |
| recovering | One background job is in progress when this is 1 |
| draining | Timed-out reads still finishing in the operating system |
| failures, retries, recovered, cache_hits | Failed attempts, retries started, successful retries and repeated reads avoided since bridge startup |

The first four message states sum to active. A UID stays in its ledger state
while a background job runs. A verified UID is a reader result. Only the archive
can confirm storage. A healthy reader may have many deferred or quarantined
messages. Rising cache hits with stable failure counts indicate that clients
are requesting known failures again.

### Health and diagnostics

The Desktop proxy polls the bridge every five seconds when the connection
is free. The local Docker health check reads the latest sample without
waiting behind a FETCH. Samples expire after 20 seconds. A new connection
starts in `checking-reader`. Only a response reporting bridge health can
establish readiness. A failed refresh retains the last validated generation,
reports `degraded` and fails the health check. An individual message failure
does not invalidate the entire generation.

The bridge checks saved evidence, UID mappings and catalog identity before
connecting. A failed startup exits for the Desktop agent to retry. For a
manual bridge launch, fix the catalog or restore the matching ledger before
restarting. Do not delete the ledger to clear a readiness error.

The three commands below request the same version 1 summary.

```sh
docker exec olk15.imap.server /imap reader-status --json
docker exec olk15.imap.server /imap retry-status --json
docker exec olk15.imap.server /imap recovery-status --json
```

The response contains `version`, `state` and `counters` within 1,024 bytes.
Counters include the plain retry fields, a process-local generation number,
`validation_age_seconds` and a numeric `degraded` flag. The generation number
resets on reader restart and is independent of UIDVALIDITY. A busy or old
bridge can return null counters. The command exits nonzero when counters
are unavailable or the reader is unhealthy. The existing plain commands
remain available.

The protocol keeps the original ready reply 0x82 and uses 0x83 for degraded
health. Request (0,5) returns aggregate counters. A new index advertises
`HealthV1`. Only after request (0,6) and its acknowledgement may the bridge
send 0x40000082 or 0x40000083 progress words before the final FETCH length.
The bridge sends them every two seconds while awaiting a long read.
The proxy keeps the original 90-second deadline. Negotiation resets on each
connection. Older peers receive no progress words and long reads can
therefore outlast the health sample.

## Finding a specific failure

Search by the original Outlook sent time with `message_date`. Use
`failed_at` to find when the request failed, including cached refusals.
Both use UTC+03:00 with second precision. The catalog sent time can differ
from the IMAP arrival time. A missing or invalid sent time appears as
`unknown` in the logs and is omitted from the IMAP error. Docker's
`--since` option filters by log time. Leave it out when looking up an old
message that might have failed recently.

For example, find messages sent during the minute starting at 14:32 on
December 19, then narrow the results by UID or Message-ID.

```sh
docker --context desktop-linux logs olk15.imap.server 2>&1 | grep -F 'message_date=2026-12-19T14:32:'
grep -F 'message_date=2026-12-19T14:32:' .local/desktop-agent.log
docker --context desktop-linux logs olk15.imap.server 2>&1 | grep -F ' uid=123 '
grep -F 'message_id=example@example.test ' .local/desktop-agent.log
```

The Mac log includes background retries. Docker logs classified failures
returned to clients. A BODY request followed by ENVELOPE can produce two
entries. The second may show `cached=true` with the same attempt count.
`attempts` counts failures in the current revision and issue class. Zero
means no failure was scheduled. `next_retry=none` indicates quarantine and
`next_retry=unknown` means no deadline was available. The catalog Message-ID
is logged when available and safe for a single log field. It may differ
from the embedded ID in a message that failed identity validation.

Replace 123 with the UID in the client error. To count actual failed reads
by reason, exclude cached refusals.

```sh
docker --context desktop-linux logs --since 1h olk15.imap.server 2>&1 |
  awk '/reader stage=fetch / && /cached=false/ {for(i=1;i<=NF;i++) if($i~/^issue=/) print $i}' |
  sort | uniq -c | sort -nr
```

An example of the tagged IMAP reply and its corresponding Docker log entry
is shown below. MailArchiver can show the reason wherever it preserves the
IMAP exception text. The server cannot control how a client summarizes errors.

```text
A42 NO [CANNOT] UID 123: Unsupported message format or MIME structure (UnsupportedStructure) sent=2026-12-19T14:32:07+03:00
reader stage=fetch uid=123 issue=UnsupportedStructure cached=false quarantined=true failed_at=2026-12-22T00:45:12+03:00 message_date=2026-12-19T14:32:07+03:00 folder="Folder-10" message_id="example@example.test" attempts=1 next_retry=none
```

| Reason | What to check |
| --- | --- |
| UnsupportedStructure | MIME structure or encoding outside the supported reconstruction rules |
| MissingPart, MissingFile, NoSource | Local download of the source message and required parts |
| ProtectedContent | Protected or signed content that cannot be rebuilt safely |
| IdentityMismatch, Ambiguous, AmbiguousBlock | Conflicting message identities or candidate blocks |
| InvalidData, UnknownExpectation | Damaged data or insufficient evidence of completeness |
| Inaccessible, UnsafePath | File availability and approved profile paths |
| LimitExceeded | Recovery size or resource limits |
| Discovery, Recovering, Busy, Timeout | Attachment lookup, queue status and storage responsiveness |
| Changed | Source mutation during validation, followed by catalog reconciliation |
| ReconstructionRequired | Recovery policy for this reader |

## Scheduling

The first content request validates a candidate. Duplicate requests such as
BODY followed by ENVELOPE consult the same ledger. A cached failure returns
immediately. A request never waits for a retry deadline. The client controls
its own request order. The bridge publishes recent arrivals before older
backfill and bulk file checks for previous failures. The bridge checks
for due work at each request boundary and every second while idle. One background worker takes changed revisions first, then the
earliest due deadline. An active foreground operation can delay dispatch
until its next boundary. A foreground read of the same UID joins an active
retry for the same generation. Reads of other UIDs can proceed concurrently.
Only the RPC owner applies results, after checking the generation and mapping.
A deferred mapping retains its UID and postpones due work by 30 seconds.
Queued work survives process restarts in the ledger.

| Issue | Default delays in seconds | Mac bridge environment variable |
| --- | --- | --- |
| MissingPart, MissingFile, NoSource, AmbiguousBlock | 300, 1800, 7200, 86400 | OLK15_RETRY_MISSING |
| Inaccessible, Unavailable | 5, 15, 60, 300 | OLK15_RETRY_UNAVAILABLE |
| Timeout | 10, 60, 300, 1800 | OLK15_RETRY_TIMEOUT |
| Attachment discovery pending | 2, 5, 15, 30 | OLK15_RETRY_DISCOVERY |

The last step repeats. The bridge applies ±20% jitter, rounded to the nearest
second with a one-second minimum. A different failure class restarts the
schedule. A completed attachment inventory can unblock a waiting FETCH early.
To override a schedule, set the variable in the **Mac reader process**
environment before starting it. Use one to ten nondecreasing comma-separated
integers between 1 and 604800. Existing deadlines remain in force. Relay
reconnects have their own bounded backoff. A disconnected reader cannot
record a per-message failure.

A reconstruction has a 60-second budget. A filesystem call can continue
after timeout. Its late result is discarded, the same UID cannot start a
second read, and background retries pause until timed-out calls finish. With two
or more outstanding timed-out calls, new reconstructions fail temporarily
to bound resource use. If draining persists, check profile storage access
and the Mac reader log. A proxy transport timeout and a reconstruction
timeout are separate events.

Other failures, including InvalidData, UnsupportedStructure, ProtectedContent,
IdentityMismatch and LimitExceeded, enter quarantine. The ledger stores
per-UID failure class, attempt count, first and last failure times, next
deadline in UTC Unix seconds and revision fingerprint. A null deadline
means quarantine. Reconciliation checks failed candidates' direct file
stamps and catalog evidence. A replacement UID for a failed record goes
to the front of the retry queue. A new bridge build or recovery policy
invalidates cached failures. Successful recovery clears the failure.
The bridge still checks identity, size, digest and file evidence. It never
serves replacement content under a stale UID.

## IMAP and archive behavior

The Desktop index advertises `FailureDetails`. The proxy enables it once
per connection with control request (0, 4). The bridge acknowledges with
0x82. Detailed failures use a length prefix with the high bit set and a
JSON payload of at most 4096 bytes. These frames cannot become MIME data.
The proxy sends only the UID, reason and available sent time to the client.

Without negotiation, protocol 2 reserves short frames of at most 32 bytes for failures. An empty
frame is an unclassified failure. Classified frames start with 0xC1 for
quarantine or 0xC2 for temporary failure, followed by the ASCII issue name.
0xC3 and 0xC4 mark the corresponding cached results. The proxy maps only
known issue names to local descriptions. Successful frames retain their
SHA-256 prefix and a nonempty payload. The private control request (0, 3) returns aggregate
counters. The Go proxy maps temporary failures to `NO [UNAVAILABLE]`
and quarantine to `NO [CANNOT]`. In a multi-message FETCH it can return
readable messages and end the command with NO. Temporary failures take
precedence when both occur.

All published messages remain visible. A new backlog still requires a first
attempt per requested message. MailArchiver can continue counting refusals
as failures, retaining its last-sync timestamp and requesting the same UIDs
on later runs. This server change reduces repeated reconstruction work.
It cannot advance a client's checkpoint or force it to fetch new mail first.

## Verification and rollback

Use disposable profiles as described in [FastProcessing.md](FastProcessing.md).
Run `go vet ./...`, `go test -race ./...`, `dotnet build bridge`,
`python3 test_retries.py` and `python3 test_fast_processing.py`.
The retry fixture manipulates deadlines only in a temporary SQLite database.
Run the Desktop integration and verified-cache tests with a matching isolated
image and Release bridge. For rollback stop the upgraded reader and proxy,
restore the matched previous binaries and keep the UID ledger. Older builds
ignore the additive retry table. Never delete the ledger to clear a retry.

## Synthetic regression checks

Run these from the server checkout on macOS with the Go and .NET tools
installed. The Python fixtures generate temporary profiles and private TLS
sockets. The optional ten-minute test drives an in-memory Go connection
with ten simulated 60-second FETCH operations.

```sh
dotnet build bridge
go test -race ./...
go vet ./...
python3 test_reader_health.py
python3 test_retries.py
python3 test_fast_processing.py
OLK15_HEALTH_SOAK=1 go test -timeout 13m -count=1 -run '^TestFetchHealth$' -v
```
