# Registration and bracket runner: backend completion and frontend handoff

Updated 2026-12-05. All URLs below include `/api`. The current-round contract below supersedes the legacy bracket import instructions for the new BracketRunner UI. The account and legacy import material remains for compatibility; do not rebuild account flows already present in the frontend. Frontend application code was not changed in this backend work.

## Current-round snapshots: frontend implementation handoff

Use the same experience for a player and an analyst/commentator. Generation and refresh require a signed-in Sengoku account and CSRF; they do not require ownership of the selected Start.gg player or a verified OAuth link. Local account/player IDs are never used as Start.gg player IDs. Reading an existing snapshot is public.

| Action | API | Authentication |
| --- | --- | --- |
| Select a game event | `POST /api/players/BracketRunner/Lookup` with `{ "tournamentSlug": "tournament/example" }` | Session + CSRF |
| Find a player in that event | Same route with `{ "tournamentSlug": "tournament/example/event/singles", "playerName": "Example" }`; `startggPlayerId` can replace the name | Session + CSRF |
| Generate or retrieve | `POST /api/players/BracketRunner/Snapshots` with `{ "eventSlug": "tournament/example/event/singles", "startggPlayerId": 123, "forceRefresh": false }` | Session + CSRF |
| Force a new current-round snapshot | Same route/body with `forceRefresh: true` | Session + CSRF |
| Read and poll | `GET /api/players/BracketRunner/Snapshots/{watchId}` | Public; never triggers upstream calls |

Lookup returns `{ events: [], players: [] }`. Event choices contain `eventId`, `eventSlug`, `name`, `game`. Player choices contain `startggPlayerId`, `entrantId`, `gamerTag`. Require the user to select a game event when multiple singles events exist. GamerTags are not unique: preserve all returned matches and use the selected Start.gg ID. Name matching is exact and case-insensitive against current gamerTags; supplying an ID avoids name ambiguity. Empty matches are an empty state. Full Start.gg URLs and parent tournament slugs are accepted by lookup; snapshot creation requires a game event slug/URL.

Generation returns a `BracketWatchResult`:

```ts
interface BracketWatchResult {
  watchId: string; // stable share URL identity for one event + Start.gg player
  outcome: 'Cached' | 'Refreshing' | 'Cooldown';
  lastCheckedAt: string | null;
  nextCheckAt: string | null;
  refreshAllowedAt: string | null;
  lastError: string | null;
  snapshot: BracketSnapshot | null;
  rounds: BracketSnapshot[]; // latest successful capture per visited pool
}
interface BracketSnapshot {
  snapshotId: string; watchId: string;
  eventId: number; eventSlug: string; eventName: string;
  startggPlayerId: number; entrantId: number;
  phaseId: number | null; phaseGroupId: number | null;
  phaseName: string | null; poolName: string | null;
  bracketType: string | null;
  startTime: string | null; capturedAt: string;
  state: 'AwaitingAssignment' | 'AwaitingSeeding' | 'Scheduled' | 'Active'
       | 'AwaitingNextRound' | 'Completed' | 'Eliminated' | 'Disqualified';
  path: Array<{
    entrantId: number; playerLink: number; gamerTag: string;
    pathStep: number | null; pathSetId: string;
    pathSetIdentifier: string; sourceSetIdentifier: string;
  }>;
  players: BracketPlayerCard[]; // selected player plus every distinct path opponent
}
interface BracketPlayerCard {
  startggPlayerId: number; gamerTag: string; profileImageUrl: string | null;
  asOf: string; windowStart: string;
  historyStatus: 'Complete' | 'Unavailable';
  topGames: Array<{ gameId: number; name: string; enteredEvents: number }>;
  bestPlacements: Array<{
    tournamentId: number; tournamentName: string;
    eventId: number; eventSlug: string; eventName: string;
    gameId: number; gameName: string;
    placement: number; entrants: number; startTime: string;
  }>;
}
```

