# Legacy league API authorization

Updated December 12, 2026. These rules apply to Provider's `/api/leagues` routes. They do not replace Dispatcher service-to-service authentication or add organization membership roles.

The Admin `SendLeaderboardUpdateMessage` action preserves Dispatcher gateway and
rate-limit status codes and keeps the existing `{ "response": "..." }` error shape.
A transport failure with no HTTP response returns 503. The action makes one attempt.
Check the destination before repeating an ambiguous send.

All legacy routes require a cookie session by default. All unsafe HTTP methods require `X-CSRF-TOKEN`, validated by the controller's `AutoValidateAntiforgeryToken` filter. Public browsing is explicitly allowlisted. JSON payloads and query parameters do not establish ownership.

| Routes | Access and behavior |
| --- | --- |
| GET `GetAvailableLeagues`, `GetLeaguesByLeagueIds`, `GetLeaguesByOrgId`, `GetLeagueTournamentSchedule`, `GetLeaderboardResultsByLeagueId` | Public league catalogue, schedule and standings reads. |
| POST `SendLeaderboardUpdateMessage`, `AddTournamentToLeague`, `AddPlayerToLeague`, `OnboardTournamentStandingstoLeague`, `CreateLeagueByOrg`; PUT `UpdateLeaderboardStandingsLeague` | Admin session and CSRF. Regular accounts cannot change shared league data or send leaderboard messages. |
| GET `GetCurrentRunnerBoard` | Signed-in account only. Optional `userId` must equal the session user. The server queries the session user's personal board. This also removes the old unimplemented command-validation path. |
| POST `CreateNewRunnerBoard`; PUT `AddTournamentToRunnerBoard` | Session and CSRF. `userId` must equal the session user, including for admins. `orgId: 0` means a personal board; positive organization IDs additionally require Admin. Negative IDs are rejected. Create uses the session username, ignoring the submitted display name. |
| POST `AddLeagueToUser` | Session and CSRF. Optional `userId` must match the session; positive `leagueId` required. This follows a league in `user_leagues`; it does not register a player. |
| POST `RegisterUserToLeague` | Retired: authenticated, CSRF-valid calls return 410 without processing the body or invoking account/membership writes, including for admins. |
| GET/POST `{leagueId}/registration` | Supported self-registration from batch four. POST requires CSRF and a verified Start.gg link, derives the local player from the session, and is idempotent. Use this instead of the retired route. |

Anonymous protected calls return 401, role/ownership failures return 403, invalid/missing CSRF returns 400, and the retired endpoint returns 410 once authentication/CSRF checks pass. Admin mutation requests with invalid commands now return 400 correctly: the previous controller checked for the exact string `BadRequest`, while the command processor returns `BadRequest: Validation failed`. Caught errors no longer disclose exception messages or stack traces in responses.

No organizer-specific authorization contract exists here. Organization board operations therefore require Admin; they cannot be enabled merely by supplying an organization ID. Admins still cannot impersonate another user's personal board. Public league reads remain public.

## Compatibility and deployment

League scoring now has an additive public standings GET and a repaired atomic Admin PUT.
The PUT also requires a valid trusted account identity before body validation. See
[league scoring](league-scoring.md) for its policy, safe errors, private migration,
baseline/no-op behavior and independent frontend cutover. Existing result-row reads remain
available; do not use their compatibility score changes as per-game deltas.

Deploy these backend changes alongside the frontend changes. Existing scripts using shared writes must sign in as an administrator and obtain CSRF; scripts using personal operations must send their own user ID (or omit it for the read/follow actions). The Core Postman collection now bootstraps CSRF for league writes. Its write/message flags remain local client conveniences and do not bypass authorization.

The unused frontend runner services and overlay have been removed. Legacy backend board APIs remain for compatibility under the ownership rules above; their authorization coverage is not a certification of all legacy board business logic. The current frontend player bracket runner uses its own protected player APIs.

## Verification

`tests/AccountAuthentication.Tests/LegacyLeagueChecks.cs` runs real HTTP requests through session authentication, authorization and antiforgery middleware against a disposable PostgreSQL schema. Workflow spies verify that denied requests cause no downstream writes, including webhook calls. Coverage includes all shared mutations, public reads, anonymous denial, personal and organization ownership, missing CSRF, retirement for regular/admin users, session-derived names, invalid commands, live role revocation and safe error responses. The account suite invokes it from `Program.cs`.

Run the normal isolated regression harness. The frontend's local league browser test additionally verifies anonymous 401s, non-admin and cross-account 403s, the retired route's 410, and successful registration through the supported endpoint. Real external messages and QA data are not used.
