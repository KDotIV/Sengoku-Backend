# TV_FGC operator controls through Provider

The commands below are for a **local rehearsal with synthetic data only**. Hosted controls
default to off and have a separate release process.
The Backend checkout supplies the authenticated API and a [PowerShell client](../scripts/Invoke-LocalTvOperator.ps1).
Junes supplies the private fixture, live evidence, schedule transactions, receipts and playback.
The viewer and Admin UI are separate clients.

## Start the two local hosts

Use PowerShell 7.5 or newer for the examples so `-DateKind String` preserves fractional seconds.
Use the pinned .NET SDK, Docker, the [private test SQL](local-testing.md) and the matching Junes
checkout with its private PostgreSQL 16 fixture. These commands start from the Backend repository.
The Junes starter and generated connection file are local artifacts. If missing, obtain the
rehearsal from Junes. Never substitute a hosted URL, a real key or a snapshot.

1. In the first terminal, launch the isolated Junes exercise on its local schema 023. If Junes has already started
   the fixture, use that session. Wait for its readiness message. Never print the connection file.
2. Start the disposable Backend host in a second terminal. It accepts only a synthetic, unexpired
   loopback handoff and pins the Junes certificate. It rejects snapshot mode, supplied databases
   and live Start.gg. Wait for `Local TV operator ready`.
3. Run the requests below in a third terminal. No browser, real user or Postman session is needed.

```powershell
# Terminal 1, if the private Junes fixture is not running
Set-Location ../Sengoku-Junes
dotnet build Sengoku-Junes.sln -c Release --no-restore
pwsh -NoProfile -File artifacts/operator-local/Start.ps1 -Minutes 60

# Terminal 2
pwsh -NoProfile -File ./tests/Run-LocalTests.ps1 -DatabaseRuntime Docker -Configuration Release `
    -Serve -JunesOperatorConnection ../Sengoku-Junes/artifacts/operator-local/connection.json
```

The client only calls `https://127.0.0.1:7028` with the ephemeral certificate pinned in
`.local-e2e/tv-operator/provider.json`. Each invocation signs into the disposable seeded Admin account,
checks the session, gets a new antiforgery token for each POST and signs out. Observe the existing
10 logins per minute limit. Keep decisions and preview tokens in the ignored directory.
Restarting the exercise creates a new operator alias, so recover receipts before stopping.

## Read status and select an airing

```powershell
$cli = './scripts/Invoke-LocalTvOperator.ps1'
$work = '.local-e2e/tv-operator'
function Read-TvStatus {
    & $cli | ConvertFrom-Json -DateKind String
}
function New-TvTarget($game, $window) {
    if (!$window -or $game.scheduleRevision -lt 1) { throw 'Select a current schedule and an exact window.' }
    [ordered]@{
        gameId = $game.gameId
        airingId = $window.airingId
        programId = $window.programId
        expectedScheduleRevision = $game.scheduleRevision
        originalStartsAt = $window.startsAt
        originalEndsAt = $window.endsAt
    }
}
function Save-TvDraft($name, $value) {
    $value | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath "$work/$name.json"
}
$status = Read-TvStatus
$status | Select-Object version,serverTime,apiReady,workerFresh,synchronized,halted,draining
$status.games | Format-Table gameId,state,scheduleRevision,canMarkDelayed
```

`version` is the shared control revision, including zero. Use each game's `scheduleRevision`
and the selected window from `current`, `next` or `windows[]` for seven Eastern dates.
Keep the exact UTC strings. Never substitute a tournament ID, guide version, displayed title
or local wall time for an airing identity. Check API readiness, heartbeat, synchronization and
per-game timestamps separately. A receipt confirms a decision. It cannot establish what a viewer saw.

## Mark delayed and recover the receipt

Choose a game whose current, never-claimed airing shows `canMarkDelayed`. The flag is advisory.
Junes rechecks the claim, five-minute grace, exact window and revisions in the transaction.
The operator supplies a reason, never a stream or a replacement time.