Use `watchId` for sharing/polling, `phaseGroupId` for pool grouping, and `snapshotId`/`capturedAt` to notice a refreshed capture. Bind a path entry to its card through `playerLink === startggPlayerId`. Entries with the same `pathStep` are alternative candidates, not sequential confirmed opponents. The same player can appear at multiple steps; reuse their card data. Round robin includes each remaining scheduled match. Single/double elimination and singles round robin are supported; other formats and team entrants are explicitly rejected.

Display `phaseName` + `poolName` prominently. A tournament round means this pool/phase group, not an individual set and not the entire tournament. In double elimination, show the current win-through path; after a confirmed loss, the next refresh selects the losers path. Do not draw both hypothetical branches. `AwaitingNextRound` means the player has finished this pool but no next assignment is confirmed; do not draw a speculative next pool. The worker keeps checking and switches only when the entrant's published seeds confirm the next group. `AwaitingSeeding` covers an assigned pool without published player sets; an unresolved opponent seed retains the last good snapshot and retries. Completed/eliminated/disqualified runs stop automatic checks. Empty paths are valid in waiting and finished states.

Present a “Snapshot captured …” timestamp separately from the bracket start time. Automatic checks default to five minutes while active and 15 minutes before the scheduled start. `nextCheckAt` is the earliest due time, not a guaranteed delivery deadline. Manual refresh defaults to a one-minute shared cooldown for that event/player, including requests from other signed-in viewers. Refresh fetches current assignment and sets; player history has a separate six-hour cache, so retain its `asOf` label.

HTTP 202 means another refresh owns the watch: retain the last snapshot and poll the public GET without overlapping requests. HTTP 429 from the shared refresh cooldown includes `Retry-After`, `refreshAllowedAt`, and the current result; a general request rate limit can also return 429 without that body. HTTP 503 on an initial failed capture can include a watch ID and `lastError`; retain it for polling/retry. A later failed refresh returns the previous good snapshot with `lastError`: show a stale-data message without clearing cards. HTTP 401 requires sign-in; CSRF failures are 400. Stop polling on navigation; a 404 read means the watch is unavailable. Do not automatically repeat a force POST after an ambiguous network failure—read the watch first.

For the supplied visual reference, each vertical player card needs only the public profile image, gamerTag, up to three games and up to five placement rows. Use a neutral avatar when the image is missing or fails to load. Keep names/tournament labels readable and provide ordinary text links to Start.gg events. No HP/MP, level, weapon stats, or inferred skill score is supplied. Use responsive layouts and accessible text labels for placement and field size.

Top games count entered singles events in the preceding six calendar months (UTC), not playtime or sets. DQs are excluded from both games and placements. Placements require a final positive standing, rank by lowest placement, then largest field, then newest event, and use each parent tournament once across games. Future and older events are excluded. Return fewer than three/five when appropriate; do not pad with repeated tournaments. A missing public Start.gg user has `historyStatus: Unavailable`; distinguish this from a public profile with no qualifying results.

Frontend acceptance checks: duplicate gamerTag choices; multiple game events; missing avatar/private profile; fewer than five results; alternative opponents in one step; player finishes before pool completes; delayed next assignment; manual cooldown; a failed refresh retaining the old snapshot; anonymous sharing; expired session/CSRF; and recovery after navigating away during a refresh.

## Backend deployment prerequisite

Apply the private, repeatable `database/migrations/003_bracket_runner_snapshots.sql` before deploying Provider and Dispatcher together. Regenerate/import the private fixture bundle for CI. The migration adds isolated watch/snapshot/card-cache tables and functions; it does not replace legacy bracket paths or Azure key storage. No new Service Bus queue is needed. `BracketSnapshotWorker` performs automatic checks independently of outbox publishing. Readiness now checks this worker and the snapshot SQL functions. See [bracket-processing.md](bracket-processing.md) for configuration, concurrency and validation details.

## Comparison with the original gap report

