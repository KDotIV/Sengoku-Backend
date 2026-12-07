# Authoritative league scoring

Implemented from the Frontend batch-seven handoff. The frontend cutover and deployment
are separate work: the existing result-row endpoint remains available. New clients must
render the published server totals, ranks, counts and deltas without recomputing them or
falling back to local scoring when the request fails.
Use the [Frontend cutover handoff](frontend-standings-handoff.md) for wire types, exact
client files, state presentation, local test setup and the verified QA rollout evidence.

## Policy and publication

`best-results-v1` selects the best three unique current tournament results for each
`(leagueId, gameId, playerId)`. Membership and tournament-to-league links determine
eligibility. Registration flags, league dates and `standings.active` do not filter historical
results. Different games never share a rank; an unknown game is a separate `gameId: null`
group. Equal result points are ordered by tournament ID ascending. Players have competition
ranks (`1, 1, 3`) by total, with player ID determining display order within a tie.

Zero and negative points are retained. Totals, changes and compatibility sums must fit signed
32-bit integers; overflow rejects the entire publication. `scoringResultCount` is the number
of counted tournaments (0–3), not attendance. A genuine zero-point result is ranked. A
previously scored scope with no remaining results is retained with total zero, count zero
and null rank. A member who has never scored has no ranked row.

The source has no trustworthy upstream revision across different entrant IDs. Equivalent
duplicates collapse; conflicting distinct entrant rows without an explicit current selection
reject publication, regardless of database update order, timestamps or intake batch order.
The migration records relevant scoring changes for freshness; these tokens do not establish
authority among conflicting entrants. A single current row, or an explicitly selected row,
can be corrected downward automatically. Selecting the largest historical score is never
the conflict-resolution rule. Polling timestamps alone do not change the scoring input.
Resolve conflicting source records before requesting another publication.
Deleting or moving the established current result records its removal so an older duplicate
cannot silently become current again; a later reviewed operator selection can establish a new result.
For a reviewed legacy conflict, the migration provides the operator-only
`league_scoring_select_current_result(playerId, tournamentId, entrantId)` helper. It validates
that the selected row belongs to that scope and can select a lower score without editing
points temporarily. Repeating the same selection is a no-op. It has no HTTP endpoint and
PUBLIC execute permission is revoked; use the migration owner or an explicitly authorized
database operator, then request normal publication.

The first publication for a league is a repair baseline: `isBaseline: true`, with null
previous scores and deltas. Legacy `player_leagues` totals are not trusted as a historical
baseline. Later revisions compare against the preceding committed publication; a newly
scored scope then has previous zero. An initial empty publication can establish that trusted
zero baseline before results arrive.

Identical source inputs and policy are a no-op: revision, calculation time, previous scores
and deltas are preserved. A changed input outside the best three still creates a new
revision, even when its delta is zero. Result corrections, removals, game changes,
membership/link changes and policy changes participate in publication freshness.

Publication locks requested leagues in sorted order and commits all requested leagues
together. A failure leaves their previous complete publications intact. Each publication
retains source evidence and its selected tournament IDs. `calculatedAt` is a UTC instant;
`lastResultUpdatedAt` describes included scoring input and can be null.

`player_leagues.current_score` is retained only as a whole-league compatibility sum of that
player's per-game best-three totals, including the unassigned game. Its change compares
whole-league totals. During a repair baseline its nonnullable legacy change is zero; the
new response's null change is authoritative. Do not use compatibility totals for game ranks.

## HTTP contract

`GET /api/leagues/{leagueId}/standings` is public and reads committed storage only. It accepts
no scoring limit and never starts a recalculation. It returns one coherent revision:

```json
{
  "leagueId": 900023,
  "revision": 7,
  "calculatedAt": "2026-12-06T20:00:00Z",
  "freshness": "current",
  "isBaseline": false,
  "policy": { "version": "best-results-v1", "resultsPerPlayerPerGame": 3, "ranking": "competition" },
  "games": [{ "gameId": 33945, "players": [{
    "playerId": 900601, "playerName": "Local Ace", "rank": 1,
    "currentScore": 210, "previousScore": 180, "scoreChange": 30,
    "scoringResultCount": 3, "countedTournamentIds": [900611, 900612, 900613],
    "lastResultUpdatedAt": "2026-12-06T15:00:00Z"
  }] }],
  "leagueTotals": [{ "scope": "wholeLeague", "playerId": 900601,
    "currentScore": 910, "previousScore": 830, "scoreChange": 80 }]
}
```

