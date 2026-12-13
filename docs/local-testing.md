# QA and local testing

QA delivery belongs to the Azure `sengoku-dispatcher` App Service. A locally started Dispatcher refuses the QA database, even when delivery flags are disabled: webhook connections also encrypt values and must go through Azure. Provider retains session authentication, ownership checks and CSRF.

## Start an isolated local environment

Prerequisites: the .NET 10 SDK specified in `global.json` (10.0.404 or a newer 10.0.4xx servicing patch), PowerShell 7.4 or newer, and Docker. Run `dotnet --version` from the repository root to verify SDK selection. The default launcher restores the pinned private database artifact; see [artifact access and first download](local-database-artifacts.md). Azure CLI with private feed Reader access is needed for the first download.

From the repository root:

```powershell
pwsh ./scripts/Start-LocalEnvironment.ps1
# Disposable deterministic fixture alternatives:
pwsh ./scripts/Start-LocalEnvironment.ps1 -Mode Fixtures -DatabaseRuntime Docker
pwsh ./scripts/Start-LocalEnvironment.ps1 -Mode Fixtures -DatabaseRuntime Native -PostgresBin 'C:/Program Files/PostgreSQL/18/bin'
```

Snapshot mode preserves a Docker volume between launches, with a random password and loopback-only port. Ctrl+C stops the API hosts; use `scripts/LocalDatabase.ps1 -Action Stop` to stop the database or `-Action Reset` to discard local changes and restore the artifact. It never connects to QA. Fixture mode creates and removes a disposable database instead. Explicit `Auto` prefers installed native tools; Docker is the default. Both modes keep private settings/logs under ignored `.local-e2e/`.

| Local service | Address / credentials |
| --- | --- |
| Provider | `https://localhost:7028` |
| Dispatcher | `http://127.0.0.1:7081` (requires a test-only internal key) |
| Synthetic administrator | `admin@local.test` / `LocalOnly-12345!` in fixture mode and the pinned snapshot |
| Captured digest payloads | `GET https://localhost:7028/_local/messages` |

The launcher generates a temporary self-signed HTTPS certificate without changing your trust store. In Postman, disable certificate verification **for local requests only**; keep it enabled for QA. Session and antiforgery cookies remain Secure and HttpOnly. See [the Postman guide](../postman/README.md).

The Core Postman collection is privately supplied and Git-ignored. The tracked environment
templates and local validator remain available; public CI relies on the backend HTTP/security
tests. With an authorized collection copy, run `node tests/Test-PostmanCollection.cjs`, or
pass the private JSON file's path as its first argument.

The test executable constructs configuration without inheriting developer appsettings, environment credentials or user secrets. Provider and Dispatcher have separate persisted local key directories. Neither uses QA keys.

## Coverage and limits

Repository working agreements live in [AGENTS.md](../AGENTS.md). Pull requests to `master`
run the six regression executables and `tests/Test-LibraryReleaseAutomation.ps1` in
the `Regression and security boundaries` job without
private fixtures or deployment credentials. Configure that job and code scanning as required
checks in the repository ruleset to enforce merge blocking; adding the workflow does not
change repository rules. Private database/HTTP integration remains in the existing trusted
master workflow and can be run locally with the command below.

`ProviderBoundaryChecks` additionally starts an HTTP test host with synthetic identities and
the production account/CSRF registration. It checks anonymous/admin/non-admin access,
missing/invalid/identity-mismatched tokens, the global CSRF default, rejection of report GETs,
co-op ownership, and that rejected requests never reach the Dispatcher transport. An action
inventory check rejects new unreviewed public writes, missing admin policies and CSRF
opt-outs. Direct controller checks remain useful for error handling but are not security tests.

VIP administration also has HTTP policy/CSRF tests and real HTTPS session integration.
Anonymous, ordinary-user, malformed-identity, revoked and forged sessions cannot reach the
Junes transport. Valid administrators can create, list, resolve version conflicts and disable
sources. Upstream failures are bounded and writes are never automatically retried. See the
[VIP frontend handoff and service configuration](vip-admin-integration.md). Junes HTTP is
synthetic in these checks; no provider polling or QA migration is performed.

The PostgreSQL co-op check uses a one-connection pool and a deterministic allocation-race
trigger: creation must reuse its connection, reject another owner, and leave an incumbent
row untouched if its generated ID is claimed before insertion.