| Requirement | Before | Implemented backend behavior |
| --- | --- | --- |
| Registration identity | Text message; no usable local identity | JSON `userId`, `playerId`, `response`; atomic local player/account creation; passwords hashed |
| Login and current account | No authentication | Backend-owned, revocable eight-hour sessions; Login, Session, Logout and CSRF endpoints |
| Start.gg ownership | Public preview and internal slug-based persistence only | Session-bound OAuth authorization-code flow; links only `currentUser`; verified timestamp and provider subject |
| Existing imported player | New account's placeholder could conflict with imported history | Verified identity adopts the exact unowned imported player; preserves history; conflicting ownership returns 409 |
| Preview IDs | External ID sometimes occupied local `playerId` | `playerId` is local or 0; nullable `localPlayerId`; separate `startggPlayerId`; preview remains unverified |
| Multiple tournaments/pools | Rows collapsed by player | Groups by local player + stable `bracketPathId`; both singular/plural ID routes return arrays of all paths |
| Standings and entrants | Repeated or synthesized data | Actual latest stored standing and entrant identity; empty results when no standing exists |
| Empty path | Completed without saving anything | Persists and returns the path with an empty `entrantSetCards` array |
| Overview response | Computed cards discarded | `GetTournamentCardsByPlayerIDs` returns its result body |
| Schedule/order | Missing metadata | Nullable `startTime`, `endTime`, `lifecycle`; ordered candidate `pathStep`/`pathSetId`; `matchStatus: Candidate` |
| Tournament bootstrap | Event had to exist already | API verifies phase/bracket/event ownership against Start.gg and imports missing tournament metadata |
| Requesting player's Legend | Only opponents considered | Checkpoint waits for the requesting player's Legend too; worker creates Legends even with no historical standings |
| Read Legend | No focused player read | Public `GET /api/players/GetLegendByPlayerId?playerId=...` returns an array; `placements` are placement values, not standing IDs |
| Terminal operation retry | Same request stayed failed/expired | Owner-only, CSRF-protected `POST /api/players/BracketProcessing/{operationId}/Retry` reopens the saved snapshot |
| Public lookup | Local IDs required | Anonymous player-name and game-event-slug searches described below |

Existing background checkpoint/outbox processing and frontend polling remain in use. Import still requires the player to be an entrant in a singles bracket. Team entrants and incomplete feeder-set graphs are rejected explicitly.

## Legacy import and account integration reference

The account and import flows below are already implemented in the reviewed frontend
(`813cb93`, December 6 context review). Preserve them rather than treating this list as a
new implementation backlog. They describe the legacy import workflow, not the current
saved-watch generation contract above. See [current context](current-context.md) for open
matchup-context work and completed-run acceptance evidence.

