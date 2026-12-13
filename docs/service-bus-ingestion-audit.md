# Service Bus intake reliability and concurrency audit

## Open intake and delivery tasks

The December 12 QA audit on `8faaca1` left 32 Event and 75 Player dead letters.
These are point-in-time counts. Recheck receipts and queue state before recovery.
Keep the 72 team brackets on hold under the existing team policy. The four
older incomplete captures for Georgia and Washington still need historical
coverage checks even though subsequent searches succeeded.

- [ ] **P1 · Verify Connecticut intake in QA.** The [country filter and
  local replay](catalog-integrity-repair.md#connecticut-and-overlapping-state-codes)
  address the reproduced failure. All 28 earlier CT messages were retained.
  Complete [QA verification](#connecticut-qa-verification) after deployment.
- [ ] **P1 · Recover blocked Player jobs.** The [December 13 comparison](#player-receipt-comparison)
  identified two entrant ownership conflicts and one candidate for controlled
  recovery. Confirm the exact receipt and current data before any action.
- [ ] **P2 · Make Comms retries safe.** QA allows one delivery. Exercise bounded
  retry and idempotent [change acceptance](../SengokuDispatcher.Library/Handlers/CommsDeliverablesWorker.cs#L73)
  under transient database failures, duplicate deliveries and lock loss after
  commit. Verify one durable effect per change before raising the broker limit.
  Feed work proves eligibility for evaluation. Verify Discord delivery separately.

### Connecticut QA verification

After matching host deployment, inspect the next ordinary scheduled run.
This Application Insights query groups all parts of each operation, including
recovered attempts. A rejected page can precede a successful retry.

```kusto
customEvents
| where timestamp >= ago(24h) and name == 'Sengoku.Operation'
| where tostring(customDimensions.Title) == 'EventReceived.Process'
| extend Id=tostring(customDimensions.OperationId)
| where isnotempty(Id)
| mv-expand stage=parse_json(tostring(customDimensions.Stages))
| extend kind=tostring(stage.Title), state=tostring(stage.Data.StateCode)
| where (state == 'CT' and kind in ('Catalog.PageRejected','Catalog.LocationSaved'))
    or kind in ('Message.Settled','Message.SettlementUnknown')
| summarize Last=max(timestamp), CT=countif(state == 'CT'),
    Rejections=make_list_if(pack('reason',stage.Data.ReasonCode,'page',stage.Data.Page,
        'parent',stage.Data.EventLinkId),kind == 'Catalog.PageRejected'),
    Parents=maxif(toint(stage.Data.ResultCount),kind == 'Catalog.LocationSaved'),
    Brackets=maxif(toint(stage.Data.ItemCount),kind == 'Catalog.LocationSaved'),
    Settlement=make_set_if(tostring(stage.Data.Settlement),kind == 'Message.Settled'),
    Unknown=countif(kind == 'Message.SettlementUnknown') by Id
| where CT > 0
| order by Last desc
```

`ChildrenNull`, `ChildrenMissing` and `ChildNull` distinguish a null list,
an absent field and a null entry. An explicit empty list is valid.
`LocationMismatch` rejects unconfirmed US geography. Page numbers come from
the request. `EventLinkId` is the Start.gg parent. The saved counts are
emitted after persistence, separately from broker settlement. Require a
completed settlement with no unknown outcome. Compare the actual scan window
against stored parent, bracket and game IDs plus durable outbox work or
completed receipts. Counts change as the window moves. Review historical
coverage separately before any replay or deletion.

### Player receipt comparison

On December 13 a complete, read-only Start.gg download was compared with a
repeatable-read QA transaction using the restricted reader. Each of the three
audited topic 203 messages matched a single blocked receipt with a pending
refresh, no active processing or publication lease and a previous completion.
The previous completions belong to earlier captures. The local snapshot
removes ownership and receipt data, so it cannot establish these results.

| Bracket | Parent | Upstream results | Stored | Finding |
| --- | --- | ---: | ---: | --- |
| `1710855` | `953762` | 77 | 77 | One entrant has a different Start.gg player ID. One incoming player has no QA profile. |
| `1773880` | `983485` | 16 | 16 | One existing entrant now points to a different Start.gg player. |
| `1763645` | `978561` | 33 | 0 | All 33 players resolve. No conflicting entrant, bracket, parent or nonzero user mapping was found in the current capture. |

The first two captures still conflict. The bracket ownership and parent IDs
match. Keep the existing standings and both blocked receipts. An entrant
change does not prove which player owns the result. Require independent
identity evidence and review scoring dependencies before any correction.
Do not reassign an entrant from a display name or a missing user ID.

The earlier `1763645` failure reached `SavePlayers`. Its cause cannot be
reconstructed from current data. A retry requires the
[guarded resume procedure](#investigating-unconfirmed-sends), followed by
read-back of the exact receipt and a comparison with a fresh bracket
capture. Do not resend the raw message or rerun tournament intake.

[PlayerIntakeService](../SengokuDispatcher.Library/Services/Players/PlayerIntakeService.cs)
records `PlayerIntake.Rejected` with just a fixed `ReasonCode`. The player
guards report `AllocationExhausted`, `UnknownPlayer` or `PlayerUserConflict`.
The relationship guards report `TournamentParentConflict`, `EntrantMissing`,
`EntrantTournamentConflict` or `EntrantPlayerConflict`. Exceptions, transaction
rollback and receipt settlement retain their previous behavior.
The disposable PostgreSQL 16.15 and 18 runs each passed 177 catalog, 31
player-write and 25 outbox assertions, plus the worker receipt checks.
The [write tests](../tests/LocalEnvironment/PlayerWriteChecks.cs) force
repeated ID collisions and a skipped standing insert. Each rejection must
retain the original exception and stored rows. Use this query after deployment.
Never export raw participant, player or account data.

```kusto
customEvents
| where timestamp >= ago(24h) and name == 'Sengoku.Operation'
| where tostring(customDimensions.Title) == 'PlayerReceived.Process'
| mv-expand stage=parse_json(tostring(customDimensions.Stages))
| where tostring(stage.Title) == 'PlayerIntake.Rejected'
| summarize Operations=dcount(tostring(customDimensions.OperationId)), Latest=max(timestamp)
    by ReasonCode=tostring(stage.Data.ReasonCode)
```

## P2 HTTP attribution and shared request scheduling

The [request throttler](../SengokuProvider.Library/Services/Common/RequestThrottler.cs)
records each service-credential Start.gg attempt, including retries, before
admission. [HTTP dependency telemetry](operation-logging.md#request-priorities-and-http-429s)
identifies the remote service independently of the caller. A local queue refusal
does not count as an upstream 429. User OAuth verification has a separate budget.

**Rollout status.** The code defaults to telemetry with the existing local limit.
The repository pins the verified private package containing migration 007.
The owner reported applying 007 and the [scheduler grants](local-database-artifacts.md#junes-schema-9-and-scheduler-grants)
on QA. Queue concurrency and polling are unchanged. Never enable the shared
path on only one of the two hosts.

### Demand and allocation

The [December 6–12 UTC QA baseline](operation-logging.md#historical-demand-estimate)
used seven days of operation packages across deployments. The old data
grouped HTTP stages by the enclosing operation's minute and title.
It cannot attribute a request to a particular destination
or distinguish user demand from internal calls. In particular, the 637 Provider
HTTP stages (three 429s) and 30,427 unclassified Dispatcher stages (36 429s)
cannot establish the High share. They are excluded from both tables.

| Priority | Operation | Initial weight | Historical HTTP stages | 429 stages | Active minute p50 / p95 / max |
| --- | --- | ---: | ---: | ---: | ---: |
| High | Direct user and Admin calls, manual watch refresh | 40% | Unknown | Unknown | Unknown |
| Normal | Event discovery and tournament updates | 35% | 5,023 | 151 | 29 / 74 / 133 |
| Background | Player intake, history, standings and automatic watch refresh | 25% | 67,358 | 2,782 | 91 / 116 / 236 |

The historical estimate groups Event and circuit operations as Normal and
Player, Legend, standings and automated snapshots as Background. The new code
also distinguishes Legend tournament associations from player work.
Grouping by the combined stage count gives the following 766 active minutes.

| Classified stages per minute | Minutes | Normal | Background | 429 stages |
| --- | ---: | ---: | ---: | ---: |
| Quiet (1–17) | 13 | 24 | 121 | 3 |
| Typical (18–69) | 54 | 212 | 2,501 | 110 |
| Busy (70+) | 699 | 4,787 | 64,736 | 2,820 |

Background accounted for 93% of classified HTTP stages during busy minutes.
This supports lending unused capacity to Player work. Repeated requests and
timestamp grouping can inflate apparent demand. The 70 starts per minute
default leaves headroom below the existing 80 limit. Neither the precise
upstream quota nor the cause of the 429s can be inferred from these counts.

The initial percentages describe the split when all priorities compete.
With all three queues backlogged, smooth weighted round robin granted 8/7/5 starts per
20 in isolated tests. With High idle, the next 60 grants split 35/25 between
Normal and Background. A single active priority receives the entire available
budget. Idle time never accumulates a burst. For each activity level, divide
each priority's attempted and granted counts by the corresponding totals across
priorities. Compare these shares with p95 wait, cancellations and rejections.
Prioritize reducing interactive queue waits without starving event discovery or delaying the oldest
Player jobs. Keep the initial split until representative live measurements exist.

### Scheduling and cost

The worker or scheduler sets the trusted operation priority. Direct calls default
to High. Work reaching a queue uses that worker's priority, regardless of client
input. Each outbound attempt uses the current operation's priority. Credential
rotation cannot create extra permits. The [PostgreSQL scheduler](../SengokuProvider.Library/Services/Common/PostgresRequestScheduler.cs)
uses a single shared Start.gg budget across all participating processes.

- Each process maintains three bounded FIFO queues. Each holds up to 32 waiting
  requests plus its head. Only the head requests a database ticket. Full queues
  or exhausted 60-second admission waits fail with a local service-unavailable
  error. Cancellation releases the ticket, with a four-second lease for crashes.
- The database serializes short decisions on one row using its own clock. It
  checks at most three indexed queue heads, grants one paced start, and extends
  the shared cooldown on a 429. Shorter delays cannot shorten a prior pause.
  A missing Retry-After uses one second. Each subsequent retry needs another
  permit. A failed cooldown publication records `Startgg.Cooldown` with
  `PublishFailed` and retains the local pause. Queued requests recheck that
  pause before sending and must obtain a fresh permit if it intervenes.
  Database admission failures cannot fall back to uncoordinated sends.
- No scheduler connection or transaction stays open over a wait or upstream call.
  Polls are at most one second apart during a wait. No historical usage scan
  runs in the request path. For **n** attempts, local enqueue/dequeue work is
  **O(n)** overall. Each decision scores three priorities in **O(1)**.
  Index operations cost **O(log h)** for **h** live or expiring process tickets,
  capped at 192. Expiring **k** stale tickets costs **O(k log h)**. The
  database work depends on active processes and polling duration. It does
  not grow with the number of registered users.

### Enabling the shared scheduler

1. Deploy telemetry first with the shared switch absent or disabled. Run the
   [two KQL checks](operation-logging.md#request-priorities-and-http-429s).
   Check which destinations actually return 429 and which processes share the
   upstream quota. Account for any callers outside these hosts.
2. Confirm [migration 007 and its grants](local-database-artifacts.md#scheduler-migration-007)
   before activation. Check the restricted roles and reader separately.
3. Configure every participating Provider and Dispatcher instance identically.
   Example values below select the initial shared budget. The accepted rate
   is 1–80 starts per minute. Positive integer weights must sum to 100.

   ```text
   GraphQLSettings__SharedScheduler__Enabled=true
   GraphQLSettings__RequestsPerMinute=70
   GraphQLSettings__SharedScheduler__High=40
   GraphQLSettings__SharedScheduler__Normal=35
   GraphQLSettings__SharedScheduler__Background=25
   ```

4. Drain requests and switch all callers together. Allow the previous 60-second
   window and any longer upstream cooldown to clear. A conflicting active rate
   or allocation is rejected until the database has been idle for over 60 seconds.
   For rollback, drain both hosts again, respect cooldown and restore the prior
   per-host allocation together. Do not truncate live scheduler state.
5. Verify the same revision on both hosts, cross-host rate and cooldown behavior,
   queue age, wait distribution and successful captures before considering
   additional worker concurrency.

## December 12 P1 intake safeguards

Deployed with `ee6bc27` after the [QA concurrency review](#december-12-concurrency-decision).
These safeguards require private migration 006 and matching Provider and
Dispatcher builds. Keep polling disabled and intake
concurrency at one. The QA numbers below predate these changes.

### Message handling

[MessageOperation](../SengokuDispatcher.Library/Handlers/MessageOperation.cs) creates
and disposes a dependency scope for each valid Event, Player or Legend message.
The processor owns lock renewal for up to 30 minutes. The callback also observes
cancellation, lock loss and that deadline. Prefetch is zero. Auto-completion stays
off. Comms delivery has a separate processor and remains unchanged.

| Outcome | Worker action |
| --- | --- |
| Verified success, including a valid empty search | Complete once. A catalog player job requires durable completion first. |
| Invalid command, unsupported operation, rejected input or reported partial failure | Dead-letter with a fixed reason. Keep payloads and exception details out of the reason. |
| Retryable download, database or transport failure on a legacy command | Abandon once for broker redelivery within that queue's delivery limit. |
| Catalog player handler fails after claiming its receipt | Block the receipt and dead-letter for review. The receipt protects against replay of possible effects. |
| Cancellation or lost ownership | Stop processing. Never acknowledge unfinished work. |
| Broker acknowledgement fails | Record `Message.SettlementUnknown`. Leave the outcome unresolved. Do not request a second settlement. |

After an ambiguous acknowledgement, reconcile durable state before any manual replay.
The [pinned SDK receiver](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Messaging.ServiceBus_7.20.1/sdk/servicebus/Azure.Messaging.ServiceBus/src/Processor/ReceiverManager.cs#L205-L245)
can abandon an unsettled delivery when the callback throws. The handler records an
unconfirmed acknowledgement as a failed operation and returns to the processor.
Legacy commands still require idempotent handlers on subsequent deliveries.

### Start.gg request budget

[RequestThrottler](../SengokuProvider.Library/Services/Common/RequestThrottler.cs)
counts service-credential requests, including retries, in a rolling 60-second
window per running host. `GraphQLSettings__RequestsPerMinute` accepts 1 through
80 and defaults to 80, matching the [published limit](https://developer.start.gg/docs/rate-limits/).
Each session selects the bearer on the outgoing request. A 429 delays other
sessions in the same host. An excessive Retry-After fails the waiting call
without sending early. User OAuth verification is independent.

For a shared quota, divide the budget between Provider, Dispatcher and any extra
replicas before increasing traffic. For example, two instances at 40 each share
an 80-request allowance. There is no distributed counter. Recheck this allocation
when scaling. No live values were changed.

The parent lookup rejects exhausted throttling and mismatched IDs. Game searches
and player history now pass the requested [tournament](https://smashgg-schema.netlify.app/reference/tournamentquery.doc.html)
and [user event](https://smashgg-schema.netlify.app/reference/usereventspaginationquery.doc)
page numbers. The importer validates page counts and identities before writing.
Public schema introspection returned HTTP 400. The local verification used the
published schema and synthetic responses.

### Player ownership and team review

[PlayerOperations](../SengokuDispatcher.Library/Workflows/Players/PlayerOperations.cs)
takes a database timestamp before the download and releases the connection.
[PlayerIntakeService](../SengokuDispatcher.Library/Services/Players/PlayerIntakeService.cs)
resolves canonical player IDs and writes the bracket's players and available
standings in one short transaction. It locks tournament and player records in
order, retries conflicting ID allocations within a bound and checks entrant
ownership. Older captures cannot overwrite newer rows. Missing historical
tournaments request repair after rollback and leave the original job failed.

One entrant can own only one player standing. When a team appears, hold the
capture before saving any player or standing, including preceding singles.
For migration 006 jobs, look for `blocked_at IS NOT NULL`, `completed_at IS NULL`
and `last_error = 'TeamEntrantUnsupported'`. Legacy messages carry the same
dead-letter reason. The existing catalog and last good standings remain intact.
Do not resume these jobs while the bracket still requires multiple owners.
The scheduled standings refresh runs without a receipt. It records each held
bracket as `PlayerIntake.Held` with its `TournamentLink` and `ReasonCode`,
continues other brackets and reports the incomplete run as a failure.

### Release checks

Both hosts use the updated Dispatcher registrations. Custom consumers that
implement `IPlayerIntakeService` must add the capture clock, atomic save and
cancellable standings methods when upgrading. Consumers that construct intake
workers directly must provide a scope factory. Existing package pins are unchanged.

The [callback tests](../tests/EventFeeds.Tests/IntakeWorkerChecks.cs) overlap
synthetic callbacks and exercise lock loss, cancellation and ambiguous settlement.
The [writer tests](../tests/LocalEnvironment/PlayerWriteChecks.cs) cover concurrent
insertions, ID collisions, opposing batch order, stale data and transaction rollback.
PostgreSQL 16.15 passed four runs of the 22 writer assertions. The full Docker
suite uses PostgreSQL 18, stubbed Start.gg and a local broker.

After a coordinated QA deployment, compare final outcomes, receipt state, actual
standings, 429s, lock loss and queue depth against a comparable workload. Reconcile
historical dead letters separately. The worker changes do not replay those messages
or authorize a concurrency increase.

## December 12 follow-up on catalog player jobs

The incident and remaining priorities below describe the earlier implementation.
The P1 repair covers the handoff from committed child brackets to player processing.
It leaves polling, queue configuration, worker concurrency and unrelated commands unchanged.

### What the receipt proves

1. [EventOperations](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs)
   routes catalog batches and direct link imports through the same writer.
   [EventIntakeService](../SengokuProvider.Library/Services/Events/EventIntakeService.cs)
   upserts the children in ID order and calls `player_intake_enqueue` in the same
   PostgreSQL transaction. Any missing child or outbox failure rolls back both.
   Parent and address transactions remain separate. The HTTP count reports stored
   children with durable work. A successful response does not promise finished standings.
2. [Dispatcher](../SengokuDispatcher.Library/Handlers/PlayerIntakeOutbox.cs) claims one
   due row at a time, releases the database connection, and sends the existing player
   command directly to the configured queue. A two-minute lease fences stale publishers.
   The send deadline is 45 seconds. Transient failures back off from five seconds
   to five minutes with at most eight claims. Timeout or crash recovery keeps the
   same `player-intake:<uuid in N format>` message ID. Permanent rejection and
   exhausted attempts remain visible for review.
3. [PlayerReceivedWorker](../SengokuDispatcher.Library/Handlers/PlayerReceivedWorker.cs)
   verifies the receipt ID, command and child before calling the handler. An active
   five-minute claim is renewed every minute. Concurrent and completed duplicates
   settle without running the handler again. A successful handler return, including a
   valid empty entrant list, records completion before broker settlement. A handler
   failure or expired claim requires review because partial effects are possible.
   A receipt is evidence of handler completion, not a guarantee of positive standings
   or exactly-once external effects. Legacy messages follow the original path.
4. Repeated captures coalesce while work is waiting. A capture arriving during processing
   requests one follow-up when the current receipt completes. A capture while blocked
   records a deferred refresh. Reviewed recovery runs it against current upstream data.
   Completed receipts remain available for late redelivery and historical reconciliation.

### Rollout and reconciliation

Use private migration `database/migrations/006_PlayerIntakeOutbox.sql`. Follow the
[artifact release steps](local-database-artifacts.md#player-intake-outbox-release-prerequisites)
before pushing a release. Pause catalog writes and drain or stop all old Dispatcher
consumers. Older workers accept this wire command without writing a receipt. Apply
006 with the migration identity and verify grants before deploying both hosts from
the same revision. Never roll old consumers back onto a queue with new receipt keys.

The invoker functions require their normal underlying table access. Catalog writers
need the column permissions used by the upsert in `player_intake_enqueue` and
EXECUTE on that function. Dispatcher needs SELECT, INSERT and UPDATE on
`public.player_intake_outbox` and EXECUTE on `player_intake_claim`,
`player_intake_start` and `player_intake_complete`. Keep `player_intake_reconcile` and
`player_intake_resume` restricted to operators. Check the actual runtime roles, including
Provider if different. Verify Dispatcher readiness checks `playerIntakeAccess` and
`playerIntakeOutboxWorker` before reopening intake. Keep polling off and concurrency at one.

### Runtime role separation

December 12 QA read-back found that both applications connect as the database
owner. The login owns the recovery functions, can create roles, belongs to
`azure_pg_admin` and bypasses row security. Migration 006 already revokes PUBLIC
execution. A grant change alone cannot isolate the applications while they use
the owner. Treat a green readiness report as evidence of required access only.

Use the private DBA scripts separately from repeatable migration 006. No login
or credential changes are part of the application deployment.

1. Inventory effective permissions, dependencies and existing role names for the
   target database. Review differences against the private policy before staging.
   Use a migration identity to create two disabled app principals, each with a
   dedicated non-login access role. Abort on unexpected inherited permissions,
   ownership, elevated flags, schema creation rights or unsafe executable functions.
   Never revoke a shared PUBLIC grant as an unreviewed side effect.
2. Verify each role independently. Provider can enqueue and update a pending
   refresh. It cannot write a completion timestamp or claim work. Dispatcher can
   enqueue, claim, start and complete. Both must receive SQLSTATE `42501` for
   recovery preview, apply and resume, with no work changed. Confirm the separate
   operator can perform recovery in a disposable test database. Do not run a
   mutating recovery probe on QA.
3. Provision separate login credentials through the existing secret-management
   path. Verify the privileges again after login activation. Pause manual imports
   and let current work drain. Switch one host at a time, starting with Provider.
   Check session and ownership boundaries, catalog intake and both readiness
   endpoints on the same revision. Check receipts, queue depths, permission
   failures and Data Protection continuity after the Dispatcher restart.
4. If a host loses required access, restore that host's prior protected setting,
   verify readiness and investigate the specific missing grant. Keep prior
   credentials available only for the coordinated transition. Remove owner
   credentials from app configuration after acceptance, rotate them through
   the operator process and check any other consumers before retirement.

The prior QA snapshot exporter read the Provider setting. The follow-up uses
[a separate reader and Key Vault secret](local-database-artifacts.md#qa-snapshot-reader-and-key-vault).
Verify the dedicated capture identity before switching runtime connections.
Keep database-owner privileges out of the application.

### Investigating unconfirmed sends

Inspect blocked work and old unconfirmed sends separately. The time window below is
an investigation threshold. A delayed queue can still contain the original message.

```sql
SELECT id, event_link, tournament_link, attempts, sent_at, processing_until,
       blocked_at, last_error, refresh_requested, coalesce(blocked_at,sent_at) AS observed_at
FROM public.player_intake_outbox
WHERE completed_at IS NULL AND
    (blocked_at IS NOT NULL OR processing_until <= now()
     OR (sent_at < now() - interval '1 hour' AND processing_token IS NULL))
ORDER BY created_at, id LIMIT 100;
```

Match the original trace or message ID in Application Insights, verify the broker,
dead letters, active processors and any standing writes. If an operator confirms a
retry is safe, `player_intake_resume(job_id, child_id, observed_at)` requires the exact
observed timestamp and preserves the receipt key. It returns false for a changed,
completed or actively leased row. Re-read state after any uncertain result.

For the [2XKO incident](catalog-integrity-repair.md#tns-online-intake-and-junes-handoff),
the targeted preview after migration is read-only and uses the actual Start.gg IDs.

```sql
SELECT * FROM public.player_intake_reconcile(983344, 64423, ARRAY[1773624,1773625]);
```

The function accepts 1–100 distinct child IDs for one verified parent and game.
Wrong identities or incomplete metadata reject the batch. Existing jobs, completed
receipts and standing evidence suppress insertion. `MissingReceipt` alone cannot
establish whether a pre-006 message was delivered. Only after review and QA authorization,
pass the approved subset and a fourth argument of `true` to enqueue missing work.
Read the results again and follow each returned job ID through receipt completion.
No blanket backfill or tournament re-import is required.

## December 12 concurrency decision

**Keep intake at one callback per queue.** At the reviewed QA revision `8f20f83`,
migration 006 protected repeat deliveries of a catalog receipt. Two different
brackets could still update the same player. Each worker reused one dependency
scope with mutable player workflow state and a GraphQL client that changed its
authorization header during a pause. See the [local P1 changes](#december-12-p1-intake-safeguards)
for the fixes awaiting deployment.

### QA evidence

Read-only checks on December 12 used the `alexandria-worker-qa` management plane and
`sengoku-dispatcher` Application Insights. Queue depth is a point-in-time count around
16:02 Eastern. The totals cover December 11 21:00 UTC through December 12 21:00 UTC,
excluding the end time. That window spans deployments. The last hour had no observed
Event or Player completions. These observations cannot establish throughput under load.

| Queue | Active | Dead letters | Incoming | Outgoing | Completed | Abandoned |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Event | 0 | 308 | 425 | 435 | 285 | 6 |
| Player | 0 | 1 | 7,186 | 7,193 | 7,185 | 1 |
| Legend | 0 | 0 | — | 0 | — | — |
| Comms | 0 | 4 | 13,090 | 13,090 | 13,090 | — |

Azure Monitor used hourly totals of `IncomingMessages`, `OutgoingMessages`,
`CompleteMessage` and `AbandonMessage` by `EntityName`. A dash means no series.
Dead letters may predate the window. No message was peeked, received or replayed.

| Final operation | Succeeded | CompletedWithFailures | Failed | Cancelled | Success p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Event | 284 | 1 | 144 | 1 | 4.87 s |
| Player | 7,091 | 94 | 1 | 1 | 1.55 s |

All 94 Player operations with failed stages included HTTP 429. The dependency label
was `Http`, so the aggregate cannot identify the remote service or prove lost rows.
Ten failed Event operations and one Event completion with failures also included
429. Of the 144 Event failures, 116 recorded `Npgsql.PostgresException` during
`EventIntakeService.InsertEventCatalogData`, last seen at 18:53:59 UTC, before
the `8f20f83` deployment. A single Player failure recorded the same exception type
in `PlayerIntakeService.InsertNewPlayerData`. Neither SQLSTATE nor the specific
constraint is established here. These groups can overlap. No final Legend records
matched. Review receipts and persisted standings before considering replay.

### Findings before the local P1 changes

1. Fix the [parent lookup](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs)
   that exhausts three 429 responses and returns null. The caller converts that to
   zero and [EventReceivedWorker](../SengokuDispatcher.Library/Handlers/EventReceivedWorker.cs)
   can complete the message. Preserve legitimate empty searches. Separate handler
   failures, cancellation and ambiguous acknowledgements on the legacy paths.
2. Give each callback a fresh scope and isolate request authentication. Coordinate
   the upstream request budget across scopes. A separate sleep per callback will
   not bound aggregate traffic. Protect overlapping player batches and stale
   standings writes in the database, including legacy commands without receipts.
3. Exercise real concurrent callbacks, lost locks and late redelivery. The
   [in-memory broker](../tests/LocalEnvironment/MemoryBus.cs) serializes callbacks.
   After passing those checks, trial **Player only** from one to two with prefetch
   zero and compare backlog age, 429s, failed stages, dead letters, lock loss and
   database contention. Stop on regressions. Leave Event, Legend and Comms unchanged.

### December 12 KQL

The last-hour check is included in this 24-hour query. Each operation contributes
its latest final record.

```kusto
customEvents
| where timestamp >= datetime(2026-12-11T21:00:00Z) and timestamp < datetime(2026-12-12T21:00:00Z)
| where name == 'Sengoku.Operation' and tobool(customDimensions.IsFinal)
| extend Id=tostring(customDimensions.OperationId), Title=tostring(customDimensions.Title),
    Status=tostring(customDimensions.Status), Ms=todouble(customDimensions.DurationMs)
| where isnotempty(Id) and Title in ('EventReceived.Process','PlayerReceived.Process','LegendReceived.Process')
| summarize arg_max(timestamp, *) by Id
| summarize Observed=count(), Last=max(timestamp), LastHour=countif(timestamp >= datetime(2026-12-12T20:00:00Z)), P95ms=percentile(Ms,95), MaxMs=max(Ms) by Title,Status
| order by Title asc, Status asc
```

Join all parts for affected operations. Count each operation once per dependency
and status code, even if retries produce several stages.

```kusto
let intake = customEvents
| where timestamp >= datetime(2026-12-11T21:00:00Z) and timestamp < datetime(2026-12-12T21:00:00Z)
| where name == 'Sengoku.Operation'
| extend Id=tostring(customDimensions.OperationId), Title=tostring(customDimensions.Title)
| where isnotempty(Id) and Title in ('EventReceived.Process','PlayerReceived.Process','LegendReceived.Process');
let issues = intake
| where tobool(customDimensions.IsFinal)
| summarize arg_max(timestamp, *) by Id
| extend Status=tostring(customDimensions.Status)
| where Status != 'Succeeded'
| project Id,Status;
intake
| join kind=inner issues on Id
| mv-expand stage=parse_json(tostring(customDimensions.Stages))
| where tostring(stage.Status) in ('Failed','Cancelled','Incomplete')
| where tostring(stage.Title) == 'Dependency.Http' or tostring(stage.Data.ErrorType) == 'Npgsql.PostgresException'
| extend Kind=iff(tostring(stage.Title) == 'Dependency.Http','HTTP','PostgreSQL'),
    Code=toint(stage.Data.HttpStatusCode), Dependency=tostring(stage.Data.Dependency)
| summarize Last=max(timestamp) by Title,Status,Kind,Code,Dependency,Id
| summarize Operations=count(), Latest=max(Last) by Title,Status,Kind,Code,Dependency
| order by Operations desc
```

For the failing method breakdown, replace the lines after the stage status filter
in the preceding query with the following.

```kusto
| extend Stage=tostring(stage.Title), Error=tostring(stage.Data.ErrorType)
| summarize by Title,Status,Stage,Error,Id
| summarize Operations=count() by Title,Status,Stage,Error
| order by Operations desc
| take 20
```

## December 6 audit

Reviewed December 6, 2026 (America/New_York), against Backend `fbdbb62` and the
deployed intake implementation from `06afbb7`. The concurrent Admin-only delivery-history
change does not change these workers. The owner selected completion of that authorization
fix plus this audit and repair plan; Service Bus reliability changes are deferred.

**Conclusion:** QA is consuming messages and the player backlog was draining, but the
current evidence does not establish complete, replay-safe catalog ingestion. Keep intake
concurrency at one until failure handling and database coordination are repaired. Raising
`MaxConcurrentCalls` alone would expose additional races in shared services and legacy writes.

The subsequent [catalog integrity audit](catalog-integrity-audit.md) adds read-only QA
row counts, the parent-ID placeholder defect, online-discovery gaps and Junes' exact catalog
requirements. It found 6,500 ID-only child rows but no nonnull-parent orphans. QA's parent FK
is `NOT VALID`, which still checks new writes; child-only intake can fail when the parent is
absent. Use that evidence when prioritizing catalog repairs before increasing concurrency.

## Live QA observations

The existing Azure CLI sign-in supplied management-plane access; no connection string was
requested or exported. Data-plane peeking initially failed with `UnauthorizedAccessException`.
The owner approved a temporary **Azure Service Bus Data Receiver** assignment scoped only to
`alexandria-worker-qa`. Bounded SDK `PeekMessagesAsync` calls inspected metadata and numeric
command topics without acquiring locks, receiving, completing, abandoning, replaying or
publishing messages. Message bodies and application-supplied dead-letter descriptions were
not printed or retained. The exact temporary assignment was removed and its absence verified
at **23:14 Eastern**. Existing access assignments were preserved.

Namespace SKU was Basic, with duplicate detection, sessions and partitioning disabled on all
four queues. Dispatcher was running with Always On, one configured worker, and both
`Dispatcher__ServiceBusEnabled` and `Dispatcher__SchedulingEnabled` set to `true`.

Final management-plane snapshot at **23:14 Eastern, December 6**:

| Queue | Active | Dead-lettered | Maximum deliveries | Lock | Default TTL |
| --- | ---: | ---: | ---: | --- | --- |
| `eventreceivedqueue` | 0 | 5 | 3 | 5 minutes | 6 hours |
| `playerreceivedqueue` | 672 | 21 | 3 | 5 minutes | 4 days |
| `legendreceivedqueue` | 0 | 0 | 3 | 5 minutes | 8 hours |
| `commsdeliverablesqueue` | 0 | 4 | 1 | 5 minutes | 2 hours |

There were no scheduled messages. Player active messages fell from **1,668 to 672** during
the audit; all four dead-letter counts remained unchanged. This is an observation of the
running deployment, not a load test or a permanent queue baseline.

Azure Monitor totals for **December 6 22:04:43Z–December 7 04:04:43Z** (six hours):

| Queue | Incoming messages | Outgoing messages | CompleteMessage |
| --- | ---: | ---: | ---: |
| Event | 637 | 649 | 636 |
| Player | 22,330 | 20,577 | 20,546 |
| Comms | 30,613 | 30,613 | 30,612 |

The query used five-minute buckets, `Total` aggregation and `EntityName eq '*'` for
`IncomingMessages`, `OutgoingMessages`, `CompleteMessage` and `AbandonMessage`.
No AbandonMessage series was returned; that is not a verified zero-abandon guarantee.
Broker deliveries and completions do not prove that every intended catalog/child write
succeeded, and redelivery can prevent these totals from matching one-to-one.

Bounded peeks observed:

- Ten player backlog messages, all topic `203` (`IntakePlayersByTournament`), enqueued
  around **22:36:37 Eastern**. This was a head sample, not the whole backlog.
- Five event dead letters, all topic `103` (`IntakeEventsByLocation`), and 21 player dead
  letters, all topic `203`.
  Their application-provided reason text was suppressed; no specific root cause was
  established from that text. The event sample included entries dating to November 11.
- Four comms dead letters with broker reason `MaxDeliveryCountExceeded`. That queue permits
  only one delivery attempt; changing its retry policy or replaying entries needs a separate
  reviewed operation.

Peek delivery-count metadata was not used to infer processing attempts. No QA catalog
ingestion, queue configuration change, source activation or polling change was performed.

## Application Insights evidence and exact KQL

The intake component is **`sengoku-dispatcher`**. An initial query against Provider's
`sengoku-alexandria-qa` returned no matching intake rows. That result did not mean the
Dispatcher was idle. The discovery query was:

```kusto
customEvents
| where timestamp > ago(6h)
| where name == "Sengoku.Operation"
| extend Title=tostring(customDimensions.Title), Status=tostring(customDimensions.Status)
| where Title startswith "EventReceived." or Title startswith "PlayerReceived."
    or Title startswith "LegendReceived." or Title startswith "Schedule."
| summarize Count=count(), LastSeen=max(timestamp) by Title,Status
| order by Title asc,Status asc
```

The following query ran against **`sengoku-dispatcher`** around **23:13 Eastern**. It
restricts the result to final records and deduplicates by operation ID before aggregation:

```kusto
customEvents
| where timestamp > ago(6h)
| where name == "Sengoku.Operation"
| where tobool(customDimensions.IsFinal)
| extend OperationId=tostring(customDimensions.OperationId),
    Title=tostring(customDimensions.Title), Status=tostring(customDimensions.Status),
    DurationMs=todouble(customDimensions.DurationMs),
    FailedStages=tolong(customDimensions.FailedStageCount)
| where Title startswith "EventReceived." or Title startswith "PlayerReceived."
    or Title startswith "LegendReceived." or Title startswith "Schedule."
| summarize arg_max(timestamp, *) by OperationId
| summarize Count=count(), LastSeen=max(timestamp),
    P95DurationMs=percentile(DurationMs,95), FailedStagesTotal=sum(FailedStages)
    by Title,Status
| order by Title asc,Status asc
```

Observed exported final records:

| Operation | Succeeded | CompletedWithFailures | Failed |
| --- | ---: | ---: | ---: |
| `EventReceived.Process` | 98 | 1 | 0 |
| `PlayerReceived.Process` | 5,224 | 66 | 2 |
| `Schedule.EventIntake` | 2 | 0 | 0 |
| `Schedule.TournamentStandings` | 2 | 0 | 0 |

No matching Legend operation rows were returned. Player successful-operation p95 was about
1.30 seconds; event successful-operation p95 was about 10.06 seconds. These exported records
are not a complete broker ledger, and their rolling window differs from the fixed metric
window above. `CompletedWithFailures` needs business-stage reconciliation; it cannot be
counted as proof of complete intake or assigned a root cause from this aggregate alone.
See [operation logging](operation-logging.md#application-insights-queries) for inspecting
stage parts and correlating operation IDs without exposing private payloads. No new KQL
query for individual failure stages was run in this audit.

## Confirmed source gaps

1. **Catalog completion can be overstated.**
   [EventOperations](../SengokuDispatcher.Library/Workflows/Events/EventOperations.cs)
   commits tournament rows before publishing child player work. Some false send results are
   ignored, and exceptions can become normal zero/partial counts. The event consumer can
   then complete the message. Zero alone is not a universal failure: a complete empty scan
   and some no-entrant commands are legitimate successful no-ops. Outcomes must distinguish
   those cases from incomplete downloads, missing targeted parents and failed publication.
2. **Legacy database writes and message publication are not atomic.** The catalog path has
   no durable transaction/outbox joining the parent/child writes to all intended downstream
   commands. [AzureBusApiService](../SengokuDispatcher.Library/Services/Common/AzureBusApiService.cs)
   does not supply a stable workflow message ID. A crash can leave committed data without
   child work; retry can resend already-published children. Provider does have a working
   remote publisher through `AddDispatcherClient` and `/internal/messages`; its provisional
   disabled publisher is replaced during registration.
3. **Missing parent catalog rows are not reliably repaired.** `IntakeEventsByGameId` and
   `IntakeTournamentsByLinkId` process child tournament links without `ProcessEventData`.
   Standings/bootstrap paths can accept an existing child without checking its parent.
   This is a plausible explanation for missing Junes editions, not a verified cause of the
   TNS pilot's absence. Tournament `980392` is the parent ID for
   `LinkTournamentByEventIdCommand.EventLinkId`; `33945` is the game ID, not a child event ID.
   Inspect parent/game/date coverage and Junes projection before choosing normal QA intake.
4. **Legacy query and replay behavior need regression coverage.** State discovery can
   advance after an exhausted page; failure on the first page can retain an unbounded page
   count. Game-filter discovery reads a single page. Existing/cached address handling can
   construct empty address data and still insert it. Review private constraints before
   selecting atomic replay-safe upserts; do not assume they already prevent every duplicate.
5. **Settlement and retry decisions are unsafe.**
   [Event](../SengokuDispatcher.Library/Handlers/EventReceivedWorker.cs),
   [Player](../SengokuDispatcher.Library/Handlers/PlayerReceivedWorker.cs) and
   [Legend](../SengokuDispatcher.Library/Handlers/LegendReceivedWorker.cs) catch broad failures;
   most paths immediately dead-letter transient failures and cancellation. A failed or
   ambiguous `CompleteMessageAsync` is caught with processing errors and can trigger a
   contradictory second settlement attempt. Raw exception messages/stacks become DLQ
   metadata. Use deliberate error classes, safe reason codes and a separate settlement phase.
6. **More callbacks would share mutable dependencies.**
   [HostedServiceDriver](../SengokuDispatcher.API/HostedServiceDriver.cs) owns one DI scope
   for each worker lifetime. Factories resolve mutable workflow state and GraphQL clients
   from that scope. Per-message scopes are required before parallel callbacks; they do not
   replace database guards across messages, direct calls or replicas.
7. **Locks, shutdown and replica scheduling need coordination.** Event/Player manually renew
   locks indefinitely in addition to SDK renewal, while business calls do not propagate the
   processor cancellation token. Legend relies on the SDK's default five-minute maximum
   automatic-renewal window, distinct from the queue's lock duration. Startup or stop
   failures can miss disposal. Prefetch is two while callbacks are serial, so buffered locks
   can age before work starts. The scheduler prevents overlap only inside one process and
   runs jobs on every startup; multiple replicas can duplicate intake even at concurrency one.
   Legacy upserts also lack explicit source-version fencing against older captures.
8. **Readiness and current tests have narrower coverage.**
   [DispatcherReadiness](../SengokuDispatcher.Library/Services/Diagnostics/DispatcherReadiness.cs)
   proves queue peek connectivity, not processor progress. The local
   [MemoryBus](../tests/LocalEnvironment/MemoryBus.cs) ignores processor concurrency options,
   lacks AMQP lock/redelivery behavior, and exits its consumer loop after an exception.
   Existing green integrations do not certify retry/concurrency safety. Serializer stubs
   for update topics and the absent topic-204 mapping also need producer/consumer contract
   tests; no current tracked topic-204 producer was found, so this does not prove scheduled
   standings fail through that topic.

Bracket checkpoint/outbox code already has advisory locks, stable keys and transactional
completion. Preserve those protections; they do not automatically cover legacy catalog
intake or make the broker exactly-once. Recovery scans can still enqueue repeated resumes.

## Repair plan and safe concurrency gate

1. **Truthful processing and lifecycle, with concurrency still one.** Preserve valid empty
   work, reject incomplete downloads, propagate real failures, fix address reuse and define
   supported wire commands. Separate execution from settlement, classify terminal versus
   retryable failures, preserve cancellation, sanitize DLQ reasons, use one bounded renewal
   strategy, set prefetch to zero initially, and dispose a dependency scope per message.
2. **Durability and serialization across replicas.** Add a reviewed private migration for
   durable intake state/outbox, atomic replay-safe catalog changes, stale-writer fencing and
   shared scheduler/domain leases. Serialize work for the same parent/entity across queue
   consumers and direct/scheduled paths while allowing independent work to overlap. Keep
   transactions short and never hold them across upstream HTTP. Broker duplicate detection
   is optional additional protection, not a substitute for these guarantees.
3. **Prove failure and race behavior in isolation.** Reproduce second-child publication
   failure after commits, exhausted page two, existing/online address replay, child-without-
   parent repair, duplicate redelivery, old/new capture races, scheduler replica overlap,
   completion ambiguity, startup/stop failures and cancellation. Verify one settlement
   decision, no duplicate durable effects, fresh per-message scopes and bounded retries.
   Extend SDK doubles to exercise the actual worker callback; retain database integration.
4. **Measure a small controlled increase.** Only after those checks pass, make bounded
   per-queue settings available and trial player concurrency **1 to 2**, retaining event and
   legend at one and prefetch zero initially. Compare oldest message age, completed outcomes,
   failure/DLQ growth, lock loss, database contention, upstream 429s and measured durations.
   A growing error/lock-loss rate or degraded upstream/database behavior ends the trial.
   Account for replica count and shared Start.gg limits when selecting the next bound.

No worker/queue settings, retries, DLQ replay, polling or Service Bus code changed in this
pass. The repair migration, production-like failure tests and concurrency trial remain
future work, with separate deployment and live acceptance evidence required.

SDK semantics were checked against the pinned
[7.20.1 processor options](https://github.com/Azure/azure-sdk-for-net/blob/Azure.Messaging.ServiceBus_7.20.1/sdk/servicebus/Azure.Messaging.ServiceBus/src/Processor/ServiceBusProcessorOptions.cs),
[settlement guidance](https://learn.microsoft.com/en-us/azure/service-bus-messaging/message-transfers-locks-settlement),
[prefetch guidance](https://learn.microsoft.com/en-us/azure/service-bus-messaging/service-bus-prefetch),
and [processor shutdown](https://learn.microsoft.com/en-us/dotnet/api/azure.messaging.servicebus.servicebusprocessor.stopprocessingasync?view=azure-dotnet).
The SDK can abandon an unsettled callback that throws even when automatic completion is
disabled; application tests must account for that behavior as well as explicit settlement.
