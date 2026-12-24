# OLK15 UnsupportedStructure recovery plan

P0 inventory diagnostics implemented · 25 December 2026

**First decision.** Measure which checks reject messages before adding format support. Start with the cache path because it accounts for 72.8% of the historical cases. Keep normal delivery and quarantine unchanged during diagnosis.

## Baseline and counting rules

The saved v3 production inventory covered 65,867 catalog rows. This is a historical snapshot. It cannot establish current retry counts, unique messages, causes or recoverability.

| Cohort | Historical UnsupportedStructure | Denominator |
| --- | ---: | --- |
| Source-linked, including strict reconstruction | 966 | 7,543 rows outside NoSource |
| No-source cache | 2,581 | 58,324 NoSource rows, including rows that never reached reconstruction |
| Combined | 3,547 | 65,867 rows |

Count the two disjoint failure groups once each. Keep missing-file calendar fallback separate because it overlaps source-linked records. A later unsupported check after a size mismatch belongs only to [MissingPart shadow diagnostics](MissingPartRecoveryPlan.md). The saved fixture inventory had only three source-linked cases. Do not extrapolate its distribution to production.

## P0. Identify the first rejection without changing outcomes

- [x] Extend the existing FailureDetail and Rejected mechanism in bridge/Profile and in the matching Olk15.Reader profile checks. Use a distinct internal structure reason at the original return or throw. Route it separately from FailureDetail, which currently increments part counters for every non-null label. Split compound guards in their current order. Preserve Issue, exception handling, MIME output, flags, retry policy and protocol. Keep file-only inspection separate from record outcomes.
- [x] Extend inventory v4 to v5 with three sparse count maps named SourceUnsupported, NoSourceUnsupported and CalendarFallbackUnsupported. Keys combine the path and one fixed reason. Increment once per final UnsupportedStructure outcome. Keep existing part-failure maps unchanged. Track the number of records entering each recovery path before validation, excluding repeated verification reads. In VerifyCache a failed second verification remains Changed. Do not count it twice. Add an equivalent standalone verify breakdown for supported paths.
- [x] Require each map to sum to its corresponding UnsupportedStructure count in NativeOutcomes, NoSourceOutcomes or MissingFileCalendarOutcomes. Fail synthetic tests on unmapped sites. Surface Unclassified for unexpected reasons and block prioritization until investigated. Never export raw subtypes, filenames, headers, IDs, paths, digests or exception text.

| Path and code | Distinguish at the failing check |
| --- | --- |
| NativeRecovery.InspectNative and RecoverNative | Empty multipart, unsupported multipart subtype, nested message, other entity, missing part content, no recognized body |
| ProfileRecovery.Recover, Inspect and ValidateAttachment | Non-leaf detached or embedded part, unsupported body shape or media type, empty body, body encoding, missing attachment disposition, attachment CID, missing filename, missing content, attachment encoding, multipart body with detached parts |
| CacheRecovery.RecoverCachedHtml | Missing HTML, nested or other non-leaf, absent content, protected attachment, unsupported transfer encoding, unnamed attachment, inline without CID, unreferenced inline |
| HtmlResources.Parse, Add and ValidateResources | HTML length limit, markup count limit, empty or overlong CID, control character, CID count limit |

Preserve the first HTML error even if parsing continues. An unresolved valid CID remains MissingPart. Distinguish Base64, quoted-printable and other encodings with a fixed vocabulary when relevant. Native multipart/mixed, alternative and related are already supported. The stricter detached path cannot rebuild all of these. In particular, Inspect already requires a text body or a mixed body beginning with text. A multipart root plus detached files can fail there or at the mixed-ownership check before the later reconstruction guard. Record the observed failure site and a separate bounded body-shape counter for this cohort. Never infer zero demand from a downstream guard alone. No-source inventory filters preview-only and missing bodies before VerifyCache.

**Exit test.** Replay baseline and instrumented builds on identical generated trees, then an authorized frozen snapshot with isolated state. Compare all existing counters except schema version, per-record issue and successful output digest locally. For the same policy and controlled clock compare flags, attempts and deadlines. Run P0 from a separate inventory build. Do not install that binary over the active bridge. RetryLedger.RetryPrefix includes ModuleVersionId, so even a diagnostic rebuild can make unrelated quarantines due. Report build-triggered invalidation separately on a disposable ledger. Keep sensitive comparisons local. Publish only reconciled aggregate distributions and the fraction of cases reaching each path.

### P0 implementation review

Kimi contributed the HTML and CID rejection labels and reviewed the implementation diff. The review identified that balanced totals could hide an unclassified rejection. Inventory v5 now preserves the aggregate report, marks `StructureReasonsComplete` false and exits 2 for an unmapped reason on any of the three paths. The review also prompted fixtures for a header-only cache attachment, nested entities and strict multipart bodies with detached parts.

| Test location | Evidence |
| --- | --- |
| Reader ProfileTests.cs | HTML and CID limits, competing invalid references, attachment metadata and transfer encoding, strict body checks, no output on rejection |
| Server test_inventory.py | Native, strict, cache and calendar routing, fixed labels, privacy sentinels, successful verification counted once, shadow precedence, rejection totals |
| Standalone tools/profile.cs | Generated unnamed attachment returned a single Detached/MissingFilename label with partial-result exit code |

The strict detached reconstruction guard runs only after Inspect accepts a text root or a mixed body beginning with text. A mixed body with embedded attachments and detached parts already fails the earlier ambiguity check. Use DetachedBodyShapes to interpret those earlier outcomes. The missing-file calendar path can reach MissingHtml even though a source-less preview is filtered before verification.