1. Add real login/logout/account restoration. All account requests use `withCredentials: true` / `credentials: 'include'`. Fetch `GET /api/user/Csrf`, retain `requestToken` in memory, and include `X-CSRF-TOKEN` on protected POSTs. Fetch a new CSRF token after login/logout. Never store passwords or session cookies in browser storage.
2. Change registration from text to JSON. `POST /api/user/CreateUser` accepts `userName`, `email`, `password` (existing topic 401 may remain). Password length is 12–1024. Response contains local IDs, but registration does not log in. Call `POST /api/user/Login` with email/password, then restore account state using `GET /api/user/Session`.
3. Add a Verify Start.gg action. `GET /api/user/Startgg/Link` returns `{ enabled, link }`; null link means unverified. `POST /api/user/Startgg/Authorize` with CSRF returns `{ authorizationUrl }`. Open that URL in a popup or navigate to it. The user consents on Start.gg; the backend callback validates the initiating session and single-use state, exchanges the code and verifies `currentUser`.
4. The callback currently displays JSON at the API callback URL; there is no frontend redirect or `postMessage` bridge. For a popup flow, poll the authenticated Link endpoint while waiting and stop on success/timeout/closed popup. A full-page flow must provide a way back to the frontend and recheck Link. Do not trust query-string IDs or a public profile preview as proof. Refresh Session after success: `playerId` can change when existing imported data is adopted. Clear caches/pending selections belonging to the old placeholder. The API never sends provider tokens to the browser.
5. Replace the manual player ID input for imports with the current session's local `playerId`. Only verified accounts can import. Public browsing can retain a separately selected player without changing account identity. Preview success must use the external `startggPlayerId`, not require a positive local ID.
6. Import with `POST /api/players/OnboardBracketPathByBracketSlug`, body `{ bracketSlug, playerId }`, credentials and CSRF. Use the existing five-second polling for 202/Pending via `GET /api/players/BracketProcessing/{operationId}`. A 200 poll may still be Pending. Load paths and Legend only when Completed. Polling requires the owning session; 401 means sign-in expired, 403 on import means wrong player or missing verification, 404 on polling/retry means unavailable to this account. Respect 429 on account endpoints.
7. For Failed/Expired, offer an explicit Retry action using the Retry endpoint with CSRF. It keeps the operation ID and retries unresolved dependencies in the saved snapshot; it does not refetch a live bracket. Reposting the original import is not a reset. Completed operations are unchanged. Stop polling on logout/account change and never replay an import automatically after ambiguous network failures.
8. Render each result independently using `bracketPathId` as the stable key, with `playerTournamentCard.playerID`, event and bracket labels. One player can have multiple results. Both ID routes now return arrays (the singular route is a breaking response change). Do not deduplicate by player ID or tournament ID, because separate pools would disappear.
9. Add public name/event searches using the routes below. Show no stored results as an empty state. These reads do not fetch/import new Start.gg brackets. Different players can share a name; show their local IDs/event context and preserve all matches.
10. Sort candidates by `pathStep` when available; candidates at the same step are alternatives, not sequential confirmed opponents. Preserve the server ordering for legacy null steps. Continue to label all cards as candidates. Use actual `startTime`/`endTime`; either may be null. `lifecycle` is Upcoming, InProgress, Completed or Unknown. Do not infer an upcoming event merely because its status is Unknown. Schedule/state is a stored snapshot, not a live tournament feed.

Preview remains `POST /api/user/SyncStartggDataToPlayer`. Its `verified` field is false; account verification is read only from the authenticated Link endpoint. Existing public preview associations are never automatically promoted to verified ownership.

