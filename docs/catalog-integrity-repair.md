# Catalog integrity: first priority repair

Status: implemented and verified locally on `codex/admin-history-catalog-audit`.
Private artifact `1.0.0-qa.20261207.2` is published and verified; QA rollout/cleanup preparation
is in progress. No QA
migration, deployment, deletion, repair intake or polling change has been performed for
this repair. The original evidence and remaining priorities are in
[the catalog audit](catalog-integrity-audit.md) and [Service Bus audit](service-bus-ingestion-audit.md).

## Scope and accepted rules

This first priority stops new incomplete child reservations and blank/synthetic addresses.
Parent Start.gg tournament IDs and child game-event IDs are separate identity domains.
The writer no longer inserts an ID-only `tournament_links` row while saving its parent.
A child requires positive identity, parent and game IDs, a slug, an update time and a
nonnegative entrant count. Child start time remains nullable when unknown.

The owner requires a venue/street address for any in-person play. Only a capture with
`isOnline: true` **and** `hasOfflineEvents: false` can have no address. Hybrid and unknown
attendance require the source venue/street field. City/state alone is insufficient.
Blank venue fields are treated as absent for proven online-only play and rejected otherwise.
Explicit sentinels `online`, `default`, `unknown`, `n/a`, `null`, `none`, `tbd` are always rejected;
coordinates are optional but, when supplied, must be finite and within geographic bounds.
This validates the source venue field; it is not postal-address verification or geocoding.