```powershell
$game = $status.games | Where-Object gameId -eq 33945
if (!$game.canMarkDelayed) { throw 'Reload status and review eligibility.' }
$delay = New-TvTarget $game $game.current
$delay += [ordered]@{
    requestId = [guid]::NewGuid().ToString()
    expectedVersion = $status.version
    action = 'markDelayed'
    reason = 'Synthetic organizer confirmed the preceding bracket is still running.'
    confirm = $true
}
Save-TvDraft delay $delay
$delay
```

After reviewing the game, bounds, reason and decision ID, run the change once.

```powershell
& $cli -Action Command -File "$work/delay.json" -ConfirmChange
& $cli -Action Receipt -RequestId $delay.requestId
$status = Read-TvStatus
$status.games | Where-Object gameId -eq 33945
```

The original keeps its reservation. Junes may show a verified same-game live backup, a timed replay
or standby. A verified original reclaims the same airing. A break after a claim cannot authorize
a new delay. The same rules apply across channels. The [Frontend decisions](../../Sengoku-FrontEnd/docs/tv-fgc-delayed-brackets.md)
describe the evidence and player behavior.

## Shorten a future reservation

For one future unclaimed reservation use `editSlot` with the same decision fields and
both new UTC bounds. The new interval must be strictly narrower. The example trims five
minutes from the end. Use an untouched target if you plan a later adjustment.

```powershell
$status = Read-TvStatus
$game = $status.games | Where-Object gameId -eq 48548
$edit = New-TvTarget $game $game.next
$edit += [ordered]@{
    requestId = [guid]::NewGuid().ToString()
    expectedVersion = $status.version
    action = 'editSlot'
    startsAt = $game.next.startsAt
    endsAt = ([DateTimeOffset]$game.next.endsAt).ToUniversalTime().AddMinutes(-5).ToString('o')
    reason = 'Synthetic organizer confirmed a shorter future slot.'
    confirm = $true
}
Save-TvDraft trim $edit
$edit
```

After review, run `& $cli -Action Command -File "$work/trim.json" -ConfirmChange`.
An active slot cannot be shortened. Overruns require the separate preview workflow.

## Preview and confirm a schedule adjustment

Select all affected targets from one fresh status. Use one proposal for all games and
dates. The example moves two future reservations by five minutes. Review the chosen
dates before proceeding. Never use this action to replace an active broadcast.

```powershell
$status = Read-TvStatus
$changes = foreach ($id in 49783,107706) {
    $game = $status.games | Where-Object gameId -eq $id
    $change = New-TvTarget $game $game.next
    $change.startsAt = ([DateTimeOffset]$game.next.startsAt).ToUniversalTime().AddMinutes(5).ToString('o')
    $change.endsAt = ([DateTimeOffset]$game.next.endsAt).ToUniversalTime().AddMinutes(5).ToString('o')
    $change
}
Save-TvDraft proposal @{ expectedVersion = $status.version; changes = @($changes) }
$review = & $cli -Action Preview -File "$work/proposal.json" | ConvertFrom-Json -DateKind String
$review | Select-Object serverTime,expiresAt,expectedVersion
$review.changes | Format-List
$review.impacts | ConvertTo-Json -Depth 8
```

Review **every** before/after segment, including replay and gap changes, Eastern programming
date and exact UTC bounds. A preview makes no schedule change. If the review expires, any
version changes, or a claim interferes, reload status and preview again. Junes owns the
two-minute token and binds it to the actor, proposal and state. Keep it private.
An API restart can invalidate an uncommitted preview. Always use the returned `expiresAt`.

Only if the entire plan is acceptable, copy the returned changes in order and confirm once.

```powershell
$commit = [ordered]@{
    requestId = [guid]::NewGuid().ToString()
    expectedVersion = $review.expectedVersion
    changes = $review.changes
    previewToken = $review.previewToken
    reason = 'Synthetic overrun reviewed across all affected channels and dates.'
    confirm = $true
}
Save-TvDraft reviewed $commit
& $cli -Action Commit -File "$work/reviewed.json" -ConfirmChange
& $cli -Action Receipt -RequestId $commit.requestId
$status = Read-TvStatus
```

There is no automatic extension. Confirming applies the entire reviewed plan or none of it.
Keep every active broadcast protected. Only Junes can validate an extension of a confirmed
original with the same start. Never follow a conflict with a partial set of edits.

## HTTP contract and recovery

