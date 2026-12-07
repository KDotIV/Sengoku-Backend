# Resumable bracket processing

## Current-round BracketRunner (December 2026)

The new snapshot API and `BracketRunnerService` support authenticated player/analyst generation and public reads. The frontend contract is in [registration-bracket-runner-integration.md](registration-bracket-runner-integration.md). Legacy checkpoint/Legend imports remain compatible and use the same corrected path builder.

Apply the private `database/migrations/003_bracket_runner_snapshots.sql` before deploying both hosts. SQL and reviewed producer tooling are distributed in the immutable private database artifact; use `scripts/Sync-LocalDatabaseArtifact.ps1` and `scripts/Sync-PrivateDatabaseTools.ps1` with the current reviewed pin. Trusted master CI downloads through its read-only package identity, while public PR checks receive no private assets. A legacy SQL-only ZIP does not supply the producer tools required by the trusted release/bootstrap safeguards. Follow [local-database-artifacts.md](local-database-artifacts.md) for artifact publication and pin updates. These are deployment prerequisites, not automatic QA/production migrations.

| Configuration key | Default | Accepted range |
| --- | --- | --- |
| `BracketRunner:ActiveMinutes` | 5 | 1–60 |
| `BracketRunner:PrestartMinutes` | 15 | 1–1440 |
| `BracketRunner:ManualSeconds` | 60 | 1–3600 |
| `BracketRunner:HistoryHours` | 6 | 1–24 |
| `BracketRunner:TimeoutSeconds` | 90 | 1–90 |

Missing/null settings use defaults; empty, malformed and out-of-range integers fail startup. Leases last the refresh timeout plus 30 seconds. `BracketSnapshotWorker` checks for due work every five seconds; it runs separately from legacy outbox delivery. A published final standing/DQ or completed event stops automatic checks. Manual force refresh can recheck terminal results after an organizer correction. Readiness requires a recent healthy snapshot worker cycle and the new SQL functions.

Controllers depend on application services, including the ownership checks for legacy processing operations. The snapshot repository owns parameterized database calls and delegates multi-step SQL to PostgreSQL functions. A container-owned keyed `NpgsqlDataSource` caps the dedicated pool at ten connections (or a lower configured maximum). Connections use `await using` and are returned before GraphQL work. No transaction or connection is held during a history download.

Watch identity is unique by game-event slug and Start.gg player ID. Manual requests lock the watch row briefly, enforce a shared cooldown, and claim an expiring UUID lease. Automatic requests use `FOR UPDATE SKIP LOCKED`. Completion checks lease ownership and expiry before atomically replacing the current snapshot; late results and late cleanup from an expired worker cannot change newer work. Successful refreshes retain the latest capture for each visited phase group. Failed downloads keep the previous snapshot and record a safe public error. The shared player-card cache has its own per-player lease and stale-writer checks. A concurrent cache miss waits briefly, then defers the snapshot instead of building competing results. Request cancellation/shutdown use bounded cleanup; abandoned work becomes claimable after lease expiry.

Both event and set pagination must finish, agree on totals and contain every unique record. Null/partial GraphQL responses, missing metadata, conflicting duplicate records, exhausted rate limits and bounded-page overflow fail the download. Completed feeder results narrow opponent candidates; loss transitions select the actual unfinished losers path; unassigned seeds do not become fake byes. Round robin includes every remaining scheduled match. Unsupported formats and team entrants are rejected. Snapshots are bounded to 256 distinct cards; collections are bounded to 500 pages and a per-refresh time budget. Exceeding a bound reports a failure and retains existing data, never a silently truncated successful result.

Round discovery uses the entrant's confirmed seeds, phase order and phase-group identity. It stays in a group with unfinished sets before considering a later published assignment. When a player finishes early, it reports `AwaitingNextRound` until the next seed/group is known; it does not require the entire prior pool to finish. Start time prefers the group's first-round time, then its scheduled time, wave time and event time. Waiting/unknown assignment states remain eligible for periodic checks.

