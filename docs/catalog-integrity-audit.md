# Catalog integrity and online-event audit

Reviewed December 6, 2026 (America/New_York). Backend source findings use the intake
implementation reviewed at `fbdbb62`; the subsequent Admin delivery-history change does
not alter these paths. Junes was reviewed read-only at `997887c5136e909e9b5c5bf86b352147e547793f`.
This assessment precedes intake reliability/concurrency work and the TNS pilot import.

**Conclusion:** Backend has current ingestion defects and historical catalog gaps. Repair
catalog completeness before raising concurrency. Neither empty queues nor successful
message settlement establishes complete parent/game associations. This audit changes no
runtime code, concurrency, QA data, queue configuration, source activation or polling.
The related [Service Bus audit](service-bus-ingestion-audit.md) covers delivery and retries.

The first repair is now implemented locally; see [catalog integrity repair](catalog-integrity-repair.md)
for the changed writer, private migration 005, verification and cleanup gates. The findings
below describe the original audited revision, not a claim that every listed defect remains
in the current writer. Broader discovery and end-to-end publication reliability remain open.

## Read-only QA observations

These are measured populations from read-only, repeatable-read QA queries on PostgreSQL
16.15 at 23:31–23:39 Eastern, not proof that one source defect caused every row. The query
record below supplies the definitions and evidence limits.

| Observation | Interpretation |
| --- | --- |
| 34,561 parent `events` rows; all inspected required identity, time and slug fields present | The parent catalog is not generally empty or missing those fields. Presence alone does not prove accuracy or freshness. |
| 6,500 `tournament_links` rows have null metadata; every ID matches `events.link_id`, with no populated media | This closely matches the current ID-only insertion path. It is not a historical trace proving that path created every row. |
| 78 parents have no child/game association | Parent presence alone is insufficient for a game-filtered Junes catalog result. |
| No nonnull `event_link` references point to a missing parent | No current nonnull-parent orphans were observed. Null links and incomplete rows remain distinct problems. |
| 84,981 child rows have no `start_time`; all 2,061 rows updated in the last 24 hours have a start | Current intake can populate starts. Historical nulls must not be described as proof that today's writer never selects the field. |
| All 92,927 `player_ids` arrays are empty | This is an unmaintained legacy field, not a current Junes catalog requirement. Do not make populating it a pilot prerequisite. |
| 1,007,482 of 1,029,820 address rows are blank; 14,412 blank address rows are referenced by events | This is consistent with the empty-object address insertion defect, not merely optional online location metadata. |
| TNS parent `980392` is absent from all catalog tables examined, including `junes.edition` | Its absence is a catalog-coverage gap, not evidence that the tournament or broadcaster does not exist. |

Of the 92,927 child-table rows, 78,399 were last updated before November 11 and all lack
starts; 6,500 were never updated and all lack starts; 8,028 were updated since November 11,
with 82 lacking starts. These age buckets support a substantial historical backlog, not a
claim that all missing starts are caused by the current writer.

The newest 100 parents and children ordered by `last_updated DESC NULLS LAST` plus descending
ID had no missing parent/game/start coverage. An unordered `LIMIT 100` is not a newest-record
sample. All child `end_time` and `startgg_state` fields were null; ordinary catalog intake does
not maintain them. Bracket bootstrap has a separate state-update path. A Start.gg child end
timestamp must not be invented. Player completeness
requires relational standings/workflow evidence, not the unused `player_ids` array.

The 78 parents without game coverage start between February 28 and December 4, 2026; one
was updated within 24 hours. None caused the measured December 7–9 overlap window to lack a
game association. This does not explain TNS: its parent itself is absent. No placeholder
references were found in `standings`, `bracket_paths`, `tournament_sets`, `tournament_leagues`
or `organization_tournaments`. This is a bounded dependency inventory, not deletion approval;
feed state, caches, media projections, soft references and actual upstream IDs still need review.
Of all address rows, 1,013,375 had no reference from `events`; other possible consumers were
not exhaustively checked.

