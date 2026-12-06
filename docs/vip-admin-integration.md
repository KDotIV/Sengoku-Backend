# BattleLedger VIP administration: backend and frontend handoff

Provider implements the browser-facing VIP proxy using the existing BattleLedger account
session. The server-derived `Admin` role (the `sengoku_admin` permission) and a valid account
ID are required before MVC binds request data. Junes remains the registry owner. The frontend
form is deferred. PR #15 merged as `861ad53b128aedf8da860b1c2afdd5377dbbaacc`;
both Backend QA deployment/readiness workflows succeeded for that revision. This does not
prove Junes connectivity, migration 004, gateway activation or polling readiness.

## Browser contract

| Method and route on Provider | Result |
| --- | --- |
| `GET /api/admin/vip-sources` | Array of at most 100 complete definitions, including edit versions |
| `PUT /api/admin/vip-sources/{key}` | Create or replace one definition; returns its new version |

GET is read-only. Use PUT with `enabled=false` to disable an entry; no DELETE route exists.
The route key must exactly match the body key. Keys are lowercase letters, digits and hyphens,
1–80 characters. Treat them as stable identifiers.

```json
{
  "key": "synthetic-weekly",
  "name": "Synthetic weekly local",
  "kind": "twitch",
  "externalId": "syntheticlocal",
  "timeZone": "America/New_York",
  "enabled": true,
  "windows": [
    { "dayOfWeek": 3, "startsAt": "19:00", "durationMinutes": 240, "gameId": 43868 }
  ],
  "version": 0
}
```

This is a synthetic example, not an approved broadcaster. `kind` is `twitch`,
`youtube_channel` or `youtube_video`. Supply a canonical Twitch login or YouTube channel/video
ID, never a URL. Names contain 1–200 characters. Use an IANA timezone, including `UTC`.
There may be 0–21 weekly windows: Sunday=0 through Saturday=6, local `HH:mm` start,
1–1440 minute duration, and a positive enabled Junes game ID or `null` for unknown game.
The Junes service checks enabled game IDs and owns scheduling, DST handling and persistence.
Expected windows influence polling; they cannot by themselves establish that a stream is live.

Every top-level field shown above is required, including `enabled`, `windows` and `version`.
Each window requires `dayOfWeek`, `startsAt` and `durationMinutes`; `gameId` may be omitted or
null. Missing required fields return 400 instead of silently defaulting to false or zero.
Explicit `enabled=false`, `version=0` and Sunday `dayOfWeek=0` remain valid. Incomplete Junes
responses return 502 and must not be used as replacement documents.

Create with version 0. Save the returned version and send it on the next edit, including
disable. A stale version or reserved key returns 409; reload and reconcile instead of silently
overwriting. The source document is replaced in full, so retain unchanged fields and windows.

## Session and CSRF flow for the future form

1. Use the existing Provider account login. Send `credentials: "include"` on browser requests.
   The session cookie stays HttpOnly; do not copy it into local storage or request bodies.
2. Fetch `GET /api/user/Csrf` with credentials. It returns `{ "requestToken": "..." }` and sets
   the HttpOnly antiforgery cookie. Refresh the request token after login or a change of identity.
   Login itself continues to require CSRF through the existing account flow.
3. List sources with the GET route above. Send the current request token as `X-CSRF-TOKEN`
   plus `Content-Type: application/json` on PUT. Keep the request token in memory.
4. Show administrator-only navigation using the existing session response. Hiding a control
   is presentation only; Provider independently checks authorization for every request.
5. Use the public Junes `GET /api/tv/channels` catalog for enabled game options and explicitly
   offer “Unknown game.”
   Provide fields for provider identity, name, timezone, enabled state and weekly windows.
   Show version conflicts and let the administrator reload before resubmitting.
6. Do not automatically retry a save. After a timeout/network error or ambiguous server
   failure, fetch the list and compare the saved version and fields before offering another save.

Browser calls target Provider, never the internal Junes gateway. Never request, store or send
`X-Junes-Admin-Key`, user IDs or role headers from the form. The future feature belongs in
BattleLedger at `https://battleledger.io` / its approved Azure Static Web Apps deployment.
Keep explicit HTTPS origins in `Authentication__AllowedOrigins`; no wildcard credentials.
Use the existing cookie SameSite deployment policy and Data Protection ring. Cross-site
hosting may require the existing `None` setting with Secure cookies; test the actual browser
deployment and third-party-cookie behavior before release.

| Status | UI behavior |
| --- | --- |
| 200 | Use the returned registry or saved definition/version |
| 400 | Invalid body, source fields or CSRF; show a safe validation message and allow correction |
| 401 | Missing, invalid or revoked session; use the existing sign-in flow |
| 403 | Authenticated account lacks administrator permission |
| 409 | Stale edit/reserved key; reload and reconcile |
| 413 | Request exceeds the 32 KiB body limit |
| 502 | Invalid/oversized upstream response; read the current state before another save |
| 503 | Proxy disabled, upstream unavailable or service credential rejected; no browser key prompt |
| 504 | Upstream timeout; the write outcome may be unknown, so reconcile first |

Application errors use Problem Details; MVC validation and antiforgery can return different
400 bodies. Provide a safe fallback when a body is empty or cannot be parsed. Do not display
raw HTML or arbitrary upstream text. Successful/admin action responses are marked no-store.

