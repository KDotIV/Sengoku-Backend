# Sengoku Postman collection

`Core.postman_collection.json` is private and Git-ignored. Obtain an authorized copy from
the maintainer, then import it alongside the tracked `Local.postman_environment.json` and
`QA.postman_environment.json` templates. Use one collection and select the environment per
run. Public clones include the templates and local validator; CI uses the backend's
HTTP/security tests and does not require the private collection. Keep credentials and
session data out of shared exports.

## Sessions and sequential requests

Keep Postman's cookie jar enabled. `00 Authentication` gets the antiforgery cookie, logs in and verifies the session. The server sets Secure, HttpOnly `__Host-sengoku-session`; Postman sends it on later requests to that host. No Bearer token needs copying. All unsafe Provider methods (including read-only POST queries) automatically fetch a fresh CSRF request token, including after login changes identity. Passwords containing quotes/backslashes are escaped as JSON.

Run requests sequentially. Enable **Keep variable values** and **Save cookies after collection run** in the Runner to continue manually afterward. Login, CSRF acquisition and subsequent requests must use the same hostname: do not mix `localhost` and `127.0.0.1`. Local and QA cookies are separated by host. Leave Cleanup unselected to retain the session; Logout revokes it. A 401 requires login again. Mutations are never automatically replayed after errors.

Public IDs and concurrency versions are saved in the selected environment. Session cookies/CSRF tokens are not copied into exported variables. Keep real credentials/webhooks in private environment values. Marking a variable sensitive masks its display but does not make exports safe to share; clear secrets before export. See Postman's [cookie management](https://learning.postman.com/docs/use/send-requests/response-data/cookies) and [collection run persistence](https://learning.postman.com/docs/tests-and-scripts/running-collections/intro-to-collection-runs).

## Local workflow

1. For the prefilled deterministic workflow, start `pwsh ./scripts/Start-LocalEnvironment.ps1 -Mode Fixtures` from the repository root. See [local setup](../docs/local-testing.md). The default snapshot mode preserves a QA-shaped dataset; use its synthetic account and local record IDs instead of assuming these fixtures exist.
2. Select **Sengoku Local**. Synthetic credentials, current Strive/Granblue game IDs (`33945`, `48548`), tournament and captured webhook are prefilled.
3. Disable SSL verification for local requests using the temporary self-signed certificate. Keep the cookie jar enabled.
4. Select Authentication, Health, Feed workflow and optionally Feed inspection, in that order. Optional league/bracket examples need extra data; Cleanup logs out.
5. Inspect Delivery history and `GET https://localhost:7028/_local/messages`. The wait request polls up to 75 seconds and asserts a new `Sent` delivery.

Each fixture-mode launcher run has a fresh database; snapshot mode preserves its Docker volume across runs. Repeated runs within one instance leave feeds available for inspection. To remove a test feed, set `allowDeletes=true` and run explicit cleanup for its saved IDs. Delivery polls approximately every 30 seconds; existing subscriptions use the feed's configurable `cooldownHours` (default five hours).

CLI alternative while the local server runs:

```powershell
npx --yes newman@6 run ./postman/Core.postman_collection.json `
  -e ./postman/Local.postman_environment.json `
  --folder '00 Authentication' --folder '05 Health' --folder '10 Feed workflow' `
  --insecure --timeout-script 90000
