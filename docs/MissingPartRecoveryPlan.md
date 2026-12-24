# OLK15 MissingPart recovery plan

Inventory diagnostics implemented · 25 December 2026

**Goal** — Recover complete messages rejected solely because an attachment size estimate differs from its payload. Keep unresolved mail unavailable for normal FETCH. Never modify Outlook files or rewrite size headers.

## Evidence and scope

The [performance baseline](ReaderPerformancePlan.md) classified 1,325 records by their first observed failure. Of these, 1,303 had a shorter decoded resource, 12 had an unresolved inline reference and 10 lacked a pinned native source. These are historical counts, not a recovery forecast. A later check can still fail.

[RFC 2183 §2.7](https://www.rfc-editor.org/rfc/rfc2183.html#section-2.7) defines an estimate. [MS-OXCMAIL §2.1.3.4.2.2](https://learn.microsoft.com/en-us/openspecs/exchange_server_protocols/ms-oxcmail/db3b690a-9148-41a3-9ceb-f699435b357e) recommends PidTagAttachSize. [Microsoft's MAPI documentation](https://learn.microsoft.com/en-us/office/client-developer/outlook/mapi/pidtagattachsize-canonical-property) includes attachment properties in that value. Metadata overhead is a plausible explanation. Neither sender identity nor a small delta proves it.

## Implementation and review status

[Inventory version 4](../README.md#resource-size-diagnostics) reports first part failures, resource size buckets and later validation failures. The standalone reader also exposes a failure label and verify counts. Kimi contributed the bucket implementation and reviewed the initial diff. Its review identified missing direct tests for strict native recovery. The regression suite now checks both mismatch directions, failure precedence and withheld MIME and digest with inventory disabled.

The current shadow pass stops before wire construction. It neither looks up authoritative evidence nor accepts mismatched bytes. Independent evidence, nested framing verification, private snapshot replay, performance measurements and production rollout remain open. No recovery rate has been measured.

## 1. Measure without changing delivery

- [x] Instrument bridge/Profile/NativeRecovery.cs at InspectNative and HashResource. Keep the existing hash pass. Record the first blocking reason and collect secondary findings in a bounded offline audit. Preserve MissingPart for native mismatches and InvalidData for strict detached and cached checks in ProfileRecovery.cs and CacheRecovery.cs. Mirror diagnostics and fixtures in the standalone Olk15.Reader profile library. Keep existing API calls compatible and preserve IMAP flags, error precedence and retry semantics.
- [ ] Distinguish missing or malformed declarations, equality, declared larger and declared smaller. Separate invalid transfer data, missing CID, expected count deficit, absent source, missing file, ambiguous ownership, stale revision and I/O failure. Record the actual failing check even if a different recovery path later succeeds.
- [ ] Report unique messages by first failure separately from affected parts. Group by coarse media family, encoding, validation result and absolute byte delta (1–64, 65–256, 257–512, 513–1024, 1025–2048, 2049–4096, 4097–8192, 8193–65536, larger). Include matched controls and evidence availability. Export aggregate counts only. Keep paths, identifiers, content and digests out of reports.
- [ ] Replay on synthetic fixtures, then on an authorized read-only snapshot with isolated state. Compare baseline and candidate on the same inputs. With a fixed clock and retry jitter, require identical outcomes, hashes, error precedence, flags, attempts and deadlines in diagnostic mode. Report coverage before building new evidence readers.

## 2. Evaluate a narrow recovery rule in shadow mode

Run the candidate beside the current decision without publishing it. Start with native multipart messages and strictly validated Base64 resources only. Preserve detached, reconstructed and cache-only rules.

1. Pin the source and verify ownership, revision, message identity, protected-content policy, parser limits and multipart framing. Require complete nested delimiters. Reject malformed or duplicate size declarations for this exception.
2. Validate transfer syntax, decode under existing limits and compare actual byte count with the validated Base64 length. Compute SHA-256 over decoded bytes. Retain the current empty-content check. Exact and absent size declarations follow existing rules. A larger declared size creates a candidate. A smaller declaration remains blocked.
3. For each candidate require a unique, independently verified complete reference for that exact logical part. Require a trusted binding to the same account, immutable message version and part identity plus matching decoded length and SHA-256. A digest computed from the suspect bytes, a second parse, a cache derived from the same source, filename, Message-ID or CID alone cannot establish completeness. Reject conflicts and ambiguous matches. If no qualifying evidence exists, keep the failure and report the gap. No automatic mailbox access.
4. Finish all remaining checks, including every other part, attachment count and inline references. Preserve the original MIME slice. Revalidate pinned dependencies before publication. Discard changed attempts. Never combine generations.
5. Keep format checks diagnostic only. A complete PNG, ZIP or PDF and valid Base64 may still represent the wrong bytes. Defer new parsers until measured coverage justifies their cost. No byte or percentage tolerance.

## 3. Investigate smaller cohorts independently

- [ ] In HtmlResources.cs trace existing HTML decoding and single CID percent decoding. Test [RFC 2392](https://www.rfc-editor.org/rfc/rfc2392.html) references within multipart/related and multipart/alternative. Respect the selected root and branch. Reject unresolved or ambiguous references. Never substitute by filename, case folding or cross-message search.
- [ ] For missing native sources distinguish an absent pin from a missing file or failed open. Recheck catalog ownership and unique block identity using existing safe discovery. Retry existing cache reconstruction only under its own validation rules. Detached insertion or partial export requires separate design.

## 4. Tests and rollout

- [ ] Add synthetic cases to test_inventory.py and the standalone ProfileTests.cs. Include exact, absent, malformed, duplicate, over- and understated sizes, a complete payload with MAPI overhead, broken padding, truncation by a full Base64 quartet with intact boundaries, missing nested terminator, two mismatches with only one verified, wrong owner, stale evidence, repeated CIDs and protected mail. Only independently confirmed candidates may newly pass.
- [ ] In test_verified_cache.py and test_retries.py exercise evidence replacement, restart, manual retries, stale selections and rollback. Include evidence identity and rule version in cached decisions. Invalidate affected failures and successes when evidence changes. Preserve deadlines for unrelated records and bounded periodic rechecks for missing dependencies.
- [ ] Require zero changed bytes for prior successes, zero newly accepted negative controls, full reconciliation of decisions and independent confirmation of every new success. Report extra I/O and p95 FETCH latency. If evidence coverage is zero, stop at diagnostics.
- [ ] Enable only after reviewing shadow results. Publish through the existing atomic ledger transition. Preserve UIDVALIDITY and monotonic UIDNEXT, apply existing replacement rules on revision change and never serve different bytes for an existing UID. Roll back by disabling the rule and invalidating dependent decisions without restoring an older ledger. Preserve the public [retry contract](ReaderRetries.md).

## Kimi design review · 25 December 2026

Kimi reviewed the draft plan only and recommended proceeding with diagnostics and shadow evaluation. Production enablement remains open. The following gates address the review findings. They describe future acceptance tests.

1. **Establish feasibility first.** The native branch in bridge/Profile/ProfileRecovery.cs requires one file. There is no second detached file in that input. Inventory available reference sources before adding a ledger dependency. For the pilot, accept only an independently maintained, read-only manifest from an authoritative full export with documented origin, completeness checks and immutable snapshot identity. Require a unique mapping of account, source message version and stable part key across both representations. Reject unknown lineage, a different MIME tree without a proven mapping, conflicting references and copies derived from OLK. No such manifest is assumed to exist. Synthetic manifests test mechanics only.
2. **Close the publication race.** Initially restrict acceptance to frozen inputs. Pin immutable source and evidence generations and perform all file I/O outside the ledger transaction. In the writer transaction compare the expected source revision, active generations and policy epoch, then commit the decision and its dependencies together. Discard on disagreement. Publish the committed view atomically. Live mutable sources remain diagnostic until equivalent guarantees exist. Force generation changes just before commit and crash before and after commit and view publication. Restart must expose one consistent generation without duplicate UIDs.
3. **Limit invalidation.** Add a durable reverse lookup in bridge/Ledger.cs from evidence keys to affected decisions, including negative lookups for missing evidence. Check it in Mailbox.cs before reusing verified descriptors. Include rule and evidence revisions in affected retry fingerprints. Replace, remove and add references in tests. Immediately block stale successes and queue affected records in bounded batches. Preserve unrelated deadlines.
4. **Rehearse rollback.** In one writer transition disable the rule, advance the policy epoch, mark dependent successes unavailable and schedule baseline revalidation. Gate FETCH and cached responses against the active epoch before sending bytes. Fence in-flight old decisions from republishing. Test rollback under concurrent FETCH and restart. Keep prior successes byte-identical and affected UIDs reserved under existing revision rules. Re-enabling requires fresh evidence checks. Never downgrade to a binary that ignores dependent decisions while those decisions remain reusable.
5. **Set performance limits before replay.** Proposed pilot budgets are at most 5% higher p95 FETCH latency and 10% more bytes read per message versus baseline on the same workload. Compare medians of three paired warm runs and report cold runs separately. Measure affected and unaffected cohorts separately. Keep the candidate disabled if either budget fails or the dataset cannot establish coverage.