All routes below use `/api/admin/junes/operations` and a current BattleLedger Admin cookie.
Each POST, including the read-only preview, requires JSON, a valid `X-CSRF-TOKEN` and
the matching CSRF cookie. Provider resolves the account and role before parsing the body.
The login sequence uses `GET /api/user/Csrf`, protected `POST /api/user/Login`,
`GET /api/user/Session`, then a new CSRF read after authentication.
Browser clients can reuse that token while the session and identity remain unchanged.
Discard it on login, logout, account or role change, or CSRF rejection. Obtain a valid
token before the next deliberate submission. Never automatically replay a write.

| Method and path | HTTP 200 body |
| --- | --- |
| GET `/status` | Control, Worker and per-game status. Provider omits `latest` across gateway revisions. |
| POST `/commands` | Receipt for `markDelayed` or `editSlot` only. |
| GET `/receipts/{requestId}` | Original receipt for the same authenticated operator, even after later decisions. |
| POST `/adjustments/preview` | Server clock, expiry, token, control version, ordered changes and impacts. |
| POST `/adjustments/commit` | One `adjustSchedule` receipt for the entire confirmed proposal. |

Require exact camel-case fields and JSON types. Use nonempty UUIDs, exact UTC bounds
(`Z` or `+00:00`, microsecond precision), 1–32 distinct targets, and a nonblank reason of
at most 300 characters without control characters for changes. Preserve false and zero.
Receipt fields are `requestId`, `version`, `action`, `halted`, `refreshVersion` and `serverTime`.

| HTTP | Operator response |
| --- | --- |
| 400 / 413 / 415 | Check CSRF, fields, bounds, confirmation, 32 KiB limit and JSON media type. |
| 401 / 403 | Check the session, current Admin access and exact site origin. Client role and operator headers have no effect. |
| 404 on receipt | No receipt available to this actor. Check identity, availability and status. This alone cannot prove an uncertain write failed. |
| 409 | Reconcile the original receipt and current status. Review a new decision or preview if necessary. |
| 502 / 503 / 504 or interrupted response | Treat any write as uncertain. Read its receipt and status. Check the audit trail before further action. |

Never regenerate a request ID or automatically replay an uncertain write. Recover the
original UUID from the saved draft. Junes checks idempotency against the actor and
decision. A changed actor or command cannot reuse the decision.

Stop the Backend exercise with Ctrl+C in terminal 2 or remove only its temporary
`.local-e2e/tv-operator/provider.json` readiness marker. Stop the Junes exercise using
`New-Item -ItemType File artifacts/operator-local/stop.request` from the Junes root.
Discard private drafts after reconciliation.

## Live network read

**AUD-04, disabled by default.** `GET /api/admin/junes/operations/active-networks`
returns the currently active external TV read addresses to a signed-in Admin.
It takes no parameters or body. The caller needs the same origin and current
account checks as status. Provider derives the operator alias and makes a single
authenticated `GET /internal/v1/operations/active-networks` to Junes.
This read has a separate switch and never appears in status, receipts or the public
guides. It cannot change the schedule or renew an address. There is no Frontend change.

Junes observes external addresses on admitted TV reads, including failed reads.
Shared networks can represent several people. A changing address can represent
the same person more than once. Prefetches and probes can register without playback.
Junes keeps one live entry per address in process memory. A new admission refreshes
that entry for five minutes. Expired entries are excluded on read and swept when idle.
A restart discards the list. There is no historical lookup.

A successful response has exactly two fields, `serverTime` and `networks`. Each row
contains only `address` (canonical IPv4 or IPv6) and `expiresAt` (UTC). A valid empty
array means no eligible addresses. Both hops require `Cache-Control: no-store`.
The service rejects duplicates, out-of-order rows, stale timestamps, unknown fields,
more than 2,048 rows or a response over 256 KiB. Provider removes entries that
expired in transit. Clients must discard expired rows and clear results when
access ends. A server cannot retract a response a client already saved.
Never record bodies, addresses or lookup values in URLs, logs, telemetry, exports or
screenshots. Normal request telemetry can record access and HTTP outcome.