```

`--insecure` is only for the temporary localhost certificate. Newman preserves cookies/variables within a run; each new process starts a new session. Login in each independent run. Avoid exporting live cookie jars into the repository.

## QA inspection and intentional writes

Select **Sengoku QA**, keep TLS verification enabled and fill `email`/`password` privately. Run Authentication, then Feed inspection. The QA template includes the recovered feed/subscription IDs; subscription access still requires their owning account. Admins cannot impersonate another subscription owner.

QA writes, messages, deletions and manual integrations default off:

| Variable | Effect | Local / QA |
| --- | --- | --- |
| `allowWrites` | Enables mutations except login/logout; read-only POST queries/previews remain usable | true / false |
| `allowExternalMessages` | Enables connection acknowledgements and leaderboard sends; also requires writes | true / false |
| `allowVipSourceWrites` | Enables VIP creation/replacement; also requires writes | false / false |
| `allowDeletes` | Enables DELETE; also requires writes | false / false |
| `allowManualIntegrations` | Enables OAuth/socket examples; writes still require writes | false / false |

QA readiness endpoints appear after the new source is deployed. `/health/live` checks process liveness; `/health/ready` checks database/Dispatcher readiness and matching source revision. A 503 is not a reason to replay a connection.

For a QA test feed, choose a distinct `feedName`, suitable `gameIds`, future matching `eventLinkId`, and private webhook. Enable write/message flags and run the workflow. This creates real QA records and can post to Discord. To reconnect an existing subscription, get its current subscription version and run only Connect. The recovered QA subscription does not need another reconnect.

Feed and subscription versions differ. On 409, reload the corresponding resource before an intentional retry. Investigate failed/ambiguous delivery history first: reconnecting may send an acknowledgement and current digest.

## League scoring

Use **Get published league standings** for the public authoritative publication and
**Update league leaderboard** for an intentional Admin recalculation (`allowWrites=true`,
signed-in Admin, CSRF automatically acquired). `leagueIds` must be a nonempty JSON array of
positive IDs. A no-op preserves its revision and deltas; a first publication is a baseline.
The old **Get league leaderboard** request returns result rows for existing clients.
See [league scoring](../docs/league-scoring.md) for the private migration, response states,
error codes and rollout requirements. Reading standings never schedules a write.

## QA session handoff to CLI checks

For authorized QA verification without desktop automation, run
`node scripts/Receive-QaSession.cjs` from the Backend checkout. Sign in through the normal
QA Login request if needed, import the exact freshly generated collection path printed
under `.local-e2e/qa-session/`, and send its single
**Verify QA Admin and save local session** request. The agent can then use the encrypted
session from PowerShell. No password export or changes to this private Core collection are
needed. Follow the [session handoff guide](../docs/qa-session-handoff.md) for CLI usage,
expiry, cleanup and the synthetic tests. A handoff does not authorize new QA writes.

## Junes VIP source administration

`35 Junes VIP sources (admin)` calls Provider with your existing `sengoku_admin` session.
Never add a Junes gateway key, owner ID or role header to Postman. Provider supplies its own
server credential. See [the API and deployment handoff](../docs/vip-admin-integration.md).

1. Select Local or QA, then run **00 Authentication**. QA needs your private admin credentials.
2. Run **List VIP sources (admin)**. QA must have Junes deployed, migration 004/runtime grants
   applied, and matching `Junes__VipAdmin__BaseUrl` / `Junes__VipAdmin__GatewayKey` settings on
   Provider and `VipAdmin__GatewayKey` on Junes. An unconfigured proxy returns 503.
3. For a new source, set the variables below and explicitly enable both `allowWrites=true`
   and `allowVipSourceWrites=true`. Run **Create VIP source (admin)** once. It always sends
   version 0, so an existing/reserved key produces 409 instead of overwriting a source.
4. The confirmed response populates `vipSourceDocument` with the complete saved definition
   and accepted version. Keep Runner variable values if continuing after a collection run.
5. To edit an existing source, set `vipSourceKey`, run **Load selected VIP source for editing**,
   then edit the JSON in `vipSourceDocument` in the selected environment. Preserve its key,
   version and unchanged fields/windows. Run **Save VIP source (admin)**. To disable a source,
   change `enabled` to `false` in that document and save; no DELETE exists.

| Creation variable | Value |
| --- | --- |
| `vipSourceKey` | Stable lowercase letters/digits/hyphens, 1–80 characters |
| `vipSourceName` | Display name, 1–200 characters |
| `vipSourceKind` | `twitch`, `youtube_channel` or `youtube_video` |
| `vipSourceExternalId` | Canonical Twitch login or YouTube channel/video ID; never a URL |
| `vipSourceTimeZone` | IANA timezone, such as `America/New_York`, or `UTC` |
| `vipSourceEnabled` | JSON `true` or `false`; defaults to `false` |
| `vipSourceWindows` | JSON array; defaults to `[]` (no expected windows) |

For example, a Wednesday 7 p.m. four-hour window is
`[{"dayOfWeek":3,"startsAt":"19:00","durationMinutes":240,"gameId":null}]`.
Sunday is 0; durations are 1–1440 minutes; at most 21 windows are allowed. For a known game,
choose a positive ID from the public Junes `GET /api/tv/channels` catalog. This is the enabled
Junes catalog, not every Start.gg game; use `null` for unknown. An empty schedule does not
prove a stream is live and does not mean discovery is disabled; `enabled` controls the source.

Creation variables are used only by Create. Save uses **only `vipSourceDocument`**. A save
replaces the entire document, including its windows, so never construct a partial update or
invent a version. Changing `vipSourceKey` requires loading that source's own document.
A load clears the previous document before sending; an absent key or failed read leaves no
editable stale source. A 409, timeout or ambiguous failure requires a fresh load and field/version
comparison. Keep any unsaved draft separately before loading, because loading replaces it.
`vipSourceNeedsReload` is managed by the scripts; do not reset it to bypass reconciliation.
Neither the collection nor the server automatically retries a save.

Select only the intended requests, rather than running the whole VIP folder against QA.
Local defaults use `synthetic-weekly` / `syntheticlocal` with the launcher's synthetic Junes
registry. Local acceptance does not insert into Junes PostgreSQL or verify deployed connectivity.
QA identity fields are blank to avoid inserting the synthetic example accidentally. Turn
`allowVipSourceWrites` off again when finished.

For an isolated local create/read/edit smoke run, start the local launcher and run:

```powershell
npx --yes newman@6 run ./postman/Core.postman_collection.json `
  -e ./postman/Local.postman_environment.json `
  --folder '00 Authentication' --folder '35 Junes VIP sources (admin)' `
  --env-var allowVipSourceWrites=true --insecure
```

