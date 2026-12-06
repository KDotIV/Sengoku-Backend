# Frontend handoff: backend changes, September 27–November 27, 2026

> Historical comparison against the revisions listed below, not the current backlog.
> By the December 6 review, the frontend had implemented feeds/admin/calendar screens,
> membership integration and the new BracketRunner. Read the
> [current context map](current-context.md) and its newer Frontend handoffs before acting
> on the original gaps or five-hour cooldown guidance here.

**The main integration gap is event feeds.** The backend now provides a shared feed catalogue, account-owned Discord subscriptions, delivery history, a major-event calendar, and game-specific timelines. The frontend still calls the removed feed API and has no routed feed-management screen. Account registration, session authentication, Start.gg linking, and the newer player bracket runner already have substantial frontend implementations; those need regression verification rather than a rewrite.

This is a source-based handoff, not a live QA certification. Priorities below are proposed implementation order. “Confirmed gap” means a mismatch in the committed source, not a browser failure reproduced during this review.

## Review scope

| Item | Reviewed snapshot |
| --- | --- |
| Backend history | September 27 through November 27, 2026, America/New_York; 31 commits: 27 non-merge commits and 4 merges |
| Backend revision | [`1d292c4`](https://github.com/KDotIV/Sengoku-Backend/commit/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2), `master`; latest commit November 12 |
| Backend baseline | [`1931f02`](https://github.com/KDotIV/Sengoku-Backend/commit/1931f0263f22ef9b9428083b1cfb36c4941ce918), September 10; last ancestor before the window |
| Frontend comparison | [`25409af`](https://github.com/KDotIV/Sengoku-FrontEnd/commit/25409afc8f8fe6249ba6ff20738ef0d90b06c42e), `main`, November 11 |
| Evidence | Git history, committed controllers/models/services, frontend components/services/routes/tests, and existing integration documentation |
| Exclusions | Uncommitted edits, live deployment state, browser execution, new API/Discord messages, and database changes |

Both reviewed tips matched their respective GitHub branches when checked. The comparison uses committed snapshots, excluding working-tree edits. Links below pin the reviewed revisions so subsequent development does not change the evidence.

## Prioritized frontend backlog

P0 blocks the requested feed workflow or its local browser acceptance. P1 completes management and correct recovery. P2 improves presentation or addresses adjacent legacy paths.

| ID / priority | Finding and frontend work | Owner / completion condition |
| --- | --- | --- |
| FE-01 / P0 | **Replace the removed feed client.** `FeedsService` calls `/core/GetFeedById` and `/core/SubscribeDiscordWebhookToFeed`, without the new session/CSRF contract. Replace its legacy DTOs with definitions, subscriptions, options, preview, and delivery models. Add credentialed GET and CSRF-protected POST/PUT/DELETE support. | Frontend. Calls use `/api/event-feeds`; a signed-in user can browse, subscribe, connect, inspect history, and unsubscribe. Anonymous access is handled as sign-in required. [Old client][fe-feed-service], [current controller][be-feed-api]. |
| FE-02 / P0 | **Build and route the feeds screen.** The component is a placeholder and the router has no feeds route. Add catalogue, feed detail/preview, and “My subscriptions,” including loading, empty, unavailable, and error states. | Frontend. A user can complete the workflow from navigation without Postman. No Start.gg verification prerequisite is added to feed access. [Placeholder][fe-feeds], [routes][fe-routes]. |
| FE-03 / P0 | **Resolve the league/feed mismatch.** League detail passes its numeric `leagueId` into feed lookup. Current feed IDs are GUIDs, and upcoming-tournament filters have no league ID. | Product + frontend; backend if league notifications remain a requirement. Choose an accurately labelled curated tournament-feed chooser, or define a separate league-feed association/delivery contract. Do not convert a league number into a feed ID. [League action][fe-league-feed], [feed models][be-feed-models]. |
| FE-04 / P0 | **Implement connection and recovery UI.** The existing overlay posts a webhook plus free-text server/channel labels to the old endpoint. Add existing-webhook attachment and capability-controlled Discord OAuth. Track subscription ID/version, prevent duplicate submissions, and clear webhook input after an attempt. | Frontend. Connection status refreshes from the API; timeout/partial success causes a re-read before an explicit retry. The UI never stores the webhook in browser storage or exposes it in telemetry. [Overlay][fe-overlay], [connection implementation][be-webhook]. |
| ENV-01 / P0 | **Close the local browser gap.** The isolated harness clears configuration sources, does not set allowed frontend origins, and generates a temporary self-signed Provider certificate. The Angular dev server is a different origin. | Backend + frontend/dev tooling. Supply a trusted local HTTPS/CORS arrangement or a documented dev proxy. Prove login, cookie retention, CSRF writes, and captured feed delivery from an actual browser. Existing harness HTTP checks alone do not cover this. [Harness][be-local], [CORS][be-auth-config], [Angular configuration][fe-angular]. |
| FE-05 / P1 | **Consume `isAdmin` and add admin feed management.** The backend already returns this flag; frontend `AccountIdentity` omits it. Implement guarded create/edit/delete controls and optimistic-concurrency recovery. | Frontend. Regular users only manage their subscriptions; admins manage shared definitions. A server 403 still removes/blocks privileged actions after role changes. [Frontend identity][fe-user], [backend identity][be-identity]. |
| FE-06 / P1 | **Add delivery state/history and current cooldown copy.** There is no current subscription-status/history UI. Use the five-hour minimum between confirmed digest sends, not the earlier one-hour policy. | Frontend. Connected, enabled, pending, sent, failed, and ambiguous states remain distinguishable. No fabricated precise send ETA, automatic reconnect, or “send now” action. [History/store][be-feed-store], [cooldown][be-delivery]. |
| FE-07 / P1 | **Add the admin major-event calendar.** No current frontend calls these endpoints. Implement edition dates, registration windows, announced games, attendance/location, optional parent Start.gg ID, active state, and edit conflicts. | Frontend. Admin can create/update/withdraw an edition, re-fetch its version, and cannot silently replace an existing Start.gg association. [Calendar API][be-feed-api], [calendar rules][be-calendar]. |
| FE-08 / P1 | **Make API errors contextual.** The shared error helper describes every 403 as a Start.gg/bracket ownership problem. That is incorrect for admin/feed authorization. | Frontend. Feed/admin 403, expired-session 401, validation/CSRF 400, conflict 409, throttling 429, and unavailable-service 503 have appropriate actions. Do not automatically replay mutations. [Error helper][fe-errors]. |
| FE-09 / P1 | **Fix league registration's profile-preview assumptions.** The league registration flow treats `playerId === 0` as a failed lookup; a valid Start.gg preview can have no local player yet. It also uses an untyped response instead of the newer preview DTO. | Frontend + backend/product for the supported league onboarding path. Reuse the typed preview, distinguish external and local IDs, and require a supported local-player creation/link step before league registration. Do not submit the external ID as a local ID. [League form][fe-league-register], [updated preview model][fe-user]. |
| FE-10 / P2 | **Add a game-grouped feed preview and current artwork.** Use `events[].brackets`, game IDs from options, and the header catalogue, including Tekken 7 and Tag Tournament 2. The tournament finder has its own incomplete game map. | Frontend. Multiple selected games have separate chronological sections; missing bracket times remain blank; unknown artwork falls back to text. This is a preview feature, not a requirement to move Discord rendering into the browser. [Preview models][be-filter], [artwork][be-headers], [existing game list][fe-games]. |
| FE-11 / P2 | **Audit legacy runner-board actions before exposing them.** The older `BracketRunnerService` builds `/api/api/leagues/...`, posts to a PUT route, and sends `tournamentIds` where the standings DTO requires `tournamentLinks`. | Frontend; scope adjacent to this release. Fix and exercise the legacy overlay if retained, or retire its entry point. This is separate from the newer `PlayerBracketService` workflow. [Legacy service][fe-old-runner], [league controller][be-leagues], [command DTO][be-league-commands]. |

### Work already present: preserve and verify

The older backend notes saying the bracket frontend still needs to be created no longer describe the reviewed frontend revision.

- **Registration and session lifecycle:** JSON registration, credentialed session restore, CSRF acquisition, login/logout refresh, and preventing a second account-creation attempt when subsequent login fails are implemented. Session and CSRF state are handled by `UserService`; extend that pattern for feed PUT/DELETE instead of introducing another authentication store. [Account service][fe-user], [registration component][fe-register].
- **Start.gg ownership:** the account linking UI opens authorization, polls link state, handles closure/timeout, and refreshes session/CSRF after the backend adopts a different local player ID. Public profile lookup remains a preview, not proof of ownership. [Link component][fe-startgg], [account service][fe-user].
- **Player bracket runner:** authenticated import uses the signed-in player's identity; operation polling, explicit retry, account-scoped resume, multiple paths/candidates, and account-change cleanup exist. Public player-name search uses exact-name semantics, not substring search. [Bracket service][fe-brackets], [runner component][fe-runner].
- **Existing contract tests:** account and bracket service tests cover session expiry, ambiguous registration failure, preview without a local player, player adoption, authenticated imports, polling/retry, and separate paths. They were inspected, not run for this documentation-only task. Extend them for feeds and admin roles. [Account tests][fe-user-tests], [bracket tests][fe-bracket-tests].

The event-location controller's public routes were retained through the service split, and ExcluSights routes now forward through Provider to Dispatcher. Those refactors do not require moving browser traffic to Dispatcher or building a new screen solely because code moved. Observability, token-exhaustion handling, and deployment fixes likewise mostly affect service behavior and operational checks, rather than adding frontend features. [Event controller][be-events], [ExcluSights forwarding][be-exclusights].

## Contract the frontend should implement

### API boundary and authentication

The browser talks to **Provider**. Dispatcher is an internal worker/API boundary; do not give its internal key, broker access, database credentials, or Data Protection configuration to the frontend.

The current Angular base URL already includes `/api`:

| Environment | Current configured API base | Implication |
| --- | --- | --- |
| Local development | `https://localhost:7028/api` | Angular runs at `https://localhost:4200`; resolve browser trust/CORS in ENV-01. |
| Angular production build | `https://sengoku-alexandria-qa.azurewebsites.net/api` | This build currently targets QA. Add distinct deployment configuration when a separate production environment is introduced; do not label this connection as production data. |

Sources: [local environment][fe-env], [build environment][fe-env-prod], [Provider/Dispatcher split](https://github.com/KDotIV/Sengoku-Backend/commit/7810189).

Restore the account through `/user/Session`; obtain the request token through `/user/Csrf`. Send cookies with every protected request and `X-CSRF-TOKEN` with mutations. `/event-feeds/preview` is a POST and requires CSRF too. Account session authentication is sufficient for feeds; Start.gg verification is specifically relevant to protected bracket imports. Use the server-provided `isAdmin` flag for visibility and handle server authorization failures as authoritative.

Do not append `Z` to every returned timestamp. The old feed service does that and converts through a locale string. Honor an existing `Z` or offset, explicitly normalize any offset-free UTC fields, and format at the display boundary. Cover those cases in contract tests. Render Daily schedule editing explicitly as UTC or provide an explicit conversion. [Existing date parser][fe-feed-service], [auth configuration][be-auth-config].

### Feed routes

All paths in this table are relative to **`/api/event-feeds`**. All require a session. POST/PUT/DELETE require CSRF; the OAuth callback validates its session-bound state instead. [Controller][be-feed-api].

| Method / path | Access | Request / result |
| --- | --- | --- |
| `GET /options` | Signed in | Games, regions, schedules, supported providers, OAuth/webhook capability flags, Provider's delivery-enabled configuration flag |
| `GET /` and `GET /{feedId}` | Signed in | Shared definitions; regular users see enabled feeds, admins also see disabled feeds |
| `POST /create` | Admin | Save-definition body; returns 201 and definition |
| `PUT /{feedId}` | Admin | Save-definition body with definition `expectedVersion`; returns updated definition |
| `DELETE /{feedId}` | Admin | Removes the shared definition and its subscriptions; 204 |
| `POST /preview` | Signed in | **Filter object directly**, not `{filter: ...}`; returns `{events, hasMore, generatedAtUtc}` |
| `POST /{feedId}/subscriptions` | Signed in | `{ "provider": "Discord" }`; returns the current user's subscription; repeat subscribe is idempotent |
| `GET /subscriptions` | Signed in | Current user's subscription list |
| `GET /subscriptions/{subscriptionId}` | Owner | Current subscription |
| `DELETE /subscriptions/{subscriptionId}` | Owner | Unsubscribe; 204; does not delete the shared definition or remote webhook |
| `GET /subscriptions/{subscriptionId}/deliveries` | Owner | Latest 50 delivery records |
| `POST /subscriptions/{subscriptionId}/discord/connect` | Owner | Starts OAuth; returns `{authorizationUrl}`; 503 if OAuth is not configured |
| `GET /discord/callback` | Same account session | Finishes OAuth and returns subscription JSON |
| `POST /discord/webhook` | Signed in | Attaches an existing webhook to the user's subscription, creating the subscription if needed |
| `GET /major-calendar` | Admin | Calendar entries |
| `POST /major-calendar` | Admin | Calendar edition body; returns `{id}` |
| `PUT /major-calendar/{id}` | Admin | Calendar edition with `version`; returns `{id}`; re-fetch calendar afterwards |

There is no public subscription pause/resume/update endpoint and no send-now endpoint in this contract. Do not create UI actions assuming those APIs exist.

### IDs, DTOs, and concurrency

Keep these identifiers distinct in names and types:

| Identifier | Meaning |
| --- | --- |
| `EventFeedDefinition.id` | Shared feed GUID |
| `EventFeedSubscriptionView.id` | Current user's subscription GUID; used for OAuth, history, and unsubscribe |
| `EventFeedSubscriptionView.feedId` | The shared feed GUID to which that subscription belongs |
| Calendar `id` | Integer calendar-entry identifier |
| Calendar `startggId` | Optional external parent tournament ID; not a game/bracket ID |
| Preview `editionId` | Parent edition identity for grouping and counting |
| Preview bracket `tournamentId` | Selected bracket identity in the API model |
| Account `playerId` vs `startggPlayerId` | Local player identity vs external Start.gg player identity |

Definitions contain `name`, `providers`, `filter`, `schedule`, `enabled`, `version`, and `createdByUserId`. Subscriptions contain `id`, `feedId`, `name`, `provider`, `filter`, `schedule`, `enabled`, nullable `nextRunAtUtc`, `version`, `connectionStatus`, and nullable Discord guild/channel IDs. Destination secrets are not returned. [DTOs][be-feed-models].

The feed definition's `version`, subscription's `version`, and calendar entry's `version` are independent. Feed edits send **definition** `expectedVersion`; webhook reconnection optionally sends **subscription** `expectedVersion`; calendar updates send `version`. On 409, retain the user's draft, reload the relevant object, explain the conflict, and require an explicit retry against the refreshed version.

### Filter and schedule forms

Load selectable games, regions, and schedules from `/options`. Do not use the tournament finder's hardcoded list as the authoritative feed catalogue. Keep names as labels and IDs as selections. [Filter validation][be-filter], [schedule validation][be-feed-models].

| Field | Current validation / behavior |
| --- | --- |
| `name` | Trimmed, 1–100 characters, no control characters |
| `providers` | Currently `['Discord']` |
| `filter.gameIds` | 1–20 positive, known game IDs |
| `filter.regionIds` | Catalogue region IDs, at most 60; at least a region or state unless attendance is `Online` |
| `filter.states` | Optional advanced override; at most 60 two-letter catalogue codes |
| `filter.city` | Optional, trimmed, at most 100 characters |
| `filter.attendance` | `InPerson`, `Online`, or `Both` |
| `filter.lookAheadDays` | Integer 1–90; default 14 |
| `filter.minimumEntrants` | Integer 0–1,000,000; default 0 |
| `filter.registrationOpenOnly` | Boolean; default true |
| `filter.maxEvents` | Integer 1–10; counts parent editions, not individual game brackets |
| `schedule` | `OnInsert` with no time fields; `Interval` with integer `intervalHours` 1–168; or `Daily` with `utcTime: 'HH:mm'` in UTC |
| `enabled` | Set explicitly; omitted save-body value is false |

For a new definition, omit `expectedVersion`; obtain the version from the returned definition for edits. Schedule mode and delivery cooldown are separate: an interval of one hour is accepted, but confirmed notifications still cannot be sent more frequently than once every five hours per subscription.

### Connection flow and error recovery

For an existing webhook, prefer this flow:

1. Choose an enabled definition by GUID; fetch or create the user's Discord subscription.
2. Submit `POST /discord/webhook` with `feedId`, `webhookUrl`, and the current subscription `expectedVersion` when available. Supply exactly one of `feedId` or `feedName`; names can be ambiguous and return 409.
3. Refresh the returned subscription, clear the secret input, and show destination IDs/status. Server/channel labels are not required in the request; the backend derives IDs from Discord.
4. If the response is lost or fails after attachment, re-read the subscription before offering an explicit retry. Attachment sends a connection acknowledgement, so automatic retries can produce repeated acknowledgements.

Only ordinary incoming Discord channel webhooks are supported by this path. The browser passes the URL to Provider; it does not call Discord directly. Store the URL only in transient form state. [Webhook attachment][be-webhook].

For OAuth, subscribe first, then call `/subscriptions/{id}/discord/connect`. Enable the action only when `discordConnectionAvailable` is true. Open the returned authorization URL in the same browser session and poll the subscription with a bounded timeout. The backend callback currently returns JSON, not a frontend redirect or `postMessage`; handle popup closure/cancellation and refresh on completion. Admin status does not permit connecting another user's subscription. [OAuth controller][be-feed-api], [OAuth implementation][be-discord-oauth].

### Delivery UX

Use subscription and delivery data together:

- `connectionStatus` is currently `AwaitingDiscord` or `Connected`; “Connected” means a destination is stored. It is not proof that the worker is healthy or that the subscription is enabled.
- `nextRunAtUtc` is nullable for OnInsert/unconnected subscriptions. It describes schedule state, not exact retry/cooldown eligibility. The response does not expose `nextAttemptAt`, `nextEligibleAt`, or a guaranteed arrival time.
- History exposes `status`, `attempts`, `scheduledFor`, nullable `completedAt`, nullable `messageId`, and nullable `outcome`, alongside IDs. Handle Pending, Sending, Sent, Skipped, Failed, Unknown, and Cancelled, with a safe fallback for additional server values. `outcome` is supplementary machine-readable detail, not a promise of user-ready wording.
- Failed or ambiguous sends pause the affected subscription. For Unknown, explain that delivery could have occurred; do not automatically resend or reconnect. Reconnection is explicit and preserves delivery history/ambiguous-send protections.
- Since November 12, confirmed digest sends are spaced **at least five hours apart per subscription**, across OnInsert, Interval, and Daily. Connection acknowledgements do not start that clock. A new subscription has no prior-send cooldown, but first delivery still requires eligibility and worker processing. Reconnection does not reset a prior successful-send cooldown.
- Display last confirmed send, pending work, and the five-hour minimum. If showing `lastSent + 5h`, label it the earliest cooldown eligibility, not a guaranteed scheduled send. Large digests keep complete tournaments queued for later eligible notifications.

`/options.deliveryEnabled` is read from Provider configuration; it is **not** a live Dispatcher-health check. Public **`/health/ready`**, outside `/api`, checks dependencies and matching service revisions, returning `{status, revision}` with 200/503. `/health/live` only shows process liveness. Even readiness does not establish that a particular subscription can send. [Subscription mapping/history][be-feed-store], [cooldown enforcement][be-delivery], [delivery policy][be-feed-doc], [readiness implementation][be-ready].

## Timeline preview and assets

The backend already renders Discord messages. The frontend only needs a comparable preview if that is part of the feed-management experience; it should not duplicate queue packing or send Discord payloads.

Use `events[].brackets` to group by selected game, in filter game order, with events chronological within each section. A parent hosting multiple selected games appears in each corresponding section, with the relevant bracket's time, count, and link. Count parent editions when explaining `maxEvents` or `hasMore`. Keep `hasMore` distinct from whether the eventual Discord message fits its text/component budget.

Match the approved presentation: a full-width header above each game section, no “also hosts” line or redundant “tournament” label, **`current entrants: #`**, and blank missing bracket times. Unknown entrant counts display as `?`, not zero. Do not substitute the parent's start time for an unknown bracket time; the renderer also suppresses bracket times outside the known parent start/end range. Calendar-only entries may not have a registration URL; omit that action until one exists. `broadcasts` contains vetted `{provider,url}` playback links, not proof of live status. [Preview DTOs][be-filter], [timeline renderer][be-timeline], [broadcast DTO][be-broadcast].

Artwork is served from the **Provider origin**, under `/assets/game-headers/`, not `/api/assets/`. The options response does not currently include artwork URLs. Use an explicit mapping until a manifest is exposed through an API; fall back to a text heading on missing/unknown images. [Header catalogue][be-headers].

| Game ID | Game | File |
| --- | --- | --- |
| 33945 | Guilty Gear Strive | `33945.jpg` |
| 1386 | Super Smash Bros. Ultimate | `1386.jpg` |
| 43868 | Street Fighter 6 | `43868.jpg` |
| 49783 | Tekken 8 | `49783.png` |
| 17 | Tekken 7 | `17.jpg` |
| 4985 | Tekken Tag Tournament 2 | `4985.png` |
| 48548 | Granblue Fantasy Versus Rising | `48548.jpg` |
| 610 | Third Strike | `610.jpg` |
| 36963 | King of Fighters XV | `36963.jpg` |
| 5582 | Soul Calibur II | `5582.jpg` |
| 48599 | Mortal Kombat 1 | `48599.jpg` |
| 287 | Dragon Ball FighterZ | `287.jpg` |
| 1 | Super Smash Bros. Melee | `1.jpg` |

## Calendar and league decisions

The admin calendar uses `name`, optional `circuit`, `gameIds`, `startsAt`, optional `endsAt`, optional registration open/close dates, attendance/location, optional `startggId`, and `active`. Dates include an offset. Require ordered dates, known games, and state/country for in-person editions. Once assigned, the parent Start.gg ID cannot be removed or replaced through updates. Withdraw through `active: false`; there is no calendar DELETE endpoint. A successful save returns only `{id}`, so refresh the list for the current version. There is no partner-editor role implemented here. [Calendar validation][be-calendar], [models][be-feed-models].

An announced major can match before bracket intake and can bypass the upper look-ahead limit; other filters still apply. A positive entrant threshold still needs a known matching bracket count. Explain that exception in the preview rather than marking every distant major as a filter error. [Calendar behavior][be-feed-doc].

Two league issues need a decision outside a mechanical feed-client migration:

1. The current league “Subscribe to Feed” action cannot promise league-standing notifications through the upcoming-event API. The existing `SendLeaderboardUpdateMessage` route is a separate manual communication action, not a subscription replacement.
2. League registration still uses a legacy endpoint. The reviewed `RegisterUserToLeague` action does not have the new account authorization attributes. If this becomes an account-owned workflow, backend ownership enforcement and a supported local-player onboarding path must be defined alongside the frontend fix. Do not infer those protections from the newer bracket-import API. [League controller][be-leagues].

## Implementation sequence and acceptance

### Suggested delivery order

1. **Client foundation and local browser setup:** FE-01, FE-08, ENV-01; extend existing session/CSRF handling, add typed contracts and contextual errors. Resolve FE-03's league entry-point meaning.
2. **User feed workflow:** FE-02, FE-04, FE-06; catalogue → subscription → connection → delivery history → unsubscribe. This closes the largest current feature gap.
3. **Administrative management:** FE-05 and FE-07; include conflict recovery and explicit distinction between deleting a shared feed and unsubscribing one user.
4. **Preview and adjacent flows:** FE-10, FE-09, and a retention decision for FE-11. Preserve existing account/bracket behavior throughout.

### Local browser acceptance

Use the repository's local harness and the committed [Postman collection](../postman/Core.postman_collection.json), [Local environment](../postman/Local.postman_environment.json), and [instructions](../postman/README.md) as the API reference. Start the isolated environment using `scripts/Start-LocalEnvironment.ps1`, following [local setup](local-testing.md). Authorized maintainers need the separately supplied private database fixtures; a public clone is not a complete database bootstrap.

The local harness substitutes external Start.gg/Discord/broker behavior and captures messages at `https://localhost:7028/_local/messages`. It does not establish real Discord OAuth or real webhook delivery. Its seeded feed games include 33945, 48548, and 43868; select actual `/options` values rather than assuming an older fixture uses game 1.

- [ ] A browser at the Angular origin can complete session restore/login/logout and a CSRF-protected feed request without TLS/CORS failures. Refresh retains the session; logout clears protected views.
- [ ] Missing session, rejected CSRF, non-admin actions, and stale versions produce the correct UI response. No unsafe request is automatically replayed.
- [ ] A regular account sees enabled feeds, subscribes idempotently, connects through the local stub, sees the capture and history, and unsubscribes without deleting the shared feed.
- [ ] Two accounts cannot read, connect, or delete each other's subscriptions; direct API access remains rejected even if frontend guards are bypassed.
- [ ] Admin create/edit/disable/delete and calendar create/edit/withdraw work with current versions. Two-tab edits surface 409 and retain the user's draft.
- [ ] Preview covers a two-game parent, multiple brackets of one game, missing bracket time, unknown entrant count, missing artwork, calendar-only entries, empty results, and `hasMore`.
- [ ] Delivery UI covers Connected-but-disabled, Pending, Sent, Failed, Unknown, and unfamiliar statuses. There is no automatic ambiguous resend or precise ETA derived from `nextRunAtUtc`.
- [ ] Account and bracket regressions cover profile preview with no local player, post-link identity adoption, authenticated own-player import, pending/completed/failed processing, explicit retry, multiple paths, and logout during polling.

### QA browser acceptance

Use the same API collection with the committed [QA environment template](../postman/QA.postman_environment.json), keeping account credentials and webhook URLs in private environment values. Browser acceptance remains a separate check from the collection run.

- [ ] Deploy Provider/Dispatcher compatible revisions and require `/health/ready` success before acceptance. Record the reported backend revision and the frontend build revision.
- [ ] Verify the real QA browser origin, secure session cookies, CSRF, account restoration, and role changes; Postman success alone does not prove browser integration.
- [ ] Exercise a regular user's feed subscription and an admin's definition/calendar changes. Verify OAuth only when advertised; otherwise use the supported existing-webhook route.
- [ ] Through an explicitly approved QA subscription/destination, run intake → matching preview → queued delivery → Sent history → observed Discord timeline. A connection acknowledgement alone is not proof of a tournament notification.
- [ ] Validate game headers, bracket-specific dates/times, counts, and registration links in the received message. Confirm unknown times remain blank.
- [ ] Confirm the five-hour policy from controlled tests/history and that overflow remains queued. Do not change production-like cooldown state or reconnect merely to force a faster test.
- [ ] Restore temporary test permissions/data and remove temporary subscriptions if used. Keep Azure as the only QA sender; local testing uses its own environment.

### Backend follow-ups, only if the UI needs these features

- Expose `nextEligibleAt`/retry timing and the minimum-send interval as capabilities if a precise scheduler view is required. Current responses cannot support an exact countdown.
- Expose game-header URLs in options/a public manifest if maintaining a small frontend mapping is undesirable.
- Add a frontend-aware OAuth completion redirect/message if polling a JSON callback is not the desired experience.
- Define league-feed association/ownership semantics before representing league actions as part of the new event-feed feature.

These are proposed follow-ups, not existing endpoints or blockers to the basic catalogue/subscription workflow.

## Commit traceability

The table covers all 27 non-merge commits in the review window. Merge commits are recorded separately below; they are not additional product features.

| Date | Commits | Frontend consequence |
| --- | --- | --- |
| Oct 1 | [`b9fe9fc`](https://github.com/KDotIV/Sengoku-Backend/commit/b9fe9fc), [`3ac426e`](https://github.com/KDotIV/Sengoku-Backend/commit/3ac426e), [`606c864`](https://github.com/KDotIV/Sengoku-Backend/commit/606c864) | Bracket processing/checkpoints and DI work; foundation for async import and players without existing Legends. |
| Oct 5 | [`19e4ebe`](https://github.com/KDotIV/Sengoku-Backend/commit/19e4ebe), [`bc22437`](https://github.com/KDotIV/Sengoku-Backend/commit/bc22437) | Start.gg token-exhaustion handling and bracket onboarding. Preserve loading/failure states; do not assume immediate completion. |
| Oct 9 | [`a3af36f`](https://github.com/KDotIV/Sengoku-Backend/commit/a3af36f), [`74ca7a4`](https://github.com/KDotIV/Sengoku-Backend/commit/74ca7a4), [`ed11c84`](https://github.com/KDotIV/Sengoku-Backend/commit/ed11c84), [`f284ab2`](https://github.com/KDotIV/Sengoku-Backend/commit/f284ab2) | Victory-path work, account/OAuth/registration/bracket contracts, testing cleanup and quieter Discord startup. Much is now implemented in the frontend; league preview assumptions remain stale. |
| Oct 13 | [`9a91681`](https://github.com/KDotIV/Sengoku-Backend/commit/9a91681) | Initial event-feed API. Do not implement this intermediate contract in preference to current shared definitions/subscriptions. |
| Oct 19 | [`2046eae`](https://github.com/KDotIV/Sengoku-Backend/commit/2046eae) | Authenticated Discord integration. Connection is account/session-bound. |
| Oct 20 | [`da5788d`](https://github.com/KDotIV/Sengoku-Backend/commit/da5788d) | Admin-curated shared feeds, user subscriptions, `isAdmin`, and removal of the legacy Core feed routes. Main breaking frontend migration. |
| Oct 22 | [`8b7e06f`](https://github.com/KDotIV/Sengoku-Backend/commit/8b7e06f), [`7810189`](https://github.com/KDotIV/Sengoku-Backend/commit/7810189) | Deployment and Provider/Dispatcher split. Frontend continues to call Provider. |
| Oct 27 | [`4307237`](https://github.com/KDotIV/Sengoku-Backend/commit/4307237), [`d7cb0d4`](https://github.com/KDotIV/Sengoku-Backend/commit/d7cb0d4) | Workflow and player-insert fixes; no separate new frontend feature. |
| Nov 3 | [`bafb52a`](https://github.com/KDotIV/Sengoku-Backend/commit/bafb52a), [`395e503`](https://github.com/KDotIV/Sengoku-Backend/commit/395e503) | Observability and synchronization work. Preserve useful error context without logging credentials or webhook URLs. |
| Nov 4 | [`1dd9e51`](https://github.com/KDotIV/Sengoku-Backend/commit/1dd9e51), [`26cef4a`](https://github.com/KDotIV/Sengoku-Backend/commit/26cef4a) | Event-feed delivery, parent-edition/calendar behavior, broker integration and initial one-hour throttle. That throttle was subsequently replaced. |
| Nov 11 | [`f951e5f`](https://github.com/KDotIV/Sengoku-Backend/commit/f951e5f), [`f8b0c5b`](https://github.com/KDotIV/Sengoku-Backend/commit/f8b0c5b) | QA/local isolation, recovery/testing tooling and private database scaffolding. Frontend needs real browser coverage in addition to the isolated API harness. |
| Nov 11 | [`d22aa25`](https://github.com/KDotIV/Sengoku-Backend/commit/d22aa25), [`c8de361`](https://github.com/KDotIV/Sengoku-Backend/commit/c8de361), [`43e1a15`](https://github.com/KDotIV/Sengoku-Backend/commit/43e1a15) | Game timelines, deployment restart fix and Tekken artwork. Use bracket-aware previews and current header assets. |
| Nov 12 | [`278cbbb`](https://github.com/KDotIV/Sengoku-Backend/commit/278cbbb), [`1d292c4`](https://github.com/KDotIV/Sengoku-Backend/commit/1d292c4) | Five-hour cooldown and matching tests; authoritative policy for new UI copy. |

Merges: [`75af33a`](https://github.com/KDotIV/Sengoku-Backend/commit/75af33a) (October 19), [`a5a2438`](https://github.com/KDotIV/Sengoku-Backend/commit/a5a2438) (October 22), [`c206e16`](https://github.com/KDotIV/Sengoku-Backend/commit/c206e16) (November 3), [`7205342`](https://github.com/KDotIV/Sengoku-Backend/commit/7205342) (November 12). No later commits were present on the reviewed backend branch through November 27.

### Older guidance to interpret carefully

Use the pinned implementation and current contracts above when older notes disagree. In particular, `docs/discord-timelines.md` still says “hourly send limit,” while the November 12 implementation enforces five hours. Older bracket notes predate the current retry/frontend work. Earlier database/key-path instructions also predate the isolated local environment and private-fixture setup. This handoff does not require exposing migrations, removing session/CSRF protection, or moving backend secrets into frontend configuration.

[fe-feed-service]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/services/feeds.service.ts#L27
[fe-feeds]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/components/feeds/feeds.component.html#L1
[fe-routes]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/app.routes.ts#L13
[fe-league-feed]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/components/leaderboard/league-details/league-details.component.html#L13
[fe-overlay]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/components/feeds/feeds-subscribe-overlay/feeds-subscribe-overlay.component.ts#L1
[fe-angular]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/angular.json#L1
[fe-user]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/services/user.service.ts#L10
[fe-errors]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/shared/api-error.ts#L7
[fe-league-register]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/components/leaderboard/league-register/league-register.component.ts#L81
[fe-games]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/components/tournament-finder/tournament-games.ts#L1
[fe-old-runner]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/services/bracket-runner.service.ts#L41
[fe-register]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/components/user/user-register/user-register.component.ts#L1
[fe-startgg]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/components/user/startgg-link/startgg-link.component.ts#L1
[fe-brackets]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/services/player-bracket.service.ts#L1
[fe-runner]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/components/bracket-runner/bracket-runner.component.ts#L1
[fe-user-tests]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/services/user.service.spec.ts#L7
[fe-bracket-tests]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/app/services/player-bracket.service.spec.ts#L12
[fe-env]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/environments/environment-api.ts#L1
[fe-env-prod]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/25409afc8f8fe6249ba6ff20738ef0d90b06c42e/src/environments/environment-api.prod.ts#L1
[be-feed-api]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.API/Controllers/EventFeedsController.cs#L14
[be-feed-models]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuDispatcher.Library/Models/Feeds/EventFeedModels.cs#L6
[be-webhook]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuDispatcher.Library/Services/Feeds/DiscordWebhookConnection.cs#L9
[be-local]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/tests/LocalEnvironment/Program.cs#L45
[be-auth-config]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.Library/Configurations/AccountAuthenticationConfiguration.cs#L24
[be-identity]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.Library/Services/Users/AccountSessionStore.cs#L12
[be-feed-store]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuDispatcher.Library/Services/Feeds/EventFeedStore.cs#L14
[be-delivery]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuDispatcher.Library/Services/Feeds/EventFeedStore.Delivery.cs#L120
[be-calendar]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuDispatcher.Library/Services/Feeds/EventFeedStore.Calendar.cs#L20
[be-filter]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.Library/Models/Feeds/EventFeedFilter.cs#L5
[be-headers]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuDispatcher.Library/Services/Feeds/GameHeaderCatalog.cs#L6
[be-leagues]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.API/Controllers/LeagueController.cs#L168
[be-league-commands]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.Library/Models/Leagues/LeagueCommands.cs#L49
[be-discord-oauth]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuDispatcher.Library/Services/Feeds/DiscordFeedConnection.cs#L1
[be-feed-doc]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/docs/event-feeds.md#L73
[be-ready]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.API/ProviderReadiness.cs#L10
[be-timeline]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuDispatcher.Library/Services/Feeds/DiscordTimelineTemplate.cs#L9
[be-broadcast]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.Library/Models/Feeds/BroadcastLink.cs#L4
[be-events]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.API/Controllers/EventController.cs#L1
[be-exclusights]: https://github.com/KDotIV/Sengoku-Backend/blob/1d292c4bbb7eb7bfc57c47c2eb5676851cabdff2/SengokuProvider.API/Controllers/ExclusiveInsightsController.cs#L1