The example omits the other game's row. Preserve explicit zero/false/null fields.

| State | Response |
| --- | --- |
| No publication yet | 200; null revision/time, `freshness: "pending"`, empty games/totals |
| Successfully published empty league | 200; committed revision/time, `freshness: "current"`, empty games/totals |
| Source changed since publication | 200; `freshness: "pending"`, last committed revision and complete data retained |
| Baseline | 200; `isBaseline: true`, null previous scores/deltas in both collections |
| Results removed after publication | 200; retained cleared row, zero score/count, null rank, negative change where applicable |
| Missing league | 404 |

`PUT /api/leagues/UpdateLeaderboardStandingsLeague` keeps the existing command envelope:

```json
{ "leagueIds": [900023, 900024] }
```

The caller requires a valid authenticated account, server-derived Admin role and CSRF token.
Authorization validates the trusted account identity before body validation. Nonempty positive
IDs are required; duplicates are deduplicated. Client totals, ranks, deltas or `topN` never
control publication. Success is returned only after commit:

```json
{
  "successfulPayers": [900601],
  "failedPlayers": [],
  "message": "League standings published.",
  "publications": [{
    "leagueId": 900023, "revision": 7, "calculatedAt": "2026-12-06T20:00:00Z",
    "isBaseline": false, "noOp": false,
    "players": [{ "leagueId": 900023, "gameId": 33945, "playerId": 900601 }]
  }]
}
```

The misspelled `successfulPayers` property is retained for compatibility and contains actual,
deduplicated player IDs. `publications[].players` identifies league/game/player scopes.
No-op outcomes set `noOp: true`; success messages are descriptive, not status identifiers.
This operation sends no Discord messages. No partial-success response is emitted.

| Status | Meaning |
| --- | --- |
| 400 | Missing/null/empty/nonpositive IDs, invalid body or invalid CSRF |
| 401 | Anonymous caller |
| 403 | Missing Admin role or malformed authenticated account identity |
| 404 | At least one requested league does not exist; nothing published |
| 409 | Ambiguous current source results or numeric overflow; previous publication retained |
| 503 | Transient dependency failure or exhausted serialization/deadlock retries |
| 500 | Unexpected failure; safe response, diagnostic exception in server logs |

Cancellation propagates. Only PostgreSQL serialization/deadlock errors retry inside the
transactional service, at most three attempts. Lost commit acknowledgements are not retried
there; inspect the published result, then repeat the explicit request if needed. Its fingerprint
and no-op semantics preserve an already committed delta.

The legacy `GetLeaderboardResultsByLeagueId` response remains an array of tournament-result
rows with its existing `topN` parameter. It is not an aggregate standings response.
Its private read function now resolves canonical duplicates before best-N selection and
uses the same stable tournament-ID tie order; its array shape remains unchanged.
`GetCurrentLeaderBoardResults` remains a library compatibility projection of membership
totals; it now reads actual aggregate columns and is not used to calculate publications.

## Backend refresh

Private database triggers mark affected leagues pending when scoring inputs change, including
result corrections/deletions, membership, tournament links and game attribution. Writes that
race a publication remain visibly pending after it commits. The Dispatcher
`LeagueScoringWorker` checks at most 25 pending leagues every ten seconds and publishes
each independently through the same service used by Admin PUT. Replicas serialize through
database locks; a repeat is a no-op. Public GET does not claim work or clear pending state.
Background publication rechecks source version, due time and retry eligibility under that
lock. A failed calculation rolls back its writes and records deferral before releasing the
lock, so another replica with an old pending list cannot bypass backoff or retry limits.
The Admin operation remains an explicit repair path even after automatic attempts stop.

Automatic transient failures use database-backed exponential backoff, capped at fifteen
minutes and five attempts. Conflicts, overflow and unexpected failures wait for corrected
source data or an explicit Admin repair. New inputs reset retry eligibility. Failure deferral
is fenced by source version so an old failure cannot suppress newer work or a completed
publication. Last committed data remains available with pending freshness.
When changing policy through a later migration, mark affected leagues dirty to reset terminal
failure state and fence failures from the previous policy. The policy version alone does not
authorize an unbounded retry of a league whose source still conflicts.

`LeagueScoring:RefreshEnabled` defaults to true in Dispatcher. Set it to false during staged
rollout or deterministic tests. Provider never starts the worker. Dispatcher readiness checks
the required scoring functions and, when refresh is enabled, worker health.

