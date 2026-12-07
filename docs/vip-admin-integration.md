# BattleLedger VIP administration: backend and frontend handoff

Provider implements the browser-facing VIP proxy using the existing BattleLedger account
session. The server-derived `Admin` role (the `sengoku_admin` permission) and a valid account
ID are required before MVC binds request data. Junes remains the registry owner. The frontend
editor is implemented at `/admin/vip-sources`; its browser deployment acceptance remains
separate. PR #15 merged as `861ad53b128aedf8da860b1c2afdd5377dbbaacc`; later Junes handoff
`57b1938` records real QA proxy read/write, security and gateway-audit acceptance. The
human-administrator audit follow-up is now implemented and verified on QA at `45034ae`,
as recorded below. Junes discovery polling remains disabled.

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

## Session and CSRF flow for the implemented form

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
`X-Junes-Admin-Key`, user IDs or role headers from the form. The feature belongs in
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
administrator ID, source key, accepted version, request ID and trace ID. The human-audit
follow-up exports a separate accepted-save operation through the existing private Azure
Monitor pipeline; general `ILogger` text is not forwarded. String audit fields normalize
line endings, and narrowly typed metadata formatters reject invalid values. Junes separately
audits the gateway identity and persisted definition/version. A lost acknowledgement may
leave only the Junes audit, which must be reconciled when investigating ambiguous writes.