| HTTP | Meaning for this read |
| --- | --- |
| 400 | Remove the query string or request body. |
| 401 / 403 | Check the session, current Admin role and exact allowed origin. |
| 502 | Provider rejected invalid or stale data. |
| 503 | Disabled, warming, incomplete, over capacity or upstream unavailable. |
| 504 | The gateway timed out. |

Treat failures as unavailable. Do not reuse an old result or infer zero.
The independent private workbook consumes only Junes aggregate minute reports.
Its active count covers five complete minutes with an ingestion delay. Peak is the
highest complete five-minute count today. Day and Monday–Sunday week totals use
independent Eastern calendar counts. These measures can differ from the live GET.
Existing infrastructure access logs have separate retention settings. This feature
does not read them or change those settings.

### Local rehearsal

Use the isolated Junes Development fixture with `OperatorControls:Enabled`,
`NetworkActivity:Enabled` and `NetworkActivity:AdminListEnabled`. The rehearsal
requires a loopback listener and caller. It cannot verify hosted topology.
Add `-TestLiveNetworks` to the disposable Provider startup command above. This opts
the fixture into `Junes:Operations:LiveNetworksEnabled`, which otherwise defaults
to false even when schedule controls are enabled. No QA database or Azure access is needed.

```powershell
./scripts/Invoke-LocalTvOperator.ps1 -Action NetworkCheck
```

The helper signs in to loopback, verifies the Admin session, performs one GET and
signs out. It prints only the status, cache check and count. Expect HTTP 503 during
the first five minutes. Run it again after warm-up. In a loopback-only exercise,
expect HTTP 200 and a count of zero. Synthetic nonempty responses are covered in
`JunesOperationsChecks`. Follow the shutdown steps above. Keep hosted activation
separate pending review of trustworthy ingress, single-instance coverage, access
and data handling. A Provider flag alone cannot enable a hosted list.

### QA release sequence

1. Deploy Provider and Dispatcher together with the live list still disabled.
   Verify the same revision on both hosts and a completed sanitized snapshot.
   Existing schedule controls and the VIP editor stay independent.
2. Coordinate Junes' single-instance and overlap checks, trusted ingress, HTTP log
   retention and tracing review before activation. Avoid concurrent restarts.
   Stop if Junes cannot establish complete coverage or a quiet window.
3. After Junes verifies the gateway and the aggregate feed, enable only the Provider
   live-read switch in the agreed window. Check readiness and denial without reading
   a real list. The existing Admin status check does not validate list availability.
   Keep the private workbook restricted to the four count metrics.
4. An authorized operator must use the current Admin session and exact BattleLedger
   origin. The local helper cannot access QA. Do not relax the origin restriction
   or send private responses through a history-saving client. To suspend list
   access, disable only the Provider live-read switch and coordinate stopping the
   in-memory list with Junes. Leave the independent schedule switches intact.

### December 20 local verification

The disposable PostgreSQL 18 Provider and Junes schema 023 fixture used pinned
loopback HTTPS and a synthetic signed-in Admin. The first read returned HTTP 503
during warm-up. At 13:49:46 UTC the same route returned HTTP 200 with `no-store`
and an empty list, as expected with only loopback traffic. Nonempty IPv4 and IPv6
responses were tested separately with synthetic inputs at both service boundaries.
Junes verified expiry and renewal. Provider verified role and session removal,
expired rows in transit, invalid snapshots, response bounds and telemetry exclusion.
All six Backend regression suites, 63 release automation checks and isolated
database and HTTPS checks passed. The workbook preview passed offline schema and
KQL analysis. No hosted query, collection or publication was part of the rehearsal.

### December 20 QA verification