The documented Start.gg Query, Tournament and Event types were reviewed before changing
queries. Live introspection at `2026-12-07T04:55:14Z` confirmed nullable `isOnline`,
`hasOfflineEvents`, `hasOnlineEvents`, `venueAddress`, `startAt` and `endAt` fields.
`isOnline` alone does not establish online-only attendance. References:
[Query](https://smashgg-schema.netlify.app/reference/query.doc.html),
[Tournament](https://smashgg-schema.netlify.app/reference/tournament.doc),
[Event](https://smashgg-schema.netlify.app/reference/event.doc).

## Persistence and compatibility

The complete capture is validated before any writes. Parent/address batches of at most
1,000 use one transaction through private `public.event_catalog_intake(jsonb)`.
Address keys normalize case and whitespace; ordered database advisory locks coordinate
independent service instances. Existing coordinates are retained and missing coordinates
can be filled. Historical duplicate venues are not merged by this change. The database
resolver replaces process-local address caches and race-prone existence checks.

Unknown description, region, end time and optional location metadata preserve known values.
An unresolved city does not replace a known region with an invented ID. Partial GraphQL
responses containing errors fail before persistence. Validation/cancellation errors retain
their classification. Existing deliberate validation errors are not retried as outages.

HTTP routes, verbs, authorization and response models are unchanged. The library's intake
`EventData.AddressID` is now nullable and `IEventIntakeService` has an additional catalog
method: consumers compiling directly against these public CLR types must rebuild/review
their usage before upgrading package pins. Both Backend hosts must use matching libraries.
Legacy geographic queries that join an address do not become online discovery routes.
Junes' edition/game catalog does not require an address; this change does not replace its
catalog API or populate missing parent/game associations automatically.

## Private migration and deployment order

Required asset: `database/migrations/005_CatalogIntegrity.sql`, distributed privately;
do not commit SQL definitions, database dumps or operator backups. It adds attendance
evidence, permits a null online-only address, installs new-write guards and the catalog
functions/index. The `NOT VALID` guards preserve preexisting rows for review while
rejecting new malformed writes. They do not certify historical completeness.

The three `SECURITY INVOKER` functions have a fixed search path and no PUBLIC execution:
`event_catalog_intake(jsonb)`, `event_catalog_resolve_addresses(jsonb)` and
`event_catalog_resolve_address(text,double precision,double precision)`. Explicitly grant
EXECUTE to the reviewed runtime role and verify its existing table/sequence privileges.
Application and database changes must be coordinated: old writers can fail the new guards,
and new writers require the functions. Do not deploy either side alone and leave intake on.

1. Use pinned private package `1.0.0-qa.20261207.2`, containing 005, reviewed policies and
   the two private producer/export scripts. Publication and a fresh download were verified
   at `2026-12-07T05:33:24Z`; the manifest SHA-256 is
   `a503790e828b99b6714d491e1775e8ab001bc3f0f9946c7ca138525500eed367`.
   Its 17 SQL assets passed fresh hydration and match the locally tested private files;
   executable tools are hash-checked separately and cannot silently override local edits.
   The snapshot is byte-identical to the prior package, with original source `4002d57`
   retained. New `qa-schema-20261207-catalog-v2` evidence records a fresh independent restore
   and read-only privacy validation; original attestation remains in the provenance.
2. Review/merge the tested branch through the current PR workflow. Capture the exact
   revision, prior runtime settings and database preflight; briefly quiesce catalog writers.
3. Apply 005 and reviewed runtime privileges, deploy matching Provider/Dispatcher hosts, verify readiness
   and role-restricted persistence. Retain persistent Data Protection identity/keys.
4. Run the reviewed cleanup with immutable preimages and dependency rechecks. Restore only
   the previously enabled writer settings after acceptance. Keep Junes polling disabled
   and callback concurrency unchanged. Record actual deployment and deletion evidence here.

## Cleanup policy and measured candidates

Read-only inventory captured at `2026-12-07T05:07:49Z` used repeatable read, bounded
statement/lock timeouts and aggregate-only output. These are candidate counts, not deletions:

| Population | Measured result |
| --- | --- |
| Strict ID-only children whose ID matches a parent | 6,500 |
| Children retained before the feed-candidate exception | 3,163 |
| Children referenced by feed-candidate work | 3,157 |
| Strict blank/`online` addresses with null/zero coordinates | 1,021,135 |
| Address candidates retained for direct or ambiguous references | 16,472 |
| Address candidates unreferenced within reviewed queries | 1,004,663 |
| Existing events referring to these address candidates | 33,003 |

The owner approved removing invalid `event_feed_tournament_candidates` work together with
its otherwise-unreferenced strict placeholder. This is the only reference exception;
published scoring, notification/seen history, brackets, standings, organizations, media,
outbox work, arrays and ambiguous JSON references retain the row. Counts overlap and must
be recomputed with that exception before execution. Do not subtract them blindly.

Delete only exact captured shapes whose preimages still match, with no newly acquired
references. A populated child is retained even if its numeric ID matches a parent. Address
deletion is limited to blank/known `online` sentinel rows with no meaningful coordinates
and no references. No parent event is a deletion candidate. Referenced incomplete addresses
must be repaired from Start.gg or retained for review; do not delete tournament history.

Before deletion, export immutable row/candidate preimages to a protected local directory,
verify the export can be read back, and record hashes/counts. Use bounded transactions and
recheck dependencies under writer coordination/locks. Keep database triggers enabled and
verify their effects. Operator state must be temporary; do not leave unreviewed database
objects that change the schema fingerprint used by private snapshot policies. Restore must
be tested, including exact guard restoration and any INSERT-trigger/outbox side effects.

The inventory covers incoming FKs, known direct/array/JSON references, trigger definitions
and hashes, Junes shadow media and potential ID-bearing columns. Numeric JSON matches are
conservative retention signals, not proof of a relationship. Root-reviewed FK actions
include feed candidates/notifications/seen and league cascades; those must never silently
remove protected history. Exact inventories and backups remain Git-ignored/private.

## Verification and remaining work

`pwsh ./tests/Run-LocalTests.ps1 -DatabaseRuntime Docker -Configuration Release` passed:
six regression harnesses, 48 release automation checks, 64 catalog assertions and the
isolated PostgreSQL/HTTPS/Provider-to-Dispatcher/broker/Discord integration workflow.
The build had zero errors and three existing nullable warnings outside the changed intake
files. The database release suite passed 119 checks and SQL bootstrap passed 78, with
mocked cloud/database boundaries. Synthetic package tests cover private-tool allowlisting,
hash validation, clean-checkout hydration and override rejection; the real Docker producer
also preserved the private tools through sanitization, restore and export.
`git diff --check` passed. Private migration application/reapplication and guards
were checked locally on PostgreSQL 16 and 18. These results do not establish hosted CI,
CodeQL, deployed compatibility or cleanup success for this repair.

Private policy acceptance also covered the exact post-005 schema, sanitization followed
by an independent restore, all five privacy checks, rejection of an unreviewed schema
change, and a PostgreSQL 16 dump restored on 18. Guards are restored exactly before the
sanitizer commits; no unreviewed schema shape is allowed. The normal post-deployment
publisher still requires both matching host deployments and readiness. This separate
private SQL/policy refresh did not take a new QA capture or certify a deployment.

Catalog coverage includes valid numeric parent/child collisions; repeated/shared venue
reuse across independent instances; eight concurrent writers; explicit online-only null
addresses; hybrid/unknown rejection; sentinel/coordinate validation; mixed-batch rejection
with no writes/messages; partial GraphQL error rejection after one request; nullable
address readers; known-region preservation; and rollback after an injected second-row
database failure. No service-bus concurrency setting was increased to run these tests.

The next priorities remain separate: common parent/child persistence with durable
downstream publication; child-only missing-parent repair; pagination/completeness and
stale-capture handling; bounded retry/settlement rules; expanded online discovery without
US-state assumptions; and referenced-address/catalog reconciliation. No claim of complete
end-to-end ingestion reliability or online tournament coverage is made by this first repair.