Before activation, deploy the reviewed Backend change and Junes API, apply the private
migrations and runtime grants required by that exact Junes build through the migration
identity, verify readiness/TLS and supply the matching secret. Migration 004 introduced
the VIP registry; this proxy needs no Backend SQL migration or additional package dependency.
The current Junes [schema-5 deployment record][junes-deployment] confirms private
`Sengoku.Junes.DatabaseAssets 1.0.0-rc.3` migration 005 and `grant-content-eligibility.sql`
were applied to QA, with both hosts verified at `873f71d` on December 6. That supersedes
the initial schema-4-only note. See [current Junes context](current-context.md#junes-integration-and-rollout).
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
Those original deployment checks did not exercise the optional Junes gateway. The later
[Junes acceptance record][junes-vip] documents the following December 6 QA results:

- Matching server-only gateway configuration and authenticated Admin registry GET passed.
- At 20:00 Eastern, an explicitly approved synthetic source was created disabled, edited,
  briefly enabled and disabled at versions 1–4 while Worker polling stayed disabled.
  Independent reads matched each accepted complete document. Duplicate/stale writes returned 409.
- Anonymous/revoked/expired sessions returned 401; an ordinary user and forged-role attempts
  returned 403. Missing, invalid and another session's CSRF token returned 400. Reads verified
  no registry changes from denied/conflicted requests.
- Junes persisted exactly four gateway audit rows for those versions, attributed to
  `sengoku-backend`. One disabled synthetic source and one synthetic regular-user account remain.

These are Junes' recorded deployed HTTP/database checks, not tests rerun by this Backend
handoff update. They do not prove zero upstream calls, browser cookie/CORS/SameSite behavior,
frontend UI acceptance or the human audit exporter. Source activation and polling remain
separate choices. Do not replay the historical PUTs or assume their old version is still current.

## Human-audit export follow-up

Junes found that the informational `ILogger` event 8401 was not included in the operation
exporter, and no human event from its acceptance run was retrievable. The existing Junes
gateway audit cannot substitute for the human administrator's identity.

The Backend fix emits an independent final `Sengoku.Operation` custom event with
`Title=VipSourceSaved` and `Status=Succeeded` immediately after a validated Junes save
acknowledgement. It also works when the concrete service is called without HTTP middleware.
It preserves the HTTP trace when present and gives standalone callers a new trace.
Selective `AddJunesVipAdmin` registration includes the required audit dependencies and
preserves an explicitly registered policy/sink; it does not start diagnostic workers or
capture general logs. Direct service consumers must supply `OperationLogger`. See
[library registration](library-packages.md#minimal-host-registration).

| Exported field | Meaning |
| --- | --- |
| `Data.EventCode` | `8401` |
| `Data.AdministratorUserId` | Positive account ID resolved from the authenticated Admin principal |
| `Data.SourceKey` | Canonical key of the acknowledged source; at most 80 characters |
| `Data.Version` | Positive version returned by Junes, not the submitted version |
| `Data.RequestId` | Normalized, bounded server request identifier |
| `customDimensions.TraceId` | W3C trace correlation, also present on the retained legacy log event |

The record contains no source definition, credentials, cookies, CSRF token, gateway key,
upstream body or arbitrary logging state. Rejected/invalid requests, conflicts, malformed
acknowledgements and ambiguous transport failures do not emit an accepted-save record.
Uncertain writes still require read/reconcile; telemetry does not trigger a retry.

The existing destination is Application Insights **`sengoku-alexandria-qa`** in resource
group **`Alexandria`**, queried through its `customEvents` table. A read-only preflight
confirmed the configured connection and readable Provider operation events. No new Azure
resource, database migration, gateway credential or permission grant is required by this fix.
Use the query in [operation logging](operation-logging.md#accepted-vip-administration).
Restrict access to these human identifiers through the existing monitoring permissions.

This is retained operational telemetry with SDK batching and offline retries, **not a
transactionally guaranteed audit store**. Ingestion limits, exhausted queues/storage or
process failure can lose records; business saves are not rolled back on an exporter failure.
Do not call it lossless or infer a failed save from a missing event. Stronger transactional
delivery would require a separate persistence/reconciliation design across the two services.

### Verified QA acceptance — December 6, 2026

The owner approved deployment and one unchanged save of the existing disabled synthetic
source. Backend commit [`45034ae`](https://github.com/KDotIV/Sengoku-Backend/commit/45034ae4cdccaa7dbc0b67ef960e82fa1433fb98)
passed both [Provider deployment/readiness](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47737910663)
and [Dispatcher deployment/readiness](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47737910603).
Independent readiness checks confirmed both hosts on that exact revision; Dispatcher
readiness used its existing service authentication.

At **21:58 Eastern**, the CLI used the owner's existing QA Admin session, freshly obtained
CSRF, and a freshly read complete source definition. The session was handed off through a
one-use loopback Postman request and stored with Windows user encryption; no account password
was exported. The verifier deleted the encrypted handoff afterward and did not log out or
revoke the shared Postman session. It never retried a PUT.

| Deployed request | Result and observed state |
| --- | --- |
| Anonymous complete PUT | 401; fresh registry read unchanged |
| Admin complete PUT without CSRF | 400; fresh registry read unchanged |
| Admin + CSRF unchanged disabled definition at version 4 | 200, accepted version 5; independent read matched every field |
| Admin + CSRF deliberate old version | 409; version 5 and its definition remained unchanged |

Read-only repeatable-read database checks confirmed exactly **one new Junes audit row**:
five total versions, all attributed to gateway `sengoku-backend`. The version-5 definition
SHA256, excluding version, matched version 4. The VIP and corresponding broadcast remained
disabled. Gateway and request timestamps were consistent within the checked five-second
cross-host clock tolerance; key, version and definition provide the exact persisted match.

Application Insights `sengoku-alexandria-qa` / `customEvents` retained exactly one matching
`VipSourceSaved` / 8401 success. Its administrator ID matched the server's authenticated
Session response; source key and version matched the new Junes row. Its request ID was
present, and its trace matched the successful HTTP request and retained request operation.
The three denied/conflicted request traces had their expected HTTP outcomes and **no
accepted-save event**. Junes' table has no human/trace fields: the cross-service match uses
source key, accepted version, definition and time, with human attribution supplied by Provider.

Final Azure configuration verification at **22:01 Eastern** confirmed
`Broadcasts__Enabled=false` on the Junes Worker. No migration, gateway permission, source
activation, ownership change or polling change was performed. Safe detailed evidence remains
in the Git-ignored `.local-e2e/vip-audit-rollout/` directory. This closes the human-audit
acceptance gap from Junes `57b1938`; frontend browser acceptance and stronger transactional
audit delivery remain separate concerns.

The [automatic release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47738523943)
also passed: three libraries and the sanitized QA database artifact were published at
`1.0.0-ci.1796611550.g45034ae4cdccaa7dbc0b67ef960e82fa1433fb98`, with downloaded-byte and
clean-consumer checks. Publication does not upgrade Junes' consumer pins.
The [duplicate release trigger](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47738525966)
reused all three identical packages and the existing snapshot without another QA capture.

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

The December 6 follow-up passed the Release solution build, all six regression harnesses,
48 library release automation checks, and the isolated Docker PostgreSQL/production HTTPS
suite. New checks cover accepted-only audit packages, exact human identity/version/trace,
denials and ambiguous acknowledgements, typed metadata rejection, real Azure SDK serialization
against local ingestion, and selective VIP registration with default/custom audit dependencies.
All three libraries also passed local package-content, dependency, locked-restore and clean
consumer startup/shutdown checks using test-only version `0.0.0-vip-audit.20261206.1`;
those packages were not uploaded.
Those local results are separate from the subsequently completed deployed acceptance above.

[junes-vip]: https://github.com/KDotIV/Sengoku-Junes/blob/57b193849024e898e1dd2d6ef460f0d434ecc5c8/docs/vip-admin-handoff.md
[junes-deployment]: https://github.com/KDotIV/Sengoku-Junes/blob/57b193849024e898e1dd2d6ef460f0d434ecc5c8/docs/worker-azure-deployment.md