After the [PR #46 snapshot](local-database-artifacts.md#hosted-snapshot-from-53f0676),
Junes enabled network monitoring and the live list on the single QA API
instance. Provider enabled the Admin read after the first complete five-minute
sample. Both Backend hosts remained ready on `53f0676`. The signed-out check
returned HTTP 401 with `no-store`. Junes verified a signed-in Admin read and
logout. Provider telemetry confirmed one successful authenticated read at
14:54:51 UTC. No addresses or identities are included in this record.

The private workbook reports active, peak, daily and weekly counts only.
The new snapshot needs no hosted configuration changes. Synthetic local
Admin checks expect HTTP 503 for both status and the network read with
the default local settings.

## Service boundary and release gates

- All routes under `/api/admin/junes/operations` require a current Admin
  session and exactly one `Origin: https://battleledger.io`. That origin must also be in
  `Authentication:AllowedOrigins`. Other account origins retain their existing account
  access. They receive no credentialed operator CORS grant. Provider rejects an otherwise
  valid Admin request with a missing, duplicate or different origin with HTTP 403 before
  calling Junes. An absent or revoked session receives HTTP 401. The origin check cannot
  establish identity. Each POST still requires the session's valid `X-CSRF-TOKEN`.
- Only the disposable test executable supports the local Angular proxy at
  `https://localhost:4200` and loopback CLI requests without an Origin header.
  Neither exception is part of a deployed Provider.
- `Junes:Operations:Enabled` defaults off independently of VIP administration.
  Enabling needs the configured HTTPS `Junes:VipAdmin` origin and gateway credential,
  plus `Junes:Operations:OperatorAliasKey`, a separate random 32-byte secret encoded as 64 hex
  characters. Keep it stable across Provider instances and restarts. Rotation changes actor
  aliases and requires an explicit receipt recovery plan.
- Only Provider creates `X-Junes-Admin-Key` and the opaque `X-Junes-Operator-Id` on
  `/internal/v1/operations` requests. Verify exclusive custody before activation. No incoming
  cookies, role assertions, gateway headers or tokens are forwarded. Responses are uncached.
- Provider event 8402 and the private `JunesOperatorDecision` operation correlate trusted
  account, request UUID, action and outcome. Group by UUID and account when reconciling.
  Junes stores the decision and reason. Never export reasons, aliases, preview tokens,
  credentials or complete bodies. Verify the hosted audit path separately before rollout.
- Hosted QA controls were enabled on December 20, 2026 after the
  [PR #45 capture](local-database-artifacts.md#hosted-snapshot-from-32c7ce4).
  The signed-in Admin saw all eight channels and a synchronized Worker.
  Local snapshot checks leave hosted settings unchanged. Follow the
  [snapshot reader and policy checklist](local-database-artifacts.md#junes-023-snapshot-policy)
  before any capture-triggering release. Keep the operator rehearsal on synthetic data.
  Validate `missedStart=1&corrections=2` on both viewer surfaces for moved bounds before
  enabling adjustments. Reload old viewer tabs and reopen pop-outs before relying on moves.
  For a new activation, check for pending work and a persisted halt in an approved
  quiet window. Enable the Worker first and verify a fresh heartbeat and synchronized
  state. Enable the Junes API next and Provider last. Verify signed-out denial
  and signed-in Admin status without issuing a command. Keep real schedule
  changes separate from deployment checks.

## Local verification on December 19, 2026

The Provider HTTPS client signed into an isolated Backend PostgreSQL 18 database.
Junes used PostgreSQL 16 and a synthetic control heartbeat. The test used no viewer
traffic or hosted secrets. The six Backend harnesses, library automation and disposable
database and HTTPS integrations passed. HTTP tests checked two Admin identities, privacy,
CSRF, subscriber denial, revoked sessions, receipt ownership, malformed input, conflicts and no retries.

On fixture 022, game `33945` changed from reserved to backup replay at version 1 with
the same airing and end. Protected `43868` returned 409. The future `49783` trim advanced
to version 2. A stale command returned 409 and the original delay receipt was still
retrievable. Junes separately verified original reclaim with synthetic polls.

On a fresh fixture 023, previewing games `49783` and `107706` returned four live, replay
and gap impacts across December 19 and 20 Eastern. A mixed move including protected
`43868`, a changed proposal and an expired preview each returned 409. All revisions
were unchanged. A fresh preview and a separate confirmation returned one
`adjustSchedule` receipt at control version 1. Both windows moved five minutes later,
kept their airing and program IDs and advanced their schedule revisions exactly once.
The other six games kept their windows and revisions. A stale commit returned 409.
The same Admin recovered the exact receipt through a new signed-in session.

Backend sent both teams the local acceptance result for Frontend scaffolding.
The fixture was stopped. No hosted rollout or real broadcast changes were performed.