The public GraphQL schema was read before implementing the new selections. All eight query documents were also validated on 2026-12-05 against a read-only introspection download from the live Start.gg API (no mutation). Relevant contracts:

| Schema contract | Implementation consequence |
| --- | --- |
| [Query](https://smashgg-schema.netlify.app/reference/query.doc.html), [Event](https://smashgg-schema.netlify.app/reference/event.doc) | Root IDs use `ID`; event selection uses a qualified slug; `userEntrant(userId: ID)` matches identity without gamerTag assumptions. |
| [Entrant](https://smashgg-schema.netlify.app/reference/entrant.doc), [Seed](https://smashgg-schema.netlify.app/reference/seed.doc), [Phase](https://smashgg-schema.netlify.app/reference/phase.doc), [PhaseGroup](https://smashgg-schema.netlify.app/reference/phasegroup.doc) | Confirmed entrant seeds supply pool assignment; `phaseOrder` supplies ordering; sets are paginated. Nullable assignments are not guessed. |
| [UserEventsPaginationFilter](https://smashgg-schema.netlify.app/reference/usereventspaginationfilter.doc), [Player](https://smashgg-schema.netlify.app/reference/player.doc) | User event history has no date-range filter; `recentStandings` is capped at 20. Download complete history and filter six calendar months locally. |
| [Standing](https://smashgg-schema.netlify.app/reference/standing.doc), [Image](https://smashgg-schema.netlify.app/reference/image.doc) | Placements use `isFinal` and `placement`; images live on the user and dimensions are floating-point. Missing public users/images are supported. |
| [EventEntrantPageQueryFilter](https://smashgg-schema.netlify.app/reference/evententrantpagequeryfilter.doc) | No player-ID filter exists. Lookup enumerates the complete event connection, matches stable IDs/current gamerTags, and preserves duplicate names. |

Regression coverage includes incomplete pagination/rate-limit exhaustion, incorrect path selection, completed feeders, round robin, unassigned seeds, six-month ranking/DQ/deduplication rules, nullable/private profiles, configuration bounds and service-layer ownership. PostgreSQL checks exercise concurrent manual/automatic claims, lease expiry, stale writers, card-cache races, small-pool connection reuse, last-good retention and actual phase progression. The local HTTPS integration harness also exercises sign-in/CSRF, analyst generation, public reading, event/name ambiguity, cooldown and the real automatic snapshot worker with synthetic Start.gg responses. Live schema validation does not substitute for a QA smoke check against an actual tournament before release.

## Legacy checkpoint imports

Onboarding now requires an authenticated session and CSRF header; status polling checks the session's local player ownership. See [account-authentication.md](account-authentication.md) for the frontend contract.

Apply `database/migrations/001_bracket_processing.sql` to the Alexandria database
before deploying the updated API and worker. There is no automatic schema creation.
Also apply `database/migrations/002_bracket_matchup_keys.sql` before deploying the
integer set-reference fix. It adds a mapping table and sequence; existing
`bracket_paths.set_ids` stays `integer[]` and existing set rows are preserved.
Both processes need access to the two new tables. Deploy both updated processes
together so that the worker recognizes the new resume command.

Use the existing `ServiceBusSettings:LegendReceivedQueue` and
`ServiceBusSettings:PlayerReceivedQueue`. No additional queue is required. Keep the
worker running: `BracketOutboxWorker` publishes committed commands and performs
recovery and cleanup. The API alone cannot progress pending operations.

`POST /api/players/OnboardBracketPathByBracketSlug` returns HTTP 202 when legends
are missing, with `Status = Pending`, `OperationId`, and a Location header pointing
to `GET /api/players/BracketProcessing/{operationId}`. Completion returns HTTP 200.
The status endpoint returns Pending, Completed, Failed, or Expired; unknown or
cleaned-up operation IDs return HTTP 404. Completed requests include the saved set
identifiers in `Successful`. A bracket with no opponents completes without inserting
an empty path. Singles brackets are supported; team entrants and incomplete/cyclic
bracket graphs are rejected instead of silently producing partial results.

The checkpoint records the original opponent snapshot, player card, metadata, and
finished matchup cards. Resumes query missing legends and build unfinished cards;
they do not refetch the bracket or traverse it again. Repeating the initial request
for the same tournament, bracket, and player reuses its operation, including its
terminal result, during retention. This deliberately freezes that request's bracket
snapshot. Refreshing changed live brackets or explicitly restarting an expired
operation is a separate future API capability.

Checkpoint changes and outgoing commands commit together in PostgreSQL. Final
matchup/path writes use that same transaction as checkpoint completion. Advisory
locks serialize requests/resumes across replicas. The publisher retries failed
sends with backoff. A crash after send but before marking an outbox row sent can
deliver duplicates; both onboarding and completion therefore tolerate replay.
MessageId is the outbox row ID; CorrelationId is the operation ID. Broker duplicate
detection is optional and is not needed for correctness.

Legends onboarding emits an immediate resume notification after persistence. A
fallback resume runs every two minutes while dependencies remain missing. If a
missing legend also lacks standings, tournament/player intake is requested. A
recovery sweep wakes stalled operations after five minutes if no outgoing commands
remain unsent, covering lost/dead-lettered resume messages. Operations expire after
24 hours; expired/completed operations stop scheduling intake. Checkpoints are
removed seven days after their expiration timestamp, and sent outbox rows are
removed after seven days. These fixed intervals live in the checkpoint model,
PlayerOperations, and BracketOutboxWorker.

Player queries treat HTTP 429 separately from ordinary failures: after three rate
limit responses on a page, they await the throttler cooldown, select a bearer not
yet exhausted for that page, and retry the same page with completed pages retained.
Each bearer gets three rate-limit attempts. An exhausted bearer pool stops the
invocation; other errors still stop after three attempts on the failed page.

Inspect `bracket_processing_checkpoints.status` and its JSON payload for progress;
inspect unsent `bracket_processing_outbox` rows (`attempts`, `last_error`,
`available_at`) for publish failures. Service Bus delivery failures still appear in
its dead-letter queues. The five-minute recovery sweep can retry pending operations
after fixing their underlying dependency without repeating bracket preparation.

Candidate matchup IDs have the format
`br:{bracketId}:{pathSetId}:{playerEntrantId}:{opponentEntrantId}`. These are synthetic
IDs for possible matchups, not upstream start.gg set IDs. Opponents that can appear
in multiple rounds get a separate card for each round.
These keys remain strings in checkpoints. During the final transaction,
`bracket_matchup_keys` assigns each key a stable integer used by `tournament_sets.id`
and `bracket_paths.set_ids`. The allocator uses the existing set identity/serial
sequence when present, otherwise the new fallback sequence, and skips occupied
legacy IDs. Mapping, set,
path, and checkpoint writes roll back together; sequence gaps after rollback are
normal. `Successful` contains the persisted integer IDs represented as strings.
Keep the mapping table as long as the associated sets/paths exist; it is not part
of temporary checkpoint cleanup. Existing version-1 checkpoints require no rewrite.

Run the regression executable:

```powershell
dotnet run --project tests/BracketWorkflow.Tests/BracketWorkflow.Tests.csproj
```

Append `-- --bracket-only` to run the bracket workflow and optional PostgreSQL
checks without the separate player-query retry checks.

The default checks use fake data services and a transaction-modeling in-memory
checkpoint store. PostgreSQL integration checks are opt-in: set
`BRACKET_TEST_POSTGRES` to a dedicated disposable test database connection string.
The runner creates its own randomly named schema, applies the migration there,
tests real transaction rollback/concurrency/idempotency, and removes that schema.
It never connects to application settings or sends Service Bus messages.