Use this full-folder example only against a **fresh local** launcher. It creates the disabled
synthetic source, reloads it and saves the unchanged document at its next version. A repeat
create correctly conflicts. Keep TLS verification enabled for QA.

Run the script regression checks against your private local collection with
`node tests/Test-PostmanCollection.cjs` (Node 18+), or pass its path as the first argument.
They cover write opt-ins,
CSRF bootstrap, no gateway credential forwarding, complete-document edits and reload guards.
The Newman smoke run additionally verifies the real local HTTP/session/CSRF pipeline.
These collection checks run locally; public CI continues to run the backend HTTP/security
tests without requiring the private JSON file.

## Endpoint corrections and optional examples

| Previous example | Current request |
| --- | --- |
| `GET QueryPlayerStandings` | `POST /api/players/GetPlayerStandings` with `playerId` |
| Singular bracket path with trailing slash | `GET /api/players/GetBracketPathByPlayerIds?playerIds=...`; repeat the key for multiple players |
| Discord connection under a feed ID | `POST /api/event-feeds/subscriptions/{subscriptionId}/discord/connect` |
| `InitializeDiscordServerListener` | `POST /api/exclusights/AddDiscordServerListener` |
| Duplicate/mislabeled bracket onboarding | Separate bracket runner and `/api/leagues/OnboardTournamentStandingstoLeague` |

Legacy league writes require an authenticated session and CSRF. Shared league changes require the Admin role; personal board and league-follow actions are restricted to the session owner. Organization boards additionally require Admin. `RegisterUserToLeague` is retired (410); use the verified, session-owned `/api/leagues/{leagueId}/registration` endpoint. See [legacy league authorization](../docs/legacy-league-authorization.md). Collection flags are client conveniences, not server authorization. Requests describe required fields. Numeric IDs and arrays must be valid JSON; missing/blank variables stop requests before sending.

An asynchronous bracket 202 response saves `operationId`; poll Bracket processing status instead of resubmitting. Discord OAuth must finish in its original authenticated session. Opening its URL in another browser does not transfer Postman's cookie. OAuth/socket integrations are manual examples and are not simulated locally.
