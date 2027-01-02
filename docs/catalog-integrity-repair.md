# Catalog integrity: first priority repair

## December 12, 2026 status

[PR #18](https://github.com/KDotIV/Sengoku-Backend/pull/18) merged on December 7.
Both QA hosts initially reported `bee458a`. The hosted [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47916460952)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47916461042)
jobs for that commit failed during private integration before deployment. The failing
location case reused one child ID across two parents. Skipping that duplicate allowed
both parents to be written. The test helper's old error about addresses was misleading.

Read-only QA inspection found PostgreSQL 16.15 with a variant of migration 005. The
online-only address exemption is present. Compared with the private artifact
`1.0.0-qa.20261207.2`, QA has an additional online writer and lacks the address-value
check and the common writer's repeated-parent guard. The reviewed cleanup fingerprint
no longer matches. The 6,516 strict placeholders and 3,157 associated candidate rows
remain. Reconcile the differences, recheck dependencies and rehearse against the current
schema before cleanup. No data was deleted during this review.

[PR #19](https://github.com/KDotIV/Sengoku-Backend/pull/19) deployed as `5414e39` and uses the common 005 writer
available in both environments. A proven online-only refresh with no venue sets the
parent's address reference to null. The previous address row remains intact. The
QA-only writer had left the previous link in place. No new migration is required for
the common path. The original evidence and remaining priorities are in
[the catalog audit](catalog-integrity-audit.md) and [Service Bus audit](service-bus-ingestion-audit.md).

## TNS online intake and Junes handoff

On December 12, the [TNS weekly schedule](https://tns.gg/events/) and Start.gg's
published tournaments identified eight upcoming editions. Short links rotate.
Use the dated parent ID and game ID to verify the current edition. The UMvC3
short link still pointed to the December 4 qualifier. The targeted intake covered
only upcoming tournaments, including the December 19 special.

| Eastern date and time | Tournament | Start.gg parent | Game | Main and redemption brackets |
| --- | --- | ---: | ---: | --- |
| Dec 12, 8 PM | Marvel Tōkon #16 | 982116 | 107706 | 1771131, 1771132 |
| Dec 13, 7 PM | Avatar Legends #8 | 981818 | 114292 | 1770507, 1770508 |
| Dec 14, 8 PM | Guilty Gear Strive #235 | 982595 | 33945 | 1772102, 1772103 |
| Dec 15, 8 PM | BlazBlue Central Fiction #14 | 982596 | 37 | 1772104, 1772105 |
| Dec 15, 8 PM | Tekken 8 #146 | 982597 | 49783 | 1772106, 1772107 |
| Dec 16, 8 PM | Street Fighter 6 #177 | 982908 | 43868 | 1772769, 1772770 |
| Dec 17, 8 PM | 2XKO #59 | 983344 | 64423 | 1773624, 1773625 |
| Dec 19, 8 PM | Marvel Tōkon, The Age of Doom | 982728 | 107706 | 1772378, 1772379 |

All eight parents were absent in QA before targeted Admin intake. Read-back confirmed
the parent, online-only flags, null address, UTC start/end, both child identities,
child starts, nonempty slugs and linked games in Backend.

At 17:37:37 UTC the Junes QA catalog showed all six eligible editions across five
enabled channels, including both Tōkon dates. Each appeared once with the correct
start and confirmed monitoring end. BlazBlue (37) and 2XKO (64423) have no enabled
Junes channels. Their brackets are in Backend. Junes owns channel configuration.
Catalog sync runs independently of broadcast polling, which remained disabled.
These checks establish catalog visibility only.

To repeat the check, page through `GET /api/tv/channels/{gameId}/editions` with a
bounded UTC window. Compare `startggTournamentId`, `startsAt`, `monitoringEndsAt`
and `hasConfirmedEnd` with the Start.gg parent for each edition.

The scheduler at `5414e39` searched 20 games. The `e2036ba` deployment added four
verified game IDs (37, 64423, 107706 and 114292) to the online search. Two complete
15-page read-only scans found all eight upcoming parents and 16 brackets. The
search remains independent of state and organizer. QA's `public.games` still lacks
64423, 107706 and 114292. Junes reads positive game IDs directly from
`tournament_links` and `event_feed_editions`. Backend features that join the game
lookup may need separate catalog additions. The local scheduler regression includes
all eight weekly games, including UMvC3 (18), plus a second Tōkon edition. It checks
that each edition retains both its main and redemption brackets.

The 2XKO request returned HTTP 500 after the parent and child transactions committed.
Provider telemetry showed an HTTP 503 while publishing player work during deployment.
The catalog was verified independently. At 12:31:07 PM Eastern on December 12 the first publish
overlapped the Dispatcher instance change. The previous five tournaments each had
two successful sends and two completed player operations. No correlated Dispatcher
publication or player operation was found for 2XKO in the incident review.
Following migration 006 and the `e2036ba` QA deployment, scheduled intake recorded
completed receipts for all 16 TNS brackets. The 2XKO brackets 1773625 and 1773624
completed at 1:35:54 PM and 1:35:59 PM Eastern, respectively, with one publication
each. Application Insights confirmed 16 successful player operations with zero failed
stages. No manual replay was needed. Use the [reconciliation procedure](service-bus-ingestion-audit.md#rollout-and-reconciliation)
only for unresolved work.
The [QA handoff guide](qa-session-handoff.md) describes session and CSRF handling.

The Provider Application Insights query below joins all operation parts. Stages 8
and 11 committed before the HTTP 503 at stage 13 and the failed publish at stage 14.

```kusto
customEvents
| where timestamp between (datetime(2026-12-12T17:30:45Z)..datetime(2026-12-12T17:31:20Z))
| where name == 'Sengoku.Operation'
| where tostring(customDimensions.OperationId) in (
    customEvents
    | where timestamp between (datetime(2026-12-12T17:30:45Z)..datetime(2026-12-12T17:31:20Z))
    | where name == 'Sengoku.Operation'
    | where tostring(customDimensions.Title) == 'Event.LinkTournamentByEventIdCommand'
    | where tostring(customDimensions.Status) == 'Failed'
    | distinct Op=tostring(customDimensions.OperationId))
| mv-expand Stage=parse_json(tostring(customDimensions.Stages))
| project Step=tolong(Stage.Sequence), Operation=tostring(Stage.Title), Status=tostring(Stage.Status),
    ErrorType=tostring(Stage.Data.ErrorType), HttpStatus=tostring(Stage.Data.HttpStatusCode),
    Dependency=tostring(Stage.Data.Dependency), Items=toint(Stage.Data.ItemCount),
    Bracket=toint(Stage.Data.TournamentLink)
| where Operation == 'Database.Committed' or Status == 'Failed'
| order by Step asc
```

## Junes scheduled discovery

The local Backend change extends the last verified QA scheduler at `8f20f83`.
The [scheduler](../SengokuDispatcher.Library/Services/Scheduling/ScheduledIntakeService.cs)
reads the UTC clock once per run. The lower bound stays at midnight two UTC
dates earlier. The upper bound is the run time plus 14 days, matching the
[Junes catalog horizon](https://github.com/KDotIV/Sengoku-Junes/blob/c86ec2a324acf78e73212d2501bc86e302e1b267/src/Junes.Application/TournamentCatalog.cs#L13-L22).
A December 12 run at 13:00 UTC searches from December 10 at 00:00 UTC to
December 26 at 13:00 UTC. An event can end after the cutoff. Its recorded end
and bracket starts stay intact.

One online command and all 50 state commands share those timestamps. Adding
Fatal Fury: City of the Wolves (`73221`) to the [online game list](../SengokuDispatcher.Library/Services/Scheduling/EventRequestConstants.cs)
brings it to 25 games, including all eight [Junes pilot channels](https://github.com/KDotIV/Sengoku-Junes/blob/c86ec2a324acf78e73212d2501bc86e302e1b267/docs/pilot-channels.md).
State searches remain independent of the game list. Local and hybrid events still
require a venue or street address. This change does not populate `public.games`,
change manual intake dates, activate polling or guarantee a linked stream.

The [scheduler regression](../tests/EventFeeds.Tests/DispatcherChecks.cs) crosses
midnight on New Year's Eve. The [catalog integration](../tests/LocalEnvironment/CatalogIntakeChecks.cs)
replays both command types through the worker with synthetic Start.gg results near
the cutoff. It checks online and local Fatal Fury parent IDs, game IDs, dates,
venues and player work in PostgreSQL.

After a coordinated deployment, use the next scheduled run to check queue failures,
rate limits and the edition read-back described in the [TNS handoff](#tns-online-intake-and-junes-handoff).
The schedule still runs at startup and at 01:00 and 13:00 UTC. The horizon advances
on each run. Allow for queue processing and Junes catalog sync before comparing results.
Avoid replaying the eight previously verified TNS imports.

## Japan and South Korea venue discovery

The feature branch adds two opt-in searches to the same Dispatcher schedule.
Both are off by default. Each enabled country adds one event-queue delivery
(topic `107`) per run. One paginated query per country covers all eight games.
The [Start.gg filter](https://smashgg-schema.netlify.app/reference/tournamentpagefilter.doc)
uses `countryCode`, `videogameIds`, `afterDate` and `beforeDate`. The
[multi-game query](https://developer.start.gg/docs/examples/queries/tournaments-by-videogame/)
selects parents. The response includes every child, including games outside
the search list. No language, city or subdivision filter applies.

| Dispatcher setting | Venue country |
| --- | --- |
| `Dispatcher__CountryDiscovery__JP` | Japan |
| `Dispatcher__CountryDiscovery__KR` | South Korea |

The [game IDs](../SengokuDispatcher.Library/Services/Scheduling/EventRequestConstants.cs)
in TV channel order are Avatar Legends `114292`, Fatal Fury `73221`, Granblue Rising
`48548`, Guilty Gear Strive `33945`, Marvel Tōkon `107706`, Street Fighter 6
`43868`, Tekken 8 `49783` and UMvC3 `18`. The worker owns this list. It checks
country, page totals and parent identities before filtering out proven online-only
parents. Topic `105` still covers those worldwide across 25 games. Each retained
parent needs a matching game, complete children and an actual venue address.
The 50 US state searches on topic `103` still require both country and state.

The [catalog path](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs)
validates the download before writing. It preserves native text and UTC instants
and bypasses the US city lookup for JP/KR. The [writer](../SengokuProvider.Library/Services/Events/EventIntakeService.cs)
clears stale geography on a move and rolls back the parent batch when a resolved
address conflicts with current or pre-update country evidence for JP/KR. The
address table alone cannot prove a country for an orphaned address. Parent
batches still commit separately from child and player-outbox writes. Check both
before declaring an intake complete.

[Junes](https://github.com/KDotIV/Sengoku-Junes/blob/0634b1de60f74a6ca8fbe746a8dde97d70c7c5f2/docs/watch-guide-week.md#japan-and-south-korea)
owns online competition review in `WeeklySchedule:OnlineRegions`. Accept
explicitly reviewed scope for the exact parent, bracket and game or a reviewed
numbered series for that game. Keep unknowns unresolved. Language, venue,
account location and a broad International classification alone cannot establish
JP or KR online eligibility. The existing [v1 projection](junes-bracket-catalog.md)
stays unchanged. Junes checks the bracket format independently and uses its
[source review audit](https://github.com/KDotIV/Sengoku-Junes/blob/0634b1de60f74a6ca8fbe746a8dde97d70c7c5f2/docs/continuous-programming.md#source-review-audit)
for unresolved scope. No new migration, reader grant or broadcast activation is
needed for this discovery change.

### Shared province lookup

`GET /api/events/QueryRelatedRegionsById?regionId=JP` accepts the lookup
aliases `JP`, `KR`, `OCE` and `JP/KR/OCE` or the exact ID of a grouped row.
It returns the distinct existing IDs whose `public.regions.province` is one
of those labels. A group with no rows uses the existing no-results response.
An ordinary ZIP prefix cannot expand into the group. These labels supply no
city, postal code or distance origin and add no locality rows. A venue in
Japan or Korea keeps its source country and subdivision even if its city
shares a name with a US region.

The planned lookup roster uses namespaced IDs for Japanese prefectures,
South Korean divisions and selected Australian and New Zealand regional
capitals under the shared province. Deploy the lookup guards before adding
these rows. The older global city resolver assumes non-null coordinates.
Use both coordinates null for lookup-only entries. Keep them out of league
distance origins and leave event region assignments alone. See the
[Junes operator handoff and roster](https://github.com/KDotIV/Sengoku-Junes/blob/ac792d749843241bb04072cbf4a28c1d2218dbf8/docs/region-lookup-jp-kr-oce.md).
The SQL stays private.

The January 2, 2027 local rehearsal against the sanitized [PR #50](https://github.com/KDotIV/Sengoku-Backend/pull/50)
snapshot found 89 new IDs and three existing names shared with the roster.
The install left all three original city rows intact. A second pass added
zero rows. Rollback rejected an incorrect transaction receipt and restored
the original 656 rows with the matching receipt. Check the current target
again before applying. Keep the committed insert receipt for rollback.

The Australian and New Zealand entries only supply lookup labels. There
are no additional Start.gg venue searches. Junes reviews explicit online
scopes, including joint scopes, independently.
Keep venue, organizer and broadcaster origins separate. See also
[private organizer leads](private-tournament-leads.md).

### Deployment checks

After a coordinated release, enable each country separately on a scheduler with
Service Bus and scheduling already active. Check `Catalog.CountryDispatch`,
`Catalog.PageRejected` and `Catalog.CountrySaved` by country, page failures,
queue age and Start.gg throttling. Compare parent IDs, brackets, UTC bounds,
editions and pending player jobs with the first complete real scan. Keep the
same worker concurrency. To pause, disable the affected setting. Work that
arrives after disablement is dead-lettered as `CountryDiscoveryDisabled` for
review. Already running jobs may finish. Coordinate rollback before deploying
older workers that cannot read topic `107`.

## Scope and accepted rules

This first priority stops new incomplete child reservations and blank/synthetic addresses.
Parent Start.gg tournament IDs and child game-event IDs are separate identity domains.
The writer no longer inserts an ID-only `tournament_links` row while saving its parent.
A child requires positive identity, parent and game IDs, a slug, an update time and a
nonnegative entrant count. Child start time remains nullable when unknown.

The owner requires a venue/street address for any in-person play. Only a capture with
`isOnline: true` **and** `hasOfflineEvents: false` can have no address. Hybrid and unknown
attendance require the source venue/street field. City/state alone is insufficient.
Blank venue fields and the markers `online`, `default`, `unknown`, `n/a`, `null`, `none`
and `tbd` count as absent. Online-only intake discards these fields and their coordinates.
Local, hybrid and unknown attendance fail validation without a real venue.
Coordinates on a real venue are optional and must be finite and within geographic bounds.
This validates the source venue field; it is not postal-address verification or geocoding.

The documented Start.gg Query, Tournament and Event types were reviewed before changing
queries. Live introspection at `2026-12-07T04:55:14Z` confirmed nullable `isOnline`,
`hasOfflineEvents`, `hasOnlineEvents`, `venueAddress`, `startAt` and `endAt` fields.
`isOnline` alone does not establish online-only attendance. References:
[Query](https://smashgg-schema.netlify.app/reference/query.doc.html),
[Tournament](https://smashgg-schema.netlify.app/reference/tournament.doc),
[Event](https://smashgg-schema.netlify.app/reference/event.doc).

## Persistence and compatibility

The scheduled job sends one online command (topic 105) for the configured game IDs
and date range, independent of the state commands (topic 103). Start.gg's
[`TournamentQuery`](https://smashgg-schema.netlify.app/reference/tournamentquery.doc.html)
accepts a page and page size. The online filter selects `hasOnlineEvents`, which can
also match hybrids. Only online-only parents and their children enter the online
batch. Location and individual imports can still accept hybrids with a venue.
In a December 12 read-only two-page sample, 19 of 20 online tournaments had no venue.

Review `QueryTournamentPages` and `PersistCatalog` in
[EventOperations.cs](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs).
Both scans reject missing or inconsistent pages before writing. A parent can have
many distinct children. Duplicate parents or duplicate child identities reject the
capture. A later child batch cannot move a stored child to a different parent.
The [worker integration checks](../tests/LocalEnvironment/CatalogIntakeChecks.cs)
exercise the scheduler's actual JSON and the original location failure case.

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

### State searches and repeated venues

On December 12, two startup runs on `e2036ba` completed both online searches and
74 of 100 state searches. Of 26 dead-lettered messages, 21 involved coordinates
that disagreed for the same normalized street address, three hit HTTP 429 and
two Connecticut downloads lacked child-event lists. These counts are messages.
Each failed batch can affect multiple tournaments.

At 2:07 PM Eastern, before this local fix was deployed, the event dead-letter
count had increased from the pre-deployment 220 to 306. A bounded metadata peek
accounted for all 86 additions since deployment, including the original 26.
There were 74 repeated-venue conflicts, five rate-limit failures and seven
missing child lists. The seven incomplete operations all involved Connecticut.
Both active queues were empty. All 1,486 player jobs had completed receipts.
No message was replayed by this verification.

The follow-up in `EventOperations` validates every venue and coordinate before
grouping by trimmed, case-insensitive address with whitespace collapsed. If distinct
non-null values disagree on either axis, it omits both incoming coordinates for
that venue across all pages before splitting the write into batches. Migration 005
preserves stored values and leaves new coordinates null. The operation records the
number of affected venues under `Catalog.CoordinatesOmitted`. Out-of-range values,
missing offline addresses and invalid child identities still fail validation.

The two paginated searches make at most three attempts per page. Missing data,
page metadata or required child lists, transient transport failures and HTTP
408, 429, 500, 502, 503 and 504 can retry. An HTTP retry hint over one minute
ends the attempt loop without an early retry. Without a usable hint, 429 waits
five then ten seconds. Other transient failures wait half a second then one second.
Explicit GraphQL errors, inconsistent pagination, validation and authorization
failures propagate immediately. Cancellation during the download leaves settlement
to the broker. No earlier page is committed while a later page is missing.
Repeatedly absent child lists still fail the whole capture. Recheck current
coverage and superseding scans before considering targeted recovery. Do not
assume each dead letter needs a separate replay.

The PR's location-capture finding was reproduced against `af21ce9`: a later page with
GraphQL data plus errors was swallowed and the worker completed the original message.
Location queries now propagate the original exception through `IntakeTournamentData`;
missing data/page metadata and exhausted HTTP 429 retries also fail the whole capture
before persistence. Retries stop after three attempts at the affected page and never
advance past it. The existing worker dead-letter path retains the original message for
operator recovery; automatic replay and broader settlement policy are separate work.
Valid empty captures still succeed. No earlier page is persisted on a download failure.

The follow-up keeps the existing Admin and CSRF requirements and response shapes.
`POST /api/events/IntakeOnlineEvents` returns parent and child counts. The location
route returns address, parent and child counts. Failed location
captures now reach the existing safe HTTP 500 response instead of HTTP 200 with zero counts.
The library's `EventData.AddressID` is nullable. `EventNode` permits absent end time,
registration deadline and registration status. Consumers compiling directly against
these public CLR types should review nullable usage and rebuild before upgrading
package pins. Both Backend hosts must use matching libraries.
Legacy geographic queries that join an address do not become online discovery routes.
Junes' edition/game catalog does not require an address; this change does not replace its
catalog API or populate missing parent/game associations automatically.

### Connecticut and overlapping state codes

On December 13 the scheduled location query for `CT` returned 11 tournaments
across two pages for December 11 00:00 through December 27 15:50:44 UTC.
Seven were in the US and four in Spain. Spanish parent `981013` returned
`events: null` on page 1 and in a separate direct lookup. Retrying the page
did not repair the missing list. Its December 19 14:30 UTC start falls within
all 18 recorded missing-child windows and all five delivery-limit windows.
The old telemetry cannot establish the offending parent for each delivery.
The five earlier coordinate-conflict windows ended before that tournament.

The [Start.gg tournament filter](https://smashgg-schema.netlify.app/reference/tournamentpagefilter.doc)
accepts both `addrState` and `countryCode`, confirmed by live introspection.
[EventOperations](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs)
now requests `US` before pagination for all 50 scheduled states and matching
manual location and game searches. Matching ignores surrounding whitespace and
case. An unexpected or missing country or state in those results fails the
page. Other region codes retain their previous scope. Online discovery and
direct ID imports remain worldwide. No stored records are removed.

The filtered live query returned exactly the same seven US parent IDs and 19
child IDs in one page. A game-filtered search returned five US/CT matches.
The Québec control retained the same total and first-page IDs with a null
country variable. A redacted replay through the scheduled worker in disposable
PostgreSQL 16.15 verified all seven parents, 19 parent/bracket/game mappings,
19 pending player jobs, no inline sends and one completion. Names, slugs,
venues and coordinates were replaced or omitted for the local replay.
The [permanent tests](../tests/LocalEnvironment/CatalogIntakeChecks.cs)
also cover empty arrays, incomplete US data, settlement and last-good retention.
See the [QA acceptance query](service-bus-ingestion-audit.md#connecticut-qa-verification)
before considering any historical recovery. This fix needs no new migration.

## Original December 7 migration plan and preflight

These preflight results predate the December 12 inspection. Do not replay this plan
against the changed QA schema.

Required asset: `database/migrations/005_CatalogIntegrity.sql`, distributed privately;
do not commit SQL definitions, database dumps or operator backups. It adds attendance
evidence, permits a null online-only address, installs new-write guards and the catalog
functions/index. The `NOT VALID` guards preserve preexisting rows for review while
rejecting new malformed writes. They do not certify historical completeness.

The three `SECURITY INVOKER` functions have a fixed search path and no PUBLIC execution:
`event_catalog_intake(jsonb)`, `event_catalog_resolve_addresses(jsonb)` and
`event_catalog_resolve_address(text,double precision,double precision)`. Verify runtime
EXECUTE and table/sequence privileges; grant only missing required rights to the reviewed
role. The live preflight confirmed that QA's runtime role owns the catalog tables/sequences, so executing
the migration as that same role needs no broader privilege grant.
Application and database changes must be coordinated: old writers can fail the new guards,
and new writers require the functions. Do not deploy either side alone and leave intake on.

1. For current releases, use the [private package with 005 and 006](local-database-artifacts.md#player-intake-outbox-release-prerequisites).
   The original 005 rehearsal used `1.0.0-qa.20261207.2`, containing 005, reviewed policies and
   the two private producer/export scripts. Publication and a fresh download were verified
   at `2026-12-07T05:33:24Z`; the manifest SHA-256 is
   `a503790e828b99b6714d491e1775e8ab001bc3f0f9946c7ca138525500eed367`.
   Its 17 SQL assets passed fresh hydration and match the locally tested private files;
   executable tools are hash-checked separately and cannot silently override local edits.
   The snapshot is byte-identical to the prior package, with original source `4002d57`
   retained. New `qa-schema-20261207-catalog-v2` evidence records a fresh independent restore
   and read-only privacy validation; original attestation remains in the provenance.
2. Review the tested branch through the current PR workflow, but do not merge before
   database preparation: merging automatically starts QA deployment. Capture the exact
   revision, prior runtime settings and database preflight. Quiesce the old Dispatcher
   through a reviewed Windows ANCM maintenance marker while retaining Provider artwork
   and SCM availability. Do not disable Service Bus settings: deployment preflight and
   readiness require those settings to remain enabled.
3. Apply 005 and reviewed runtime privileges while the old writer is stopped, then merge
   and deploy matching Provider/Dispatcher hosts. Verify the new deployed package before
   removing only the operator-owned maintenance marker. Verify both hosts' readiness and
   role-restricted persistence. Retain persistent Data Protection identity/keys.
4. Run the reviewed cleanup with immutable preimages and dependency rechecks. Restore only
   the previously enabled writer settings after acceptance. Keep Junes polling disabled
   and callback concurrency unchanged. Record actual deployment and deletion evidence here.

Read-only QA hosting inspection confirmed Windows/.NET 10, writable non-package hosting,
Always On, no local cache/auto-swap, authenticated regional SCM, ANCM in-process hosting,
no existing maintenance marker and the required runtime flags. At the time of the
December 7 preflight, maintenance, migration, merge, deployment and cleanup were pending. The
operator must recheck these facts immediately before cutover and verify actual shutdown;
a configuration read is not evidence that a writer has stopped.
Read-only database preflight at `2026-12-07T05:50:47Z` confirmed PostgreSQL 16.15 and the
expected owner/runtime privileges. At that point migration 005 was absent, with zero catalog functions/checks,
no offline-evidence column, and address IDs still nonnullable. The prepared atomic source
passed a disposable PostgreSQL 16 rollback rehearsal plus five negative cases: altered
CHECK, index, function body, trigger state and PUBLIC EXECUTE. Each failed without retaining
schema changes. These rehearsals did not apply the migration to QA.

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

The private cleanup operator was frozen after a disposable PostgreSQL rehearsal of
backup, bounded deletion and restoration of 1,000,007 synthetic addresses, ten parents,
ten children and one feed candidate (919.73 seconds). The final schema/control safeguards
then passed focused Preview/Execute/Restore and tampering tests. Immutable control and SQL
hashes, exact preimages, both-host revision gates and dependency checks protect each batch.
The operator checks the full reviewed schema before Preview and each deletion/restoration
batch, including helper/secondary-trigger definitions; unexpected metadata fails closed.

Read-only comparison of all 1,368 QA definitions explained the logical-restore fingerprint
difference entirely through dropped-column ordinal gaps and historical index-column names.
Recreating that physical layout in isolated PostgreSQL reproduced the exact QA fingerprint;
applying the unchanged 005 migration locally established the expected post-migration
fingerprint. A bounded QA metadata query confirmed the new column's ordinal. This did not
modify QA or broaden snapshot-policy allowlists. Frozen scripts, hashes and evidence remain
private under `.local-e2e/catalog-integrity/cleanup/frozen-evidence.json`; this is preparation,
not evidence of live cleanup. Recheck host state and schema immediately before cutover.

## Verification and remaining work

`pwsh ./tests/Run-LocalTests.ps1 -DatabaseRuntime Docker -Configuration Release` passed:
six regression harnesses, 48 release automation checks, 87 catalog assertions and the
isolated PostgreSQL/HTTPS/Provider-to-Dispatcher/broker/Discord integration workflow.
The P2 follow-up full run had zero build errors and two existing nullable warnings outside
the changed intake files; the final incremental build after namespace cleanup had zero
warnings/errors. The database release suite passed 119 checks and SQL bootstrap passed 78, with
mocked cloud/database boundaries. Synthetic package tests cover private-tool allowlisting,
hash validation, clean-checkout hydration and override rejection; the real Docker producer
also preserved the private tools through sanitization, restore and export.
`git diff --check` passed. Private migration application/reapplication and guards
were checked locally on PostgreSQL 16 and 18. These results do not establish deployed
compatibility or cleanup success for this repair.

Code commit `af21ce9` subsequently passed [hosted CI](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47757463429)
and [CodeQL](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47757460010).
Public regression/security, synthetic session, artifact, Docker and clean-package-consumer
checks passed. Private database integration was intentionally skipped on the PR. All three
CodeQL languages completed; the aggregate reported no new alerts in this PR's changed code,
not a claim that the repository has no preexisting alerts. QA rollout remains separate.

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

The location-worker regression adds 23 assertions through the real callback, parser,
factory and workflow with disposable PostgreSQL and synthetic HTTP/settlement transports.
It covers a valid first page followed by data-plus-errors, absent data or absent page
metadata; exhausted later-page HTTP 429 retries; complete two-page captures; and a valid
empty scan. Failures retain their original exception, dead-letter the original message
once, never complete it, and leave addresses/parents/children and downstream sends unchanged.
These checks do not establish live AMQP lock behavior or deployed QA acceptance.

Migration 006 couples child persistence with durable player work. See the
[publication and receipt contract](service-bus-ingestion-audit.md#what-the-receipt-proves).
Further work includes atomic parent/child persistence, child-only missing-parent
repair, stale-capture handling, broader retry and settlement rules, and
referenced-address reconciliation.
