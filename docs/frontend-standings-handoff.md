# Frontend handoff: published league standings

Prepared December 6, 2026 (America/New_York). Backend scoring is implemented and its
QA rollout is verified. Sengoku-Frontend can now replace its transitional result-row
aggregation with the published standings API. The frontend cutover itself has not been
implemented or deployed by this handoff. At final review, the Frontend checkout contained
concurrent uncommitted cutover work. The file plan below describes changes from the pinned
baseline; this handoff does not review or certify that concurrent implementation.

| Reviewed source | Revision and scope |
| --- | --- |
| Scoring acceptance runtime | [`99e7e06`](https://github.com/KDotIV/Sengoku-Backend/commit/99e7e064cfc6e0981689c5e324e324ea2e3a7b68): scoring implementation, matching Provider/Dispatcher deployment |
| Backend rollout record | [`875f2ba`](https://github.com/KDotIV/Sengoku-Backend/commit/875f2baa32b443c5042a2f513fb84049337a179a): verified rollout documentation; documentation-only commit did not redeploy hosts |
| Latest QA runtime | [`45034ae`](https://github.com/KDotIV/Sengoku-Backend/commit/45034ae4cdccaa7dbc0b67ef960e82fa1433fb98): subsequent VIP audit fix, matching Provider/Dispatcher readiness verified; standings contract unchanged |
| Frontend source | [`4b6351d`](https://github.com/KDotIV/Sengoku-FrontEnd/commit/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0), clean `main` at initial review: committed source still uses legacy result rows and client aggregation |

This implemented contract supersedes the proposals and Backend `190fa9b` observations
in Frontend's [batch-seven handoff][fe-proposal], [league read contracts][fe-reads] and
[integration context][fe-context]. The owning Backend specification is
[Authoritative league scoring](league-scoring.md); keep SQL and operational details there.
Database definitions remain private. The older proposal to commit migrations publicly
does not apply.

## Standings API and wire types

`GET /api/leagues/{leagueId}/standings` is public, requires no session or CSRF, and reads
committed storage only. It never requests recalculation. Send one positive league ID in
the route; there is no `topN` query parameter. In the existing Angular environment the
client URL is `${environment.apiUrl}/leagues/${leagueId}/standings` because `apiUrl`
already includes `/api`.

Add a separate aggregate DTO to `src/app/services/league.models.ts`; do not reinterpret
`LeagueRankingDto` result rows as this response. These are the current JSON members:

```typescript
export interface LeagueStandingsDto {
  leagueId: number;
  revision: number | null;
  calculatedAt: string | null;
  freshness: 'pending' | 'current';
  isBaseline: boolean;
  policy: {
    version: string;
    resultsPerPlayerPerGame: number;
    ranking: 'competition';
  };
  games: Array<{
    gameId: number | null;
    players: Array<{
      playerId: number;
      playerName: string;
      rank: number | null;
      currentScore: number;
      previousScore: number | null;
      scoreChange: number | null;
      scoringResultCount: number;
      countedTournamentIds: number[];
      lastResultUpdatedAt: string | null;
    }>;
  }>;
  leagueTotals: Array<{
    scope: 'wholeLeague';
    playerId: number;
    currentScore: number;
    previousScore: number | null;
    scoreChange: number | null;
  }>;
}
```

The source DTOs are in [LeaderboardResponse.cs](../SengokuProvider.Library/Models/Leagues/LeaderboardResponse.cs).
The server emits explicit nulls, zeroes and false values. Missing/malformed objects or
arrays are contract errors, not successful empty standings. Treat revision as server
metadata; never increment or infer it in the browser. Scores and deltas are signed
32-bit values. Negative and zero values are valid.

Current policy is `best-results-v1`: best three unique current results per
league/game/player, with competition ranks (`1, 1, 3`). Render `currentScore`, `rank`,
`scoringResultCount`, `scoreChange` and `countedTournamentIds` as returned. The server
handles canonical duplicates, corrections, tie-breaking and clearing removed results.
Remove the client rules that select the largest duplicate score or the newest result row.
Preserve server player order; a display sort must never recalculate ranks or deltas.

Use `policy.resultsPerPlayerPerGame` for policy copy instead of a hardcoded three.
`scoringResultCount` counts included results, not attendance. Per-game changes belong
to `games[].players[]`; `leagueTotals` is explicitly the whole-league compatibility sum
and must not supply game ranks or the game table's change column.

Use the existing game catalogue for nonnull IDs, retaining `Game <id>` for unknown
positive IDs. A null `gameId` is its own unassigned-game group, not zero or another game.
Parse `calculatedAt` and `lastResultUpdatedAt` as instants with the existing UTC helper.
The first is publication time; the second is included result-input time and can be null.
Neither replaces the separate league season calendar dates.

## UI states and refresh behavior

| API state | Required presentation |
| --- | --- |
| `revision: null`, `calculatedAt: null`, `freshness: "pending"`, empty arrays | No publication exists yet. Show awaiting publication, not a completed empty league or a fabricated zero total. |
| Nonnull revision, `freshness: "current"`, empty arrays | A valid published empty league. Show successful empty standings with publication metadata. |
| Nonnull revision, `freshness: "pending"` | Show the last complete published data, even when it is empty, with a pending-update indication. Do not hide it or recompute current source results. |
| Published `isBaseline: true` | Show baseline/previous change unavailable. Preserve null previous scores and deltas; do not label them zero or invent gains from legacy totals. |
| Published nonbaseline positive/zero/negative delta | Show the returned per-game change, including a genuine `0`. It compares committed publications, not necessarily yesterday or the latest tournament. |
| `currentScore: 0`, `scoringResultCount: 0`, `rank: null` | Retained cleared scope. Show it as unranked/cleared; do not convert it into a ranked zero-point player or drop its negative change. A real zero-point result with count greater than zero remains ranked. |
| 404 | League unavailable/not found; never fall back to the legacy result endpoint. |
| 400, 429, 503, other transport/server failure or malformed response | Preserve an explicit standings error/retry state distinct from successful empty/pending data. Never synthesize authoritative standings from cached result rows. |

The existing **Refresh standings** button must remain a GET-only reread. It does not
mean "recalculate". Dispatcher owns recalculation after source changes, with bounded
retry/backoff and last-good publications. Its ten-second polling interval is not a
completion guarantee; do not promise a refresh ETA or poll indefinitely.

Keep independent metadata/schedule/standings loading, errors and retries, the current
request timeout, route-change cancellation and component disposal. Any retained client
publication must be keyed to the selected league and visibly identified as last known;
never show another league's response after navigation.

The existing Admin command remains `PUT /api/leagues/UpdateLeaderboardStandingsLeague`
with `{"leagueIds":[404590]}`. It requires a server-authorized Admin session and CSRF.
No Admin recalculation UI is required for the public standings cutover. If separately
requested, reuse `UserService` protected writes, read back after an uncertain response,
and never automatically replay the command. The exact success envelope and
400/401/403/404/409/503 behavior are in [the API contract](league-scoring.md#http-contract).
No-op publication preserves revision, calculation time, deltas and history.

## Exact Frontend changes

All paths below are relative to Sengoku-Frontend at `4b6351d`; this handoff does not edit
that checkout.

| File | Change |
| --- | --- |
| [`src/app/services/league.models.ts`][fe-models] | Add the aggregate response/display types, preserving null game IDs, ranks, prior scores/deltas and timestamps. Retain legacy result DTOs only for remaining result-detail callers. |
| [`src/app/services/league.service.ts`][fe-service] | Add the single-league public standings GET and validate/map only presentation fields. Do not send `topN`, aggregate results, or fall back to `GetLeaderboardResultsByLeagueId`. Preserve schedule/catalogue/registration methods. |
| [`src/app/components/leaderboard/league-details/league-details.component.ts`][fe-details] | Replace `LeagueLoadState<LeaguePlayerRankingData[]>`, `queryPlayerRankings`, the `topN` constant and the `leagueRankings(...)` getter with one published response and its game groups. Keep route validation and cancellation. |
| [`src/app/components/leaderboard/league-rankings.ts`][fe-rankings] | Remove it from the standings calculation path. Delete unused aggregation/rank code, or reduce it to a presentation-only mapper with no sum, duplicate selection or rank calculation. |
| [`src/app/components/leaderboard/league-details/league-details.component.html`][fe-template] and its CSS | Bind server fields and state distinctions above. Rename the game-table "League change" column to a per-game change label; remove the old whole-league-change explanation. Add publication/freshness/baseline copy, null-rank handling and accessible narrow-screen presentation. |
| `src/app/services/league.service.spec.ts`, `league-rankings.spec.ts`, `league-details/league-details.component.spec.ts`, `league-load-state.spec.ts` | Replace aggregation expectations with authoritative-field preservation, response-state and request/lifecycle tests. Keep meaningful cancellation and independent-error coverage. |
| [`e2e/local/league-read-workflow.spec.ts`][fe-browser] | Switch intercepted URLs and response shapes to the new GET; replace the old whole-league `+12` expectation with actual publication semantics. Preserve separate real-API and synthetic-failure evidence. |
| `docs/current-integration-context.md`, `docs/league-read-contracts.md`, `docs/backend-handoff-gap-review.md`, `docs/batch-seven-backend-scoring-handoff.md`, `AGENTS.md` | Replace stale "backend unimplemented" claims with the delivered revision/contract. Mark frontend cutover complete only after its own implementation and acceptance. |

Search all `queryPlayerRankings`, `LeaguePlayerRankingData`, `leagueRankings`, legacy
endpoint and `topN` callers before removing types or helpers. The legacy read API remains
compatible for tournament-result views; it is not an aggregate fallback for this screen.

## Verified QA rollout

Provider origin: `https://sengoku-alexandria-qa.azurewebsites.net`. Both QA hosts were
verified on `99e7e064cfc6e0981689c5e324e324ea2e3a7b68`. The detailed operator record is
in [the rollout section](league-scoring.md#private-migration-backfill-and-rollout).

- Private migration 004 committed on QA PostgreSQL 16.15 at **20:53 Eastern, December 6**,
  with refresh disabled and runtime permissions/trigger checks passed.
- At **21:04 Eastern**, all **14 leagues** received revision-one baselines: **147
  player/game totals**, including eight empty leagues. Independent canonical totals,
  counts, tournament IDs, competition ranks, compatibility sums and null deltas passed.
  Repeat publication preserved the stored revision, timestamp, deltas and history.
- All 14 public standings responses matched persisted documents. All 14 legacy reads
  returned 200, with **386 result rows** matching the 147 totals. Reads left scoring
  storage unchanged. Anonymous Admin PUTs with missing, malformed and valid bodies
  returned 401 without side effects.
- Refresh was enabled at **21:14 Eastern**. Existing empty league `404590` moved from a
  deliberately queued pending token to current through the actual Dispatcher, without
  changing its baseline/revision/history/totals. Worker readiness passed; subsequent
  observations found all 14 leagues current with no refresh errors.
- An existing QA Admin then used the private Postman collection and CSRF to publish
  only `404590`: HTTP 200, revision 1, `isBaseline: true`, `noOp: true`, original timestamp.
  A final read-only database comparison confirmed unchanged publication fingerprints.

[Hosted CI](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47732253846),
[Provider deployment](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47732254380)
and [Dispatcher deployment](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47732254401)
all passed for that code revision. The Docker/private-artifact setup is available through
[local testing](local-testing.md) and [database artifacts](local-database-artifacts.md).

Useful read-only QA examples from that acceptance are `333404` (27 game/player rows),
`404438` (45 rows), and `404590` (empty). Counts are recorded observations, not permanent
test constants. No new standings QA calls were made to prepare this handoff. Both hosts
subsequently deployed `45034ae` for the separate [VIP human-audit acceptance](vip-admin-integration.md#human-audit-export-follow-up);
that deployment did not change scoring. The detailed scoring observations above remain
tied to `99e7e06`, rather than being represented as a second scoring acceptance run.

The historical backfill was a guarded database-operator call to the shared publisher;
the deployed Admin HTTP check covered one unchanged empty league. Corrections, removals,
rollback, source races and replica/backoff behavior passed isolated PostgreSQL/HTTP
integration tests, including PostgreSQL 16.15 compatibility. Those scenarios were not
replayed by editing QA's historical results. Frontend browser cutover, cross-origin
behavior of a new frontend build, production rollout and a fresh CodeQL scan are not
claimed by this evidence.

## Cutover and acceptance sequence

1. Implement the typed GET and presentation changes in Frontend, retaining the legacy
   API for other callers. Use the response's policy and metadata throughout the screen.
2. Add contract/component tests before browser acceptance. Include a response whose
   supplied score/rank/count/delta intentionally differs from any old client-derived
   expectation; the screen must display the server values without recomputation.
3. Use an already authorized isolated local fixture environment for real-API browser
   tests. Backend's `tests/LocalEnvironment/Program.cs` disables automatic scoring
   refresh. Its existing league-read fixture does not itself publish the new aggregates:
   explicitly publish disposable leagues `900023`/`900024` through the local Admin/CSRF
   command during test setup, or coordinate that setup with the Backend owner. Expect
   baseline null deltas after the initial publication; never seed old `+12` changes as
   authoritative history. Do not wait for the disabled worker or point local harnesses
   at QA. Snapshot mode and deterministic fixture mode are different datasets.
4. Run the relevant Frontend checks using its supported Node version:

   ```powershell
   npm run test:unit
   npx tsc -p e2e/tsconfig.json
   npm run build
   npm run test:e2e:local -- e2e/local/league-read-workflow.spec.ts
   ```

5. Verify the new frontend against the deployed QA GET using a populated league and
   a published empty league. Inspect network traffic: page load, retry and **Refresh
   standings** must use the new GET, never a publication PUT or legacy scoring fallback.
   Do not create accounts, modify results, or trigger other local-workflow writes in QA
   as part of that read-only check. Coordinate any additional deployed mutation scenario
   with the Backend operator instead.
6. Record the Frontend commit/deployment, actual QA code revision, observed responses
   and browser results; update its backlog/docs. Only then mark the frontend cutover
   complete. Keep Backend and Frontend evidence distinct.

The Frontend acceptance matrix must cover: multi-game and unassigned-game groups;
ties, ranked zeroes and negative scores; baseline nulls versus a real zero change;
unpublished versus published-empty versus pending-with-last-publication states;
cleared unranked rows; null timestamps; no-op metadata stability; malformed-response
errors; 404/429/503 and retry; rapid route reuse/cancellation; independent schedule errors;
and desktop/mobile/keyboard table access. Use isolated fixtures or explicit intercepted
responses for cases absent from QA, and label that evidence accordingly.

This handoff changes documentation only. Source references, local links and whitespace
were checked; it does not rerun the earlier runtime suites or certify a frontend build.

[fe-proposal]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/docs/batch-seven-backend-scoring-handoff.md
[fe-reads]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/docs/league-read-contracts.md
[fe-context]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/docs/current-integration-context.md
[fe-models]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/src/app/services/league.models.ts
[fe-service]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/src/app/services/league.service.ts
[fe-details]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/src/app/components/leaderboard/league-details/league-details.component.ts
[fe-rankings]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/src/app/components/leaderboard/league-rankings.ts
[fe-template]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/src/app/components/leaderboard/league-details/league-details.component.html
[fe-browser]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/4b6351ddcc9937fb7597f8b6ea5f511cdb9147e0/e2e/local/league-read-workflow.spec.ts