QA has `tournament_links_event_id_fkey` from nonnull `event_link` to `events(link_id)`.
It is `NOT VALID`: new writes are still enforced, while historical rows were not all
validated when it was added. Do not describe child-only intake as necessarily creating
fresh orphans; it can instead fail when the parent is missing.
See the [PostgreSQL 16 constraint documentation](https://www.postgresql.org/docs/16/sql-altertable.html).

## Proven source gaps

1. **P1: Parent IDs are inserted into the child table as incomplete records.**
   [EventIntakeService](../SengokuProvider.Library/Services/Events/EventIntakeService.cs#L148)
   calls `EnsureLinkIdExists(parent LinkID)` before parent persistence; line 329 inserts
   only `tournament_links(id)`. Parent tournament IDs and child game-event IDs are separate
   identities. The existence check in
   [BracketTournamentBootstrap](../SengokuDispatcher.Library/Services/Players/BracketTournamentBootstrap.cs#L30)
   can suppress repair of an incomplete row. The lookup used by
   [PlayerIntakeService](../SengokuDispatcher.Library/Services/Players/PlayerIntakeService.cs#L219)
   maps nullable metadata with null-intolerant getters, so these skeletons can throw before
   its missing-row repair fallback runs.
   Review the legacy dependency before removing placeholders; do not delete rows by shape alone.

2. **P1: Child-only paths omit parent persistence; normal intake has partial-commit gaps.**
   [EventOperations](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs#L87)
   `IntakeTournamentsByLinkId` and `IntakeEventsByGameId` fetch parent information but only
   persist children. Missing parents can therefore produce FK failures. Parent/location
   intake commits addresses, parents and children separately, then sends player messages.
   A later failure leaves earlier stages committed; child-processing catches can report zero
   after a failure. Use a common validated parent/child workflow and durable downstream work.

3. **P1: Partial responses and stale captures can overwrite known metadata.**
   [Builders](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs#L276)
   substitute empty slug, zero game/entrants and null child start for missing fields.
   [The upsert](../SengokuProvider.Library/Services/Events/EventIntakeService.cs#L51)
   replaces those columns unconditionally. Fetches accept nonnull GraphQL `Data` without
   rejecting accompanying errors. `last_updated` is ingestion time, not an upstream revision.
   QA's `event_feed_intake_event` also replaces parent name, description, times, registration,
   online flag, slug and update time; city/state/country preserve existing values for empty
   inputs. It does **not** update region/address on conflict. Preserve unknowns and last-good
   metadata, validate complete responses, and reject stale captures before persistence.

4. **P1: Discovery can silently truncate or skip pages.**
   [Game discovery](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs#L624)
   supplies `perPage` without traversing pages. State discovery adds nodes without validating
   totals/unique IDs and advances after exhausted retries at line 770. First-page exhaustion
   leaves `totalPages=int.MaxValue`. Require bounded complete downloads and explicit failed,
   incomplete, empty and not-found outcomes. A genuinely empty complete scan is a valid no-op.

5. **P1: Address reuse produces invalid insert candidates.**
   [HandleNewAddress](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs#L414)
   returns an empty `AddressData` for existing/cached/repeated venues. Its caller always adds
   that object to the insert batch and replaces the node's original venue with its address.
   Missing venue becomes an invented `online` address at zero coordinates. Reuse existing IDs,
   insert only new addresses, and distinguish unknown venue from online attendance. QA's
   million-plus blank rows make stopping this writer a high-priority repair; counts alone
   do not prove each row's history or authorize bulk deletion.

6. **P2: Legacy reads omit stored child start times.**
   Current queries select child `startAt`; both builders and the upsert persist `start_time`.
   However, [EventQueryService](../SengokuProvider.Library/Services/Events/EventQueryService.cs#L270)
   `GetTournamentLinksById`, `GetTournamentsByEventIds` and `GetTournamentsByLeagueIds` omit
   `StartTimeUtc` from mapping/projection. The feed expansion reads it correctly. Separate
   reader omissions, historical nulls and unknown upstream values when planning backfill.

## Online support and schema boundaries

QA contains 719 parent tournaments marked online, all with positive game coverage; 610
have no state. Online data can be stored and projected, but discovery is incomplete.

[Scheduled discovery](../SengokuDispatcher.Library/Services/Scheduling/ScheduledIntakeService.cs#L106)
scans the 50 US state codes. Game discovery also requires `addrState`; neither provides
general discovery for online tournaments without those states. A targeted parent-ID import
is independent of that filter, but is not automatic online coverage.

The reviewed [TournamentPageFilter](https://smashgg-schema.netlify.app/reference/tournamentpagefilter.doc)
supports `hasOnlineEvents`. [Tournament.isOnline](https://smashgg-schema.netlify.app/reference/tournament.doc)
means at least one online child; hybrid tournaments are possible. The separate
[Event.isOnline](https://smashgg-schema.netlify.app/reference/event.doc) describes each child.
Current child queries, `TournamentDetails`, `TournamentData` and persistence omit that flag.
Parent-only classification cannot identify which bracket in a hybrid tournament is online.
Add bounded online discovery independent of venue state and preserve attendance at the
correct level before promising online/offline bracket filtering.

Upstream location, dates and flags are nullable; the current parent model uses nonnullable
dates/booleans. Missing fields can become defaults, while explicit nulls can fail mapping.
Do not infer completeness from C# `required` declarations or fabricate an epoch date.
Start.gg's child Event supplies a start but no event end-time field. Also, `Tournament.events`
is a list, not a paginated connection: the [official all-events example](https://developer.start.gg/docs/examples/queries/events-by-tournament/)
does not page it. Missing nested pagination is not an established defect. Documentation and
schema references were checked; this audit made no new live Start.gg introspection request.

## Exact requirements for Junes and the TNS pilot

Junes' [catalog reader at the reviewed revision](https://github.com/KDotIV/Sengoku-Junes/blob/997887c5136e909e9b5c5bf86b352147e547793f/src/Junes.Infrastructure/SengokuCatalogReader.cs)
reads `public.event_feed_editions` and positive game IDs from linked children or
`calendar_games`. It does not depend on `player_ids`, child start times, attendance filters,
or Backend's legacy DTO readers. Those gaps still matter to Backend, but are not all blockers
for this consumer. The live edition view has no address, state or attendance filter; online
coverage is therefore an ingestion issue, not an online exclusion in that view. Its contract requires:

- Stable nonzero edition identity (negative calendar IDs are valid), correct nullable
  Start.gg parent identity, nonempty name, UTC start, major flag, and positive game
  associations intersecting the selected channels. A nullable slug and `major=false` are valid.
- A valid end when known. Otherwise Junes uses its documented three-day monitoring bound
  and marks the end unconfirmed; a monitoring interval never establishes stream liveness.
- Keyset-readable editions in the requested UTC window. A parent with no selected game
  association is excluded even when the parent exists. Preserve calendar-only editions.
- Source completeness/freshness that permits reconciliation without replacing good data
  with a partial capture. Junes applies complete pages atomically and does not delete
  last-known editions on incomplete scans; this is not whole-scan rollback.

The [Junes pilot handoff](https://github.com/KDotIV/Sengoku-Junes/blob/997887c5136e909e9b5c5bf86b352147e547793f/docs/tournament-pilot.md#backend-catalog-handoff)
requests normal Backend ingestion of parent `980392`, slug `tns-guilty-gear-strive-234`,
with game `33945`. The published main-bracket start is `2026-12-08T01:00:00Z`; preserve
parent and child date precision rather than substituting one for the other. A child event ID
must be resolved from Start.gg; neither the parent ID nor game ID is that child ID.

After separately authorized ingestion, allow Junes catalog synchronization and verify the
bounded public editions result contains the parent/game and monitoring bounds. Claims require
an open source window, catalog start strictly before now plus 48 hours, and a future catalog
monitoring end. Keep polling disabled during preparation. This handoff authorizes no direct
Junes catalog insert, claim bypass, ownership transfer, QA repair, source activation or broadcast.

## Prioritized repair and acceptance plan

1. **Stop generating incomplete records:** establish parent/child identity invariants,
   replace ID-only existence checks with completeness checks, and fix address reuse.
   Route targeted, game and location imports through one validated persistence workflow.
2. **Make refresh complete and durable:** reject partial/error responses, finish bounded
   pagination, preserve unknown/last-good data, and coordinate parent/child writes and an
   outbox in private SQL. Add stale-writer protection and explicit failure classifications.
3. **Close online coverage and reconcile history:** implement the schema-backed discovery
   path, then inventory/reconcile incomplete rows and historical starts using upstream
   evidence. Review collisions/dependencies before deletion; do not blindly fill zero/nulls.
4. **Verify Junes, then assess concurrency:** prove the exact parent/game projection locally,
   coordinate any private migration and approved QA pilot import, and verify Junes read-back.
   Replica-safe claims, idempotency and settlement changes remain prerequisites for parallelism.

Focused regressions should cover ID-only rows and overlapping ID domains; missing-parent
child imports; failure after parent persistence; repeated/shared/null venues; partial GraphQL
data; page-two retry exhaustion; stale captures arriving last; online-only/no-state discovery;
hybrid attendance; and stored child-start round trips. Include failure-before-commit and
send-after-commit cases. Existing mocked `IEventOperations` tests do not establish these
legacy workflow guarantees. Behavioral changes require the full local Docker/PostgreSQL/HTTP
suite; documentation-only review is not runtime, migration or deployment acceptance.

**P2 game-catalog gap:** `public.games` lacks IDs `73221`, `107706` and `114292`, although
their child rows and edition associations exist. The measured December 7–9 UTC window
contains 5, 11 and 11 linked-parent editions respectively; Strive `33945` has 11. Reconcile the supported
game catalog and selectors. These missing labels are distinct from absent tournament
coverage: Junes' edition reader uses positive IDs without joining `public.games`.

## Query record and evidence limits

The [read-only SQL record](catalog-integrity-audit-queries.md) contains the population,
age-bucket, dependency, address and game-window queries. It excludes the private live
view/function definition exports, which were inspected locally. Each transaction used
`REPEATABLE READ READ ONLY`, UTC, a 15-second statement timeout and a two-second lock
timeout, then rolled back. Several larger diagnostic attempts exceeded their limits;
the final aggregate queries completed after replacing repeated scans and preferring
hash/merge joins with transaction-local `enable_nestloop=off`. No persistent settings or
indexes were changed. Separate transactions are timestamped observations, not one immutable
snapshot of every count. Temporary protected credentials were removed after each attempt.

The first window count used `coalesce(ends, starts + interval '3 days') >= from`; the final
game-specific query follows Junes' `CASE WHEN ends > starts ...` and strict `> from` overlap
semantics, but counts linked-parent editions only: its join excludes calendar-only editions
with null parent IDs. Junes itself also includes such editions through their `calendar_games`.
Do not use this diagnostic join as a replacement for the Junes reader. SQL counts establish
stored shapes and relationships, not complete upstream coverage, row provenance or player
ingestion completion. Neither live upstream reconstruction nor catalog repairs were performed.

Additional Application Insights evidence used component **`sengoku-dispatcher`**, with this
exact KQL for December 6, 17:00–23:35 Eastern (all emitted stage parts, not only final parts):

```kusto
customEvents
| where timestamp between (datetime(2026-12-06T22:00:00Z) .. datetime(2026-12-07T04:35:00Z))
| where name == 'Sengoku.Operation'
| extend OperationId=tostring(customDimensions.OperationId), Title=tostring(customDimensions.Title)
| where Title startswith 'EventReceived.' or Title startswith 'PlayerReceived.'
| mv-expand Stage=parse_json(tostring(customDimensions.Stages))
| extend StageId=tostring(Stage.StageId), StageTitle=tostring(Stage.Title),
    StageStatus=tostring(Stage.Status), ErrorType=tostring(Stage.Data.ErrorType),
    ErrorSite=tostring(Stage.Data.ErrorSite)
| where StageStatus == 'Failed'
| summarize arg_max(timestamp, *) by OperationId, StageId
| summarize FailedStages=count(), Operations=dcount(OperationId), LastSeen=max(timestamp)
    by Title,StageTitle,ErrorType,ErrorSite
| order by FailedStages desc
| take 100
```

It returned five aggregate groups, all `PlayerReceived.Process`: 156 failed HTTP dependency
stages across 52 distinct operations; 15 `HandledFailure` stages across three operations;
and three each for `PlayerQueryService.QueryPlayerDataFromStartgg`,
`PlayerOperations.IntakePlayerData` and `Log.Error`. The typed failures were
`System.ApplicationException` at `_QueryStartggPlayerData_d__47.MoveNext`. Counts overlap
across stages and `dcount` is approximate. No matching event-stage group was returned; this
does not prove event ingestion is correct or explain the historic placeholders. Raw messages,
SQL text, exception messages and connection strings were not queried or published.
