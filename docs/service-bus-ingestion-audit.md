# Service Bus intake reliability and concurrency audit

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