## Private migration, backfill and rollout

The required migration is **`database/migrations/004_league_scoring.sql`**. Database definitions
remain ignored/private under [the fixture process](local-testing.md#private-database-fixtures),
overriding the older frontend proposal to commit SQL publicly. The tracked fixture exporter
includes it. The pinned private database artifact `1.0.0-qa.20261206.1` includes migration 004;
library NuGet publication does not distribute it, and neither package process applies it to QA.

1. Inspect the target's actual schema, grants and ingestion behavior before release. The
   recovered historical fixtures and sanitized QA snapshot passed local compatibility checks;
   these do not establish the deployed runtime identity's permissions or rollout acceptance.
2. Disable automatic scoring refresh for coordinated rollout. Apply migration 004 and any
   required runtime grants in one transaction, with bounded lock/statement timeouts and
   permission checks before commit. If grants cannot be included atomically, pause ingestion
   and membership writers until both migration and grants are verified: triggers need their
   privileges even while refresh is disabled. Preserve the reviewed migration body and verify
   its checksum before replacing only its outer transaction boundaries. It preserves
   membership keys and existing result consumers and is repeatable.
3. Deploy matching Provider/Dispatcher revisions with their existing Data Protection identity
   and keys. Verify readiness and that public pending reads remain side-effect free.
4. Resolve ambiguous source duplicates and use Admin PUT to publish requested historical
   leagues as baselines. Do not seed previous scores from legacy totals or invent gains.
   Inspect per-game stored/API totals, compatibility sums, counted IDs and null baseline deltas.
5. Enable background refresh and verify a controlled correction/removal, pending-to-current
   transition, no-op retry and replica behavior. Confirm readiness and logs.
6. Switch the frontend to the new endpoint only after that acceptance. Remove browser sums,
   ranks and hardcoded limits; handle pending publications, baseline nulls and cleared rows.

All functions use invoker permissions; target default privileges are not assumed. The combined
Provider/Dispatcher runtime role needs schema USAGE; SELECT/INSERT/UPDATE on
`league_scoring_state`, `league_scoring_totals`, `league_scoring_result_heads`; INSERT/SELECT
on `league_scoring_publications`; and database
TEMP permission for publication work. Retain source-table SELECT, ingestion writes, and UPDATE
of membership `current_score`, `score_change`, `last_updated`. Grant EXECUTE on the ordinary
scoring functions and trigger dependencies listed in the private migration's grant contract.
Restrict these grants to the actual runtime identity; do not grant new table rights to PUBLIC
or turn the functions into security-definer functions. The operator repair helper is separate.
Inspect its ACL and revoke any runtime grants inherited from target default privileges; the
migration's PUBLIC revocation alone cannot remove such role-specific defaults.
Verify reads, source intake and publication using the runtime identity before reopening writers.

The December 6 QA preflight found PostgreSQL **16.15** and the same `sengoku_admin` database
owner used by both hosts. Exact migration 004 and the guarded transaction wrapper passed on
a local PostgreSQL 16.15 restore of the captured schema, including a non-superuser owner.
That existing owner already has the required privileges; redundant grants are unnecessary.
It also retains owner access to the operator repair helper. PUBLIC revocation and the absence
of an HTTP repair route do not isolate that helper from the shared database owner identity.
Separating runtime and migration identities would be a distinct credentials/permissions change.

Migration 004 was applied atomically to QA on December 6, 2026 at 20:53 Eastern, with
Dispatcher refresh explicitly disabled. The server acknowledged the commit after all
table/function/trigger, owner and privilege checks passed. Migration SHA-256:
`855f393a252b2a5db25ff460ff6f9790a82c94fd8fc7427a3240e6aa96236dcf`.
No baseline is created by the migration itself. Both QA hosts subsequently deployed
`99e7e064cfc6e0981689c5e324e324ea2e3a7b68` and passed readiness. At 21:04 Eastern,
the guarded operator called the same database publisher used by Admin PUT, using the
verified runtime owner identity: all 14 historical leagues committed revision-one baselines,
including eight empty leagues, with 147 player/game totals. Canonical best-three sums,
ranks, counted tournaments, compatibility totals and null baseline deltas passed. A second
call was a no-op, preserving revisions, timestamps, deltas and history. All 14 public
standings reads matched persisted documents and left publication/compatibility storage
unchanged. This operator acceptance does not exercise a deployed browser Admin session
or CSRF token. Production and the frontend are outside this QA rollout.

All 14 deployed legacy reads also returned 200: their 386 canonical tournament-result
rows matched the 147 stored game totals, counts and selected IDs. Anonymous Admin PUTs
with missing, malformed and valid bodies returned 401 before body validation and left
scoring state, publication history, totals and compatibility rows unchanged.

Dispatcher refresh was enabled at 21:14 Eastern after those checks passed. A guarded
canary queued one dirty source token for existing empty league `404590`, without editing
membership, tournament links or results. While refresh was disabled, public GET reported
pending and did not process it. The enabled Dispatcher subsequently consumed the token:
the league returned to current while revision one, baseline flag, calculation time,
publication history, totals and source-input fingerprints stayed unchanged. Authenticated
Dispatcher readiness explicitly reported a healthy scoring worker on `99e7e06`.
Controlled correction/removal and replica races passed isolated integration tests; this
QA canary establishes deployed no-op refresh, not those additional scenarios.

The existing QA Admin subsequently signed in through the private Postman collection. Its
CSRF-protected `PUT /api/leagues/UpdateLeaderboardStandingsLeague` with
`{"leagueIds":[404590]}` returned HTTP 200, revision one, `isBaseline: true`, `noOp: true`,
the original calculation time and no player rows. This is deployed positive Admin-session/
CSRF acceptance for that single unchanged empty league; the 14-league historical backfill
remains separately evidenced through the guarded database operator. Temporary Postman
write permission and league selection were reset, and the request URL edit was discarded.
A final read-only database comparison confirmed the original publication, state, source,
membership and totals fingerprints still matched the canary receipt.

## Verification

The focused scoring suite uses disposable PostgreSQL, a minimal synthetic source schema,
the actual private migration and production service/controller/middleware. It is wired into
the existing AccountAuthentication harness; the full local workflow additionally loads the
migration. Run with PowerShell 7.4+ and the pinned SDK:

```powershell
dotnet build SengokuProvider.API/SengokuProvider.API.sln -m:1 --configuration Release
pwsh ./tests/Run-RegressionTests.ps1 -Configuration Release
dotnet run --project tests/AccountAuthentication.Tests --configuration Release --no-build -- --league-scoring-only .local-e2e/scoring/settings.json
```

The focused settings must point only at a disposable loopback `sengoku_local*` database.
With the complete private bundle, also run the standard isolated PostgreSQL/HTTPS workflow
from [local testing](local-testing.md). Runtime tests are separate from CodeQL and deployment
acceptance. See the [Postman collection](../postman/README.md) for protected publication and
public standings requests.

December 6, 2026 local verification passed: Release solution build; all six regression
harnesses' available checks plus 48 release-automation checks; the focused PostgreSQL 18
scoring suite; HTTP security boundaries; 17 Postman checks; and private package/clean-consumer
verification. Review fixes were covered by focused reruns, including six concurrent refresh
callers, transaction rollback/source races, conservative duplicate handling and repeated
migration application. Existing nullable warnings remain outside the changed scoring code.

After private SQL recovery on December 6, the complete `Run-LocalTests.ps1 -DatabaseRuntime
Docker -Configuration Release -NoBuild` workflow passed with the scoring changes present:
all six harnesses, private PostgreSQL checks and production HTTPS cookie/session/CSRF and
ownership workflows. The published sanitized QA snapshot separately passed 26 local checks,
including migration 004, both hosts' readiness, synthetic Admin login, standings reads,
preserved source data and persistence across restarts. The source archive stayed unchanged.
These runs are local acceptance evidence; the QA rollout is recorded separately above.
No fresh CodeQL scan is claimed.

The QA-shaped publication rehearsal subsequently passed 433 assertions: all 14 leagues
published, 147 player/game totals matched 386 legacy result rows, all public/legacy reads
worked, and repeat publication preserved revisions, deltas, timestamps and history. Eight
leagues had no linked results and correctly published empty baselines. No conflicting source
rows were repaired. PostgreSQL 16.15 focused scoring/HTTP and guarded-wrapper checks also passed;
the normal Docker scaffold remains PostgreSQL 18.

[Hosted CI for the scoring commit](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47732253846)
also passed both public and private jobs, including the full PostgreSQL/HTTPS workflow,
focused scoring regressions, six harnesses, Docker/artifact safeguards and clean package
consumers. The matching [Provider deployment](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47732254380)
and [Dispatcher deployment](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47732254401)
passed their own readiness checks.