Provider now enforces CSRF on every unsafe HTTP method, including this public preview.
The reviewed frontend (`813cb93`) now uses its existing
`protectedPost<StartggProfilePreview>('/user/SyncStartggDataToPlayer', body)` helper in
`UserService.previewStartggProfile`. Preserve that helper and response mapping; it supports
anonymous CSRF acquisition as well as signed-in requests. The earlier raw-`http.post`
warning is resolved in source, not a new deployed-browser verification claim.
See [the security contract](account-authentication.md#provider-security-defaults-and-administrative-routes)
for the administrative permissions and report GET-to-POST change.

## Public search contracts

All return `BracketVictoryPathData[]`, including `[]` when nothing stored matches. Invalid input returns 400. Query parameters must be URL encoded.

- `GET /api/players/GetBracketPathByPlayerName?playerName=...`: trimmed, exact, case-insensitive gamer tag; returns all matching local players and paths. It is not a substring search.
- `GET /api/players/GetBracketPathByTournamentSlug?tournamentSlug=...`: accepts `https://start.gg/tournament/evo-france-2026/event/street-fighter-6-ps5`, the same URL without scheme, canonical `tournament/evo-france-2026/event/street-fighter-6-ps5`, or `street-fighter-6-ps5`.
- Full/canonical URLs identify the game event under that parent tournament. The bare suffix matches that game-event slug across all parent tournaments, preserving separate results. A parent-only `tournament/evo-france-2026` is rejected. The backend's tournament link is the game event, not the parent event.
- `GET /api/players/GetBracketPathByPlayerIds?playerIds=123&playerIds=456`: still public; preserves each player's distinct paths.

Each path includes `bracketPathId`, nullable `bracketId`, `playerStartggLink`, `tournamentLinkID`, `eventLinkID`, `tournamentSlug`, `tournamentName`, `roundNum`, nullable `startTime`/`endTime`, `lifecycle`, `playerTournamentCard`, and `entrantSetCards`. Candidate cards add nullable `pathStep`, `pathSetId`, and `matchStatus`. Existing rows may lack newly introduced metadata; the migration does not invent it.

## Deployment and configuration

Keep migration files in source control after applying them. Apply to each deployment in order (base application tables must already exist):

1. `database/migrations/001_bracket_processing.sql`
2. `database/migrations/002_bracket_matchup_keys.sql`
3. `database/migrations/20261006_user_startgg_profile.sql`
4. `database/migrations/20261009_user_authentication.sql`
5. `database/migrations/20261010_registration_bracket_e2e.sql`

The scripts are repeatable. Resolve legacy duplicate case-insensitive emails or account identity claims explicitly if uniqueness checks fail; do not merge owners automatically. The existing `get_bracket_victory_path` function is no longer used by these reads because its inner joins discard paths without opponent rows. QA schema inspection confirmed full event URL slugs, integer set references and nullable imported identity fields. Live application records were only read by this work; integration tests create/drop generated schemas. The repository owner reports applying migrations separately.

Configure `Authentication:AllowedOrigins` with exact HTTPS frontend origins, `Authentication:CookieSameSite` (Lax for same-site; None when genuinely cross-site), and a persistent protected `Authentication:DataProtectionKeyPath`. See [account-authentication.md](account-authentication.md) for session and CSRF details.

Register a Start.gg OAuth application and provide server-side configuration:

```json
{
  "StartggOAuth": {
    "ClientId": "<registered client ID>",
    "ClientSecret": "<secret from deployment secret store>",
    "RedirectUri": "https://your-api.example/api/user/Startgg/Callback"
  }
}
```

Redirect URI must exactly match the registered HTTPS callback. Missing configuration disables authorization initiation with 503. Only `user.identity` is requested; no email scope is needed. Provider tokens are used transiently for verification and are not stored, so no refresh-token job is needed. OAuth state expires after ten minutes and is tied to the initiating session. Logout/rotation invalidates its session. Expired state can be cleaned with `DELETE FROM startgg_oauth_states WHERE expires_at <= CURRENT_TIMESTAMP`; expired sessions likewise.

Deploy API, player/Legend queue consumers and bracket outbox worker together against the same database. Configure their Start.gg API token and Service Bus queues. Apply migrations before the updated code. Event start time/state are refreshed when importing; Start.gg's game event schema supplies no event end time, so `endTime` stays null unless genuinely supplied locally. Historical rows remain Unknown until metadata is available.

Existing plaintext passwords cannot log in. A verified password-reset/migration process, email verification and a complete review of unrelated legacy write endpoints remain separate deployment work. These are not represented as completed features here.

## Verification and remaining live acceptance

Regression suites cover hashing/session/CSRF/CORS, account ownership, OAuth state replay/expiry/session binding/denial/provider failure, imported-player adoption and conflict rollback, first-time Legend creation, multi-event/pool reads, empty paths, real standings, ordered candidates, public search semantics, retry checkpoints, outbox rollback, concurrent idempotent saves and player-query retry exhaustion. PostgreSQL checks use isolated generated schemas; provider responses are mocked.

Before release, test the registered OAuth application's real consent/callback/state round trip over HTTPS, cross-origin cookie behavior in target browsers, and a real verified-account import through deployed Service Bus workers. Neither a live OAuth consent nor a deployed queue/browser E2E run was performed by this change.

Official references: [Start.gg OAuth](https://developer.start.gg/docs/oauth/oauth-overview/), [OAuth scopes](https://developer.start.gg/docs/oauth/scopes/), [event schema](https://smashgg-schema.netlify.app/reference/event.doc.html).

## Completed-run history contract (December 2026)

The snapshot API now returns actual completed sets across **every pool visited by the
selected entrant**, including first-time captures after the event ends. `path` still
means the current pool's future win-through candidates. Do not reconstruct played
matches from `path`, or label historical cards as next opponents.

Lookup accepts a parent tournament or full event URL. Event-only discovery (no player
filter) returns event choices for either form. Name lookup matches exactly, ignoring
case, against `gamerTag`, `prefix gamerTag`, or `prefix | gamerTag`; the prefix is an
actual Start.gg field, never guessed or stripped. Choices include optional `prefix`.
Duplicate names remain separate choices with external player/entrant IDs. Selecting
an event is required when a tournament has multiple singles events.

New additive snapshot fields:

| Field | Meaning |
| --- | --- |
| `finalPlacement: number \| null` | Positive placement only when Start.gg marks the standing final. |
| `entrantCount: number \| null` | Published positive event field size. |
| `playedSetsStatus: string` | `Complete` for a fully captured history; `NotCaptured` for legacy captures. |
| `playedSets: BracketPlayedSet[] \| null` | Ordered actual completed head-to-head sets. `Complete` plus `[]` is a verified zero-match history; missing/null is not. |
| `byeCount: number \| null` | Explicitly published completed byes, separate from played matches and win/loss totals. |
| `playedSetsOrder: string \| null` | `PhaseProgressionCompletion`, or `PhaseProgressionFallback` when completion timestamps are missing. |

Each `BracketPlayedSet` contains `setId`, `setUrl`, one-based `sequence`, `phaseId`,
`phaseGroupId`, optional `phaseName`/`poolName`, `roundLabel`, signed `round`,
`opponentEntrantId`, `opponentStartggPlayerId`, `opponentName`, `result`
(`Win`, `Loss`, `Unresolved` from the selected player's perspective), nullable
`playerScore`/`opponentScore`, `displayScore`, `completedAt`, and `startedAt`.
Links identify actual Start.gg sets. Repeated opponents and grand-final resets remain
separate rows; `players` includes each historical opponent's dossier only once.

History uses `entrant.paginatedSets` with completed-state and explicit bye filters,
verifies entrant/event identities, and downloads every page before publishing. Phase
order precedes pool identity; within a pool, published set prerequisites precede
completion timestamps, then stable set ID breaks ties. Missing timestamps remain null
and the fallback is explicit. A cycle, incomplete page, missing opponent identity or
inconsistent winner aborts the capture. Existing single elimination, double elimination
and round robin support applies; other formats fail validation. Cancellation and
deliberate validation errors retain their classification.

A bye requires an empty opponent slot explicitly marked as a bye and the selected
entrant confirmed as advancing. An absent opponent alone is not a bye. Completed
sets without a published winner remain `Unresolved`. DQ outcomes retain published
result/display text; negative or absent game scores are null. Winner-only results
never become invented 2–0 scores. DQ exclusion in six-month card statistics is unchanged.

Existing shared database leases, cooldowns, stable watch IDs, atomic snapshot storage,
last-good retention, and public GETs are unchanged. Generation/refresh requires an
ordinary signed-in account and CSRF, not ownership or a linked Start.gg account.
Terminal captures stop automatic polling. Old saved captures remain readable and
display an explicit history-not-captured message; a deliberate signed-in refresh can
populate their history subject to cooldown.

No new SQL migration is required: these additive fields are persisted in the existing
snapshot JSON payload. Deploy the updated backend before the frontend. The existing
private `003_bracket_runner_snapshots.sql` prerequisite still applies. Azure key
persistence and application identity configuration are unchanged.

The live Lucky case has a future published event start timestamp despite authoritative
completed state. Display completion and final standing; label the timestamp as the
published bracket start. Six-month card statistics continue excluding future-dated
events; do not silently change their eligibility to include this tournament.

Schema references reviewed and checked through live read-only GraphQL:
[entrant](https://smashgg-schema.netlify.app/reference/entrant.doc.html),
[set](https://smashgg-schema.netlify.app/reference/set.doc.html),
[set filters](https://smashgg-schema.netlify.app/reference/setfilters.doc.html),
[player](https://smashgg-schema.netlify.app/reference/player.doc.html), and
[score](https://smashgg-schema.netlify.app/reference/score.doc.html).