For `cs/user-controlled-bypass`, the co-op HTTP tests vary the body (empty, JSON null,
malformed JSON, missing fields, invalid fields, valid command) independently of identity.
Missing/malformed/nonpositive/overflowed account claims and unauthenticated principals
return 401 before action-level body validation; valid identities still receive 400 for
invalid commands. Rejected requests never reach the co-op service. The production HTTPS
host additionally tests anonymous, forged and revoked session cookies against body variants.

The CodeQL model linked from the finding classifies method names containing `auth` as
sensitive, including MVC's `Unauthorized()` response helper. In the earlier co-op action,
body-validation returns preceded that helper, although `[Authorize]` already protected the
HTTP action. Resolving the trusted identity before those branches makes the boundary
explicit without removing input validation or suppressing the rule. This diagnosis follows
the [query model](https://github.com/github/codeql/blob/ddc0325ff08acb437bfaf503904ab96360fb169a/csharp/ql/lib/semmle/code/csharp/security/SensitiveActions.qll);
runtime test results do not establish that a subsequent CodeQL scan is clean.

Bracket query regression cases preserve deliberate `ArgumentException` messages after a
single response (missing tournament/event/player and non-singles formats). The helper
retries explicit incomplete-response/JSON and transient transport failures; cancellation,
upstream non-transient HTTP errors and unexpected programming exceptions propagate without
retry/wrapping. Existing later-page and rate-limit cases still verify bounded downloads.
HTTPS integration checks distinguish actionable lookup 400s from transient 503s and verify
that invalid snapshot captures disable their PostgreSQL watch (projected as a null API
next-check time), while incomplete downloads remain scheduled. Initial snapshot failures retain the existing 503/watch-result
contract; their error and next-check fields distinguish terminal from retryable failures.

The harness starts the actual Provider and Dispatcher bootstraps. PostgreSQL, SQL functions/triggers, authentication, CSRF, feed creation/connection, tournament intake, outbox publishing, worker handlers, serialization and delivery persistence run normally.

Only external transports are replaced: start.gg supplies a synthetic future tournament, Discord captures acknowledgements/digests, and Service Bus uses an in-process SDK double. Unexpected external HTTP destinations are rejected. This does not test AMQP, broker locks, Azure permissions, live OAuth or real Discord transport; QA readiness probes the actual broker. The Docker option containers PostgreSQL; the .NET hosts run locally.

The fixture provides tournament `900001`, game event `900002` and game `1`. The Local Postman environment supplies these IDs. BracketRunner's HTTP checks also provide synthetic players `900502`/`900503` and successive pools `900010`/`900011`. The local upstream stub covers those cases and tournament intake; it is not a complete Start.gg emulator.

## Run verification and exit

```powershell
pwsh ./tests/Run-LocalTests.ps1
pwsh ./tests/Run-LocalTests.ps1 -DatabaseRuntime Docker -Configuration Release
```

This builds the solution, runs six regression harnesses with isolated database schemas, then runs the HTTP workflow. Checks cover anonymous rejection, missing CSRF, Secure cookies, login/session/logout, outbox/broker/worker delivery, readiness rejection for missing keys/stale workers/broker failure, the QA guard, and Dispatcher restart without duplicate sends. Dispatcher lifecycle checks also cover slow dependency resolution, startup cancellation, shutdown during startup, failure propagation and disposal of owned scopes. Owned database servers stop on normal completion or handled failure.

For an already running **disposable** local database, supply `-DatabaseSettings <private.json>` containing `ConnectionStrings:AlexandriaConnectionString`. Host must be loopback and database name must begin with `sengoku_local`. This adds synthetic seed records; use a dedicated test database. The runner does not stop a server it did not start. `-NoBuild` uses the previously built configuration.

The .NET 10 configuration checks use the JSON provider to cover missing, null, empty and malformed values. They verify bearer selection/rotation, CORS restrictions, secure cookie defaults, worker enablement and integration prerequisites without contacting external services. Email checks reject consecutive dots before database access; PostgreSQL/HTTP checks also verify rejection leaves no user/player/session side effects, valid dotted/plus-tag addresses still register, and legacy addresses retain login access.

BracketRunner checks cover incomplete downloads, correct current paths after a loss, full remaining round-robin matches, confirmed feeder results, unassigned seeds, and six-month player-card rankings with DQ exclusion. The real PostgreSQL tests exercise competing refresh claims, shared cooldowns, expired leases, stale writers, cache contention and pooled connection reuse. HTTP integration covers analyst generation, auth/CSRF, ambiguous player/event choices, public sharing and automatic advancement to a confirmed next pool. The private fixture bundle must include `migrations/003_bracket_runner_snapshots.sql`. See [the frontend handoff](registration-bracket-runner-integration.md) for API contracts.

## Private database fixtures

The launcher requires private migrations `005_CatalogIntegrity.sql`,
`006_PlayerIntakeOutbox.sql` and [`007_RequestScheduler.sql`](local-database-artifacts.md#scheduler-migration-007)
under `database/migrations` in addition to scoring migration 004.
The full local workflow exercises actual parent/address transactions, child identity
validation, online/hybrid attendance, malformed captures, rollback and concurrent venue
reuse in a disposable database. Legacy nullable fixture rows are seeded before the
migration's `NOT VALID` guards. New writes remain constrained. Snapshot serve mode applies
004 through 007 and, when present, [008 for the Junes bracket catalog](junes-bracket-catalog.md)
without seeding over the restored dataset. Disposable tests verify
shared scheduling, priority allocation and cooldowns across independent clients.
The disposable suite also checks
job rollback, targeted recovery, sender timeouts, competing leases, duplicate receipts,
acknowledgement loss, and hosted publication through a Dispatcher restart. Broker
transport is synthetic. See [the repair record](catalog-integrity-repair.md)
for artifact availability and separate PostgreSQL 16/18 acceptance; local tests do not
establish a QA rollout.

The [P1 intake checks](service-bus-ingestion-audit.md#december-12-p1-intake-safeguards)
use synthetic callback arguments for lost locks and ambiguous acknowledgements.
PostgreSQL checks overlap independent connections and verify the newer capture
wins, conflicting identities roll back, and team work remains blocked for review.
Use the full disposable harness to test the catalog-to-player receipt path.

Authoritative league scoring requires `database/migrations/004_league_scoring.sql` in the
private bundle. The AccountAuthentication harness includes a dedicated minimal-schema
PostgreSQL/HTTP scoring suite; LocalEnvironment loads the same migration after the baseline.
If the older full bundle is unavailable, the scoring suite can still run independently
against a disposable loopback `sengoku_local*` database:

```powershell
dotnet run --project tests/AccountAuthentication.Tests --configuration Release --no-build -- --league-scoring-only '<private-local-settings.json>'
```

That focused command verifies the scoring migration/service against synthetic source tables;
it does not by itself establish full-baseline or deployed-schema compatibility. See
[league scoring](league-scoring.md) for the contract, baseline backfill and rollout gates.
The complete assets are now available in the pinned artifact, and the standard full workflow
remains required for backend changes.

Definitions, SQL migrations and schema snapshots are excluded from public source. Public clones can build and run non-database tests. The normal private distribution is now a [versioned Azure database artifact](local-database-artifacts.md); `Run-LocalTests.ps1` downloads/hydrates missing assets automatically and preserves divergent local SQL. Application code still contains data-access queries/models. Ignoring files does not conceal those contracts or remove historical commits.

Legacy bootstrap/recovery remains available when an authorized developer already has a ZIP:

```powershell
pwsh ./scripts/Import-PrivateDatabaseFixtures.ps1 -ZipPath 'C:/private/private-database-fixtures.zip'
```

The legacy exporter can regenerate a ZIP and compressed CI value from ignored `database/`:

```powershell
pwsh ./scripts/Invoke-PrivateDatabaseTool.ps1 -Tool ExportFixtures
# Outputs: .local-e2e/private-fixtures/ (ignored).
```

Use `pwsh` (PowerShell 7.4+), including when launching from a Windows PowerShell 5.1 terminal.
The wrapper verifies and hydrates the private exporter from the pinned Azure artifact;
the exporter and snapshot publisher are Git-ignored. A new checkout needs an authorized
artifact Reader login for the first download. Cached pinned tools work offline and are
rechecked before use. Local executable edits are rejected; they must be reviewed and
packaged before updating the pin. The regular artifact workflow avoids regenerating ZIPs.

`Test-LocalDatabaseArtifact.ps1` and producer/lifecycle checks remain public and synthetic.
`Test-LocalDatabaseRelease.ps1` and `Test-PrivateDatabaseBootstrap.ps1` require the reviewed
private tools; trusted master CI hydrates them after Reader sign-in, then runs both suites.
They still use synthetic data and mocked cloud boundaries, not live QA. Neither suite is
silently skipped or supplied private code in a PR/fork job.

The export is a manifest of required fixtures, not a database data dump. `local-baseline.sql` is a schema-only QA snapshot; `local-seed.sql` contains synthetic data. `event-feed-calendar-current.sql` reconstructs the currently installed calendar contract for tests. It is **not** a production migration; do not apply it to QA as a recovery action.

The trusted `master` integration job uses the pinned artifact and the package Reader identity, then tests against a fresh PostgreSQL service. An unpinned bootstrap checkout retains the legacy `PRIVATE_DATABASE_FIXTURES_B64` import configured November 11, 2026. Normal dataset updates use artifact versions, not repeated ZIP/secret replacement. Do not publish bundles as Actions artifacts. Pull-request jobs run only public regression/synthetic scaffold checks; they receive no private definitions. Trusted `master` workflow/test code can access private assets and needs corresponding review.

Public/non-database verification:

```powershell
dotnet build SengokuProvider.API/SengokuProvider.API.sln -m:1
pwsh ./tests/Run-RegressionTests.ps1
```

## QA session checks without desktop control

For separately authorized deployed QA checks, use the [Postman-to-CLI session handoff](qa-session-handoff.md).
It keeps the user's normal Postman sign-in and gives a bounded PowerShell check an encrypted
local session. Its focused tests are `node tests/Test-QaSessionHandoff.cjs` and
`pwsh ./tests/Test-QaSession.ps1 -RequireWindows` on Windows; they use synthetic data and no QA access.
This is separate from local database/HTTP regression harnesses, which must never target QA.

## QA recovery verified November 11, 2026

The November 4 local Dispatcher protected the destination with a key absent from Azure. Azure recorded `Failed / SecretUnavailable`, and the completion function disabled the subscription. Reconnecting through Azure encrypted the destination with its persistent ring. A new delivery was confirmed `Sent` at 22:21:09 UTC (5:21:09 PM Eastern) on November 11. No schema changes or bulk replay were needed.

See [deployment checks](../.github/DEPLOYMENT.md) for key persistence and readiness. Recovery is live; new code/workflow checks take effect after deployment.

## Opt-in live Start.gg browser acceptance

The default harness remains synthetic. To exercise the real frontend → Provider →
Start.gg → stored snapshot → anonymous share flow, explicitly enable serve-only live
GraphQL while retaining the disposable database and captured delivery transports:

```powershell
pwsh ./tests/Run-LocalTests.ps1 -Serve -Configuration Release `
  -DatabaseRuntime Native -PostgresBin 'C:/Program Files/PostgreSQL/18/bin' `
  -LiveStartggSettings 'C:/private/startgg-live.json'
```

The private file needs only `GraphQLSettings:PlayerBearer` (or the existing `Bearer`
fallback). The harness copies only that token into memory. It does not inherit the
file's database, Azure, Discord, OAuth or telemetry configuration. Never commit it.
Only read-only POST queries to the official `https://api.start.gg/gql/alpha` endpoint
can leave this transport; redirects are disabled. Delivery/OAuth transports stay
synthetic. Local Provider `/_local/environment` identifies `live` versus `synthetic`
Start.gg and confirms isolated storage/captured deliveries. This route exists only
in the local test host.

From the companion frontend checkout, run its dedicated acceptance script:

```powershell
$env:SENGOKU_LIVE_STARTGG = '1'
$env:SENGOKU_LIVE_FAILURE_FILE = '<backend>/.local-e2e/<current-run>/startgg-unavailable'
npm run test:e2e:live-startgg
```

Use the current run directory reported by the backend harness. The fault file forces
only the live test transport to return 503; the test removes it in `finally`. It proves
that a failed refresh retains the complete saved history. Do not point it at any
deployment. The browser suite owns a separate HTTPS frontend on port 4201 and requires
the local proxy to Provider port 7028. It creates an ordinary local account through
the existing registration/CSRF flow; no real OAuth consent or profile ownership is
required. No cookies/tokens are recorded. Public minimal evidence and screenshots go
under the frontend's ignored `test-results/` directory.

The concrete case is event `1766465`, external player `2954919`, entrant `25470127`:
Lucky's 1st of 26 finish, eight matches (7–1) across two pools, six distinct opponents,
three Hyde matches, grand-final reset, and one separate bye. The suite checks both
URL forms and name syntax, public reload, cooldown, terminal polling, navigation,
last-good preservation, set links, and responsive rendering. Regression/contract
fixtures separately cover ambiguous names, incomplete downloads, unsupported formats,
missing scores/times, DQs, private profiles and legacy snapshots.

This is live upstream integration evidence in an isolated local application, not QA
deployment, real OAuth consent, Azure key continuity, or production delivery evidence.