All 132 reader tests and 22 inventory tests passed. Across 48 paired offline reports, all v4 fields except the version matched v5. An isolated fault-injection build suppressed reason mapping and confirmed the incomplete flag and exit code 2 separately for each path.

These checks cover generated profiles only. Private snapshot replay, exhaustive guard coverage, per-record digest comparison and live retry behavior remain unverified. Inventory attempts measure calls to recovery. Pilot eligibility and independently verified gains can only be measured once a candidate rule is defined.

## P1. Test one recovery rule at a time

Rank by observed count, verified coverage and implementation risk. Skip absent reasons. The following order is provisional. Test candidates in an isolated offline runner that cannot publish to IMAP or update live ledgers. Reuse normal validation and relax only the selected check. Record the next blocker and count unique candidate records. Never add overlapping rule totals.

1. **Unnamed explicit cache attachment.** First pilot if frequent. Require explicit attachment disposition, unambiguous ownership and block identity, no CID, strict Base64, valid count, current size rules and an otherwise supported leaf. Preserve the absent name. Never infer a name from a path. Require a second parse to confirm attachment disposition, absent name, decoded length and SHA-256.
2. **Encoded bodies or attachments.** Separate text body quoted-printable from binary attachments. Validate escape syntax, soft breaks and line endings before decoding. Compare byte identity through serialization and reject lossy normalization. Retain all size and resource limits.
3. **Multipart body with detached attachments.** Preserve the entire proven body tree as the first child of mixed. Require a deterministic order, disjoint part identities and exact attachment count. Reject uncertain ownership, conflicting CIDs or uncertain placement.
4. **Nested messages.** Defer until recursive ownership, independent CID scopes, nested boundary checks, combined depth, part and byte budgets and protected-content checks are tested. Do not flatten attached mail.

Keep ambiguous inline resources, absent bodies, malformed references, parser limits and protected content excluded. Do not fetch external resources. Reuse identity, safe path, revision, partial-download and protection checks. No fallback from invalid native mail to cache. Preserve cached reconstruction labels. Verify the envelope, body, MIME tree, part order, disposition, names, CIDs and decoded hashes after serialization and on a second independent read. A stable hash alone cannot establish completeness.

## P2. Regression tests and release decision

- [ ] Add synthetic fixtures in test_inventory.py and Olk15.Reader ProfileTests.cs for every reachable reason, competing failures, unchanged controls, malformed transfer data, ambiguous ownership, protected siblings, nested limits and private sentinel values. Verify rejection with empty MIME and no digest in the ordinary reader. Test shadow-only successes separately.
- [ ] In test_verified_cache.py and test_retries.py exercise stale selections, changed dependencies, restart, quarantine, rollback and simultaneous FETCH. Run the existing [retry contract](ReaderRetries.md) tests against a disposable ledger. Inventory must never change retry state.
- [ ] Require zero accepted negative controls, zero altered prior successful bytes, all candidate results reconciled and every proposed new success independently checked against trusted complete fixtures or references. Report unique gains, remaining causes, bytes read and p95 latency by cohort. If no candidates qualify, keep diagnostics only.
- [ ] Release each verified rule separately, disabled by default. Current builds can invalidate all failures. Before enabling automatic revalidation, persist a rule-specific reason and dependency version, bound legacy reclassification and requeue only affected quarantined records. Preserve unrelated deadlines. Publish atomically using current UID replacement rules. Preserve UIDVALIDITY, monotonic UIDNEXT and stable bytes per UID. Disable the rule and invalidate dependent decisions atomically on rollback. Prevent stale workers from republishing. Never restore an older ledger.


## Kimi review and acceptance criteria

Kimi reviewed the draft design on 25 December 2026. It requested revisions to P0 and P2 and conditionally supported P1. The criteria below incorporate that review. The revised design has not been re-reviewed or deployed.

1. **Counting unit.** Within one frozen capture, key a record locally by profile incarnation, account and unambiguous catalog record ID. Keep duplicate or ambiguous rows in catalog reconciliation only. For each path report eligible records, records actually attempted, final unsupported records and independently verified gains separately. Define pilot yield as distinct verified gains divided by distinct baseline unsupported records actually evaluated for that pilot. Show unevaluated counts and report an empty denominator as unavailable. Compare paired runs on the same capture. The v3 counts are context only.
2. **Guard coverage.** Maintain a test table mapping each rejection site to a reason and a fixture or a documented unreachable precondition. Inject competing failures and unexpected errors. Require exactly one label for each final UnsupportedStructure, no labels for other outcomes and no change to exception propagation. A failed second verification, repeat attempt, calendar fallback or size-shadow observation must never inflate the primary totals.
3. **MIME equivalence.** For each rule specify the permitted before-and-after tree and header changes in its fixture. Preserve child Content-* metadata, ordering, decoded bytes and local CID scope. When wrapping a body, move its content headers to the child exactly once. Allow only the new container headers and deterministic collision-free boundary required by that rule. Test duplicate headers, filename parameters in both disposition and content type, nested boundaries, wrong owners and lossy transformations. Reject ambiguous results without output.
4. **Attribution.** Freeze rule order for a replay. Count a record once under its first independently verified success. Report overlaps separately. Include a multi-defect fixture that fails every single-rule pilot. A combination requires its own test and explicit approval before counting a gain.
5. **Retry and rollback.** Persist the active rule generation and dependency revision with each decision. Use one durable queue entry per affected UID and target generation, insert idempotently and cap reconciliation work per pass. In the writer transaction recheck the active UID, revision and generation before committing. Rollback must advance the generation and invalidate affected decisions in the same transaction. Fence cached FETCH responses before sending bytes. Inject crashes on either side of commit, repeat upgrades and race rollback with a worker. Require at most one scheduled reclassification per affected UID and generation, no stale publication and unchanged unrelated deadlines.