## Service configuration and operation

Supply these through deployment configuration/secret references, not tracked appsettings:

| Setting | Purpose |
| --- | --- |
| Provider `Junes__VipAdmin__BaseUrl` | HTTPS Junes origin only, without a path, user info, query or fragment |
| Provider `Junes__VipAdmin__GatewayKey` | Server-only random credential, 32–512 printable ASCII characters |
| Junes `VipAdmin__GatewayKey` | The same credential, distinct from account, Dispatcher, database and feed credentials |

Both Provider settings absent means disabled: authorized requests return 503 without any
outbound call. Partial/invalid configuration fails startup validation. Redirects are disabled;
the client uses only `/internal/v1/vip-sources/` and the validated, encoded key child.
Browser cookies, CSRF tokens and role headers are never forwarded. HTTP client logging is
disabled for this client, and upstream response bodies/credentials are not included in errors.

Each request has a ten-second deadline including body reading, a 1 MiB response limit and a
single send with no automatic retry. Caller cancellation propagates. Upstream 400 and 409 keep
their meaning; service authentication failures and other failure statuses become safe 503s.
Invalid responses become 502; deadline expiration becomes 504. A failed acknowledgement is
not proof that Junes failed to commit.

Provider emits structured `VipSourceSaved` event 8401 after a confirmed save: authenticated
administrator ID, source key, accepted version, request ID and trace ID. String audit fields
normalize line endings before logging; invalid source keys are still rejected before any call.
Retain these information logs in the normal operational sink with appropriate access controls.
Junes separately audits the gateway identity and persisted definition/version. A lost acknowledgement may leave only
the Junes audit, which must be reconciled when investigating ambiguous writes.

Before activation, deploy the reviewed Backend change and Junes API, apply the private
migrations and runtime grants required by that exact Junes build through the migration
identity, verify readiness/TLS and supply the matching secret. Migration 004 introduced
the VIP registry; this proxy needs no Backend SQL migration or additional package dependency.
At the December 6 context review, Junes `c317e34` pins
`Sengoku.Junes.DatabaseAssets 1.0.0-rc.3` and requires migration 005 plus
`grant-content-eligibility.sql` for schema-5 readiness. Its deployment record says those
changes are not yet applied to QA. The recorded healthy schema-4 Worker is not proof that
the newer build is ready. See [current Junes context](current-context.md#junes-integration-and-rollout).
VIP windows remain discovery hints; fresh liveness, an unambiguous game and positive
tournament/podcast evidence are independently required for public live results. Enabling
a VIP does not approve every session, and the Provider DTO is unchanged by that gate.
Keep discovery opt-in and provider credentials/source review as separate rollout gates.
Restrict the internal gateway's network exposure where deployment permits. No live verification,
production key continuity, QA migration or deployed compatibility is claimed by local tests.

## Postman administration and rollout status

Use [the Postman VIP workflow](../postman/README.md#junes-vip-source-administration) to insert,
load, replace or disable sources through Provider. No Junes URL or gateway key is needed in
Postman. The standard local launcher uses a synthetic in-memory Junes transport; its registry
is reset on restart and is not the Junes PostgreSQL database. QA saves persist in Junes only
after the service integration is configured and verified.

The merged PR #15 revision has successful [Provider QA deployment/readiness](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47663773496),
[Dispatcher QA deployment/readiness](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47663773462)
and [automatic library publication](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47664257153).
These checks do not exercise the optional Junes gateway. Before real source insertion, verify
Junes readiness and TLS, migrations/grants for its deployed version, and matching server settings.
Then use an admin session to list the registry. A 503 may mean the optional integration is
unconfigured; do not work around it by putting the gateway credential in Postman.
Enabling sources/discovery and supplying provider credentials remain separate rollout choices.

## Verification

`VipAdminProxyChecks` runs through HTTP middleware and MVC with production CSRF registration.
It covers anonymous/non-admin/malformed identities before body validation, missing/invalid/
identity-mismatched CSRF, zero denied upstream calls, fixed forwarding, versioned results,
required JSON members and explicit false/zero values, safe upstream errors, response bounds,
cancellation, disabled configuration and single sends.
The Provider security inventory requires the new controller's explicit Admin role.
Audit tests reject invalid keys without logging accepted changes and verify that CR/LF and
Unicode line separators cannot forge multiline correlation fields. The initial scan of
commit `912466a` traced a route key to the structured log (`cs/log-forging`). The fix sanitizes
at the log boundary as well as retaining canonical input validation; no rule is suppressed.

`VipSessionChecks` uses the production Provider bootstrap, real login/session storage in
disposable PostgreSQL and HTTPS with a pinned synthetic certificate. It covers anonymous,
ordinary-user, revoked and forged sessions with empty/null/malformed/valid bodies; missing
and invalid CSRF; create/list/conflict/disable; and no denied upstream effects. Only the Junes
transport is synthetic. Existing external service substitutes remain isolated.

Run the six regression harnesses and PostgreSQL/HTTPS integration through
`tests/Run-LocalTests.ps1`, then package/consumer checks through
`scripts/Build-LibraryPackages.ps1`. See [local testing](local-testing.md).
CodeQL, deployment and real Junes connectivity are separate checks.
