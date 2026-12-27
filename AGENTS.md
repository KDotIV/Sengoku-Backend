# Sengoku backend working agreements

Apply these standards to every change; the user does not need to repeat “best practices.”
Use the existing feature branch. Keep changes off `master` unless explicitly requested.
The user resumed the PR workflow for the Admin-history/catalog audit (merged PR #18);
do not carry the earlier direct-to-master preference across that change in scope.
Complete authorized work through verification. Ask early about product ambiguity or
compatibility decisions; continue independent work while waiting. Do not add repeated
approval gates for routine edits or tests. Report incomplete checks honestly.

When a roadblock needs the user's help (missing access, private inputs, an unavailable
environment, or a decision about how to proceed), ask a concrete question promptly.
Explain what is blocked and exactly what is needed from them; do not merely report the
limitation at the end or silently defer that work. Continue independent authorized work
while waiting. Distinguish requests for missing information/access from approval gates:
routine authorized edits and checks do not need repeated permission. Never request
passwords, tokens or keys in chat; use local sign-in or the existing secret-management path.

## Local cleanup

Preserve private database assets and tools, local settings, the private Core
Postman collection, verification inputs, audit evidence and rollback copies.
Never sweep `.local-e2e/`, `artifacts/` or all ignored files. Keep private
inputs and local cleanup helpers out of Git, packages and publish output.

Before deleting generated output, list the exact disposable paths and check
that no build, test host, session or snapshot job still uses them. Resolve
each path inside this checkout. Reject wildcards, links, protected files and
their parent directories. Use only the approved literal paths. Verify retained
inputs against their SHA-256 fingerprints before and after cleanup. Stop if a
required input is missing or changed.

Leave sibling checkouts untouched. For separately authorized Junes cleanup,
follow its `AGENTS.md` and run its private guard from the Junes root before
and after cleanup. Keep the lineup and trust bundle read-only in Junes.

## QA sessions without desktop control

- Use the tracked Postman-to-CLI handoff for QA API/session checks. Start
  `node scripts/Receive-QaSession.cjs`, then ask the user to sign in through their existing
  Sengoku QA Login request if needed, import the generated collection, and send its single
  session-handoff request. Do not take over their desktop or ask for a password/token export.
- Follow [the session handoff guide](docs/qa-session-handoff.md). The receiver is one-use,
  loopback-only and expires after 15 minutes. Each run generates a fresh collection under
  Git-ignored `.local-e2e/qa-session/`; an old import cannot establish a new handoff.
- Consume the Windows-user-encrypted session through `scripts/QaSession.psm1` and
  `Invoke-QaSessionCheck`. Verify the server-derived Admin identity, use fresh CSRF for
  authorized writes, keep TLS validation enabled, and never retry an ambiguous write.
  The helper deletes the local handoff and disposes its clients in `finally`; it does not
  log out or revoke the user's shared Postman session. Do not print client objects,
  credentials, cookies or CSRF tokens, or commit generated handoff files.
- A session handoff supplies authentication, not permission for new QA mutations. Keep
  each check within the user's authorized scope; `-AllowWrite` only prevents accidental
  writes. Azure CLI/DevOps credentials cannot substitute for an application Admin session.
  If the handoff is absent, expired, revoked or not Admin, ask for a fresh handoff and
  continue independent checks. Do not fall back to browser-profile or Postman database scraping.
- For changes to this tooling, run `node tests/Test-QaSessionHandoff.cjs` and
  `pwsh ./tests/Test-QaSession.ps1 -RequireWindows` on Windows with PowerShell 7.4+ and Node 22+.
  These tests use only synthetic credentials and local/fake transports; never point them at QA.

## Current context and cross-repository work

- Start with [docs/current-context.md](docs/current-context.md) for reviewed revisions,
  current contracts, open handoffs and evidence limits. Check the checkout revisions and
  newer handoffs before carrying a dated status into a new task. Keep that map current
  when implementing cross-repository changes; keep detailed contracts in their owning docs.
- Treat sibling Sengoku-FrontEnd and Sengoku-Junes checkouts as read-only references unless
  the user authorizes changes there. A handoff can describe proposed work without making
  it an implemented API or authorizing migrations, deployments or source activation.
- Use the .NET 10 SDK pinned in `global.json`. Provider owns the browser/session boundary;
  Dispatcher owns background execution. Preserve coordinated startup/shutdown and deploy
  both hosts from the same revision. Junes API/Worker deploy independently.
- The current BracketRunner is the saved-watch/snapshot workflow, distinct from legacy
  account-owned imports. Snapshot generation requires session/CSRF but not ownership of
  the selected Start.gg player. Public reads must remain storage-only. Preserve shared
  watch/card-cache leases, cooldowns, last-good captures and completed-set ordering.
  Only `playedSetsStatus: Complete` plus an actual array establishes captured history;
  null/missing history is unknown. Do not invent prefixes or matchup prerequisites.
- Junes owns VIP scheduling and broadcast eligibility. Provider supplies an Admin/session/
  CSRF proxy, not a browser gateway key. VIP PUT replaces a complete versioned document;
  preserve required false/zero-valued JSON members and reconcile ambiguous writes before
  retrying. Enabling a VIP is not approval of every live session.
- Social/stream/Matcherino storage is still a staged Junes transfer. Do not drop legacy
  columns, enable Junes ownership or change writers until compatibility readers, grants,
  cutover triggers and release verification are coordinated.
- Private library versions are immutable. Automatic publication requires both Backend
  deployment/readiness checks for the same commit; it does not upgrade consumer pins.
  Keep package Reader/Publisher identities separate from application Admin and database
  roles, and use selective service registration instead of broad host startup in consumers.
- League scoring is backend-owned best three per league/game/player. Preserve atomic
  publications, baseline null deltas, no-op revision/delta stability, explicit unassigned
  games and cleared unranked rows. Public standings GET is storage-only; Admin PUT and
  Dispatcher refresh share the publisher. See `docs/league-scoring.md`; private migration
  004 and deployment/backfill acceptance are separate from local synthetic database tests.
- Catalog integrity is being repaired one priority at a time. See
  `docs/catalog-integrity-repair.md` before intake, cleanup or online-discovery work.
  Parent Start.gg tournament IDs must never reserve child game-event rows. Only proven
  online-only captures may omit an address; offline, hybrid and unknown attendance need
  a non-placeholder venue/street field. Never fabricate addresses or zero coordinates.
  Preserve referenced history; repair incomplete addresses from Start.gg or retain them
  for review. The owner permits removing invalid feed-candidate work only with otherwise
  unreferenced strict placeholders. Recheck dependencies and retain rollback preimages.
  Keep polling disabled and intake concurrency unchanged until separately addressed.
- Online and location intake share pagination, validation and catalog persistence.
  Keep the real scheduler-to-worker tests for topic 105 and location topic 103.
  QA has a variant of migration 005. Reconcile its fingerprint and dependencies
  before any cleanup. Do not replay the original cutover or relax its guard.
- Keep intake scopes per delivery and share the Start.gg budget across the host.
  Until standings support multiple players per entrant, hold the entire affected
  bracket for review with `TeamEntrantUnsupported`. Never credit the first teammate
  or publish partial results. Preserve the last good standings and continue
  independent scheduled brackets. See [intake safeguards](docs/service-bus-ingestion-audit.md#december-12-p1-intake-safeguards).
- For Discord OnInsert, apply MaxEvents after eligibility and history filtering.
  Refresh a pending digest only on its first eligible attempt. Preserve retries,
  ambiguous reservations, whole tournaments and the per-subscription cooldown.

## Architecture and contracts

- Keep controllers responsible for HTTP input, authenticated identity, service calls and
  response mapping. Put workflow, ownership, database, scheduling and cache decisions in
  application services/stores. Never expose database/store objects through a controller.
- Reuse existing categories/files when practical; do not create unnecessary `.cs` files.
- Prefer `using` directives over fully qualified type names when the name is unambiguous.
  Qualify a type only when needed to resolve a naming conflict or another compiler requirement.
- Keep class-level constants/static fields and instance fields together at the top of the
  class, before constructors and methods. Follow the file's existing member ordering and
  formatting; do not insert shared query constants between unrelated methods. Preserve
  concurrent user edits and coordinate overlapping file changes before continuing.
- Before changing Start.gg queries/models, read the relevant types and arguments in
  https://smashgg-schema.netlify.app/reference/query.doc.html and verify the live schema
  when possible. Do not guess fields or infer completeness from one page. Handle pagination,
  nullability, unsupported formats and incomplete downloads explicitly.
- Treat response formats, verbs, authentication and error codes as client contracts.
  Update existing handoff docs when changing them. Local tests are not deployment evidence.

## Security boundaries

- Provider uses session cookies. Keep global `AutoValidateAntiforgeryToken` enabled in
  `AddAccountAuthentication`; retain explicit validation on sensitive write actions.
  Unsafe methods, including anonymous login/registration, require CSRF. CORS and SameSite
  are additional controls, not substitutes for CSRF validation.
- New write actions require explicit authorization. Anonymous exceptions need a documented
  purpose and an entry in `ProviderBoundaryChecks`' reviewed allowlist. Administrative
  intake and Discord controls require the server-derived `Admin` role, mapped from
  `sengoku_admin`. Never trust client-supplied roles or owner IDs.
- Check ownership in the application service before database/external side effects; pass
  authenticated identity from the controller. Authentication alone is insufficient.
- Keep authentication independent of request data. Enforce it through middleware/endpoint
  authorization, then resolve and validate the trusted principal before action-level body,
  query or form validation. Request flags, null checks, early returns and error branches
  must never decide whether a security check runs. Invalid identity fails closed; ordinary
  input validation remains necessary and must not be removed to silence an analyzer.
- GET/HEAD/OPTIONS must not send messages, start listeners, change account data or create
  reports/files. OAuth callbacks are a protocol exception with state validation.
- Dispatcher `/internal` routes require `X-Dispatcher-Key` through
  `DispatcherAccessMiddleware`; browser cookies do not authenticate them. Do not add
  browser CSRF requirements to service callers or disable key validation. Scanner exceptions
  need the exact finding, boundary rationale and negative tests; never suppress a whole
  security rule merely to make CI green.
- Do not log credentials, cookies, CSRF tokens, private fixtures or connection strings.
  Return safe errors; retain useful exceptions and operation IDs in server logs.

## Database, resources and concurrency

- Use parameterized SQL and existing pooled Npgsql facilities. Dispose connections,
  commands, readers, streams and HTTP responses on success, failure and cancellation.
  Keep transactions short; never hold a connection/transaction over upstream HTTP.
- Put long SQL workflows in PostgreSQL functions. Database definitions/fixtures remain
  private in the versioned database artifact/import process; never commit bundles or secrets.
  State which migration is required and whether it was actually applied.
- Local development uses the persistent Docker snapshot in `scripts/LocalDatabase.ps1`;
  automated integrations use fresh databases and the artifact's private SQL assets. Never
  seed deterministic fixtures over a snapshot or point local tools at QA/production. Follow
  `docs/local-database-artifacts.md` for the trusted producer and initial artifact setup.
  A hash proves artifact integrity, not sanitization; do not mark a QA dataset safe without
  reviewed private policies and actual restore/validation evidence.
- `Export-PrivateDatabaseFixtures.ps1` and `Publish-LocalDatabaseSnapshot.ps1` are private,
  Git-ignored tools distributed in the pinned Azure artifact. Never restore them to Git.
  Use `scripts/Sync-PrivateDatabaseTools.ps1` and the public `Invoke-PrivateDatabaseTool.ps1`
  wrapper; executable local overrides fail closed instead of being silently preserved.
  Review and publish changed private tool bytes before updating the manifest pin. Public PR
  checks must remain synthetic; private release/bootstrap checks run only in trusted CI.
- QA was PostgreSQL 16.15 at the December 6 rollout preflight; the local scaffold uses 18.
  Verify database changes against the deployed major version as well as the standard local
  harness. A logical QA dataset does not establish server-version parity or authorize an upgrade.
- Enforce uniqueness and ownership in the database where applicable. Check-then-write is
  not atomic. Never overwrite an unrelated row on an allocated-ID collision.
- Shared caches/background jobs must work across replicas: use database leases/unique
  constraints where appropriate, bound work/retries, reject stale writers, propagate
  cancellation and retain the last complete result after transient refresh failures.
- Define retryable failures explicitly at dependency boundaries. Preserve deliberate
  validation exceptions (type and message), authorization failures and cancellation; do not
  retry a successful response that rejects an invalid request or wrap its error as an outage.
  Retry transient transport/status failures and incomplete downloads only within bounded
  limits. Test attempt counts, original error classification, HTTP status/message, and
  terminal-versus-retryable job state; generic catch-and-retry must not mask programming bugs.
- Preserve Azure Data Protection key persistence and application identity. SDK/runtime or
  observability changes need deployment verification of key continuity, readiness and
  telemetry before claiming production compatibility.

## Verification and code review rules

- Reproduce correctness/security bugs with meaningful regression coverage. HTTP security
  tests must traverse middleware/filters; direct controller calls do not test authentication,
  authorization or CSRF. Assert denied requests have no side effects and valid requests work.
- Keep `tests/EventFeeds.Tests/ProviderBoundaryChecks.cs` enforcing global CSRF, authorized
  writes, admin routes and reviewed public exceptions. Test service ownership and Dispatcher
  key protection separately. Do not weaken checks to accommodate a failure.
- Run the six existing regression harnesses and isolated PostgreSQL/HTTP integrations for
  backend behavior changes. Use PowerShell 7.4+ and the SDK pinned in `global.json`:

  ```powershell
  ./tests/Run-LocalTests.ps1 -DatabaseRuntime Docker -Configuration Release
  ```

  See `docs/local-testing.md` for other runtimes. Without private fixtures, build the solution
  and run `./tests/Run-RegressionTests.ps1 -Configuration Release`; report database checks as
  skipped. Never aim local harnesses at QA/production.
- `Run-RegressionTests.ps1` also runs library release automation checks. For Postman or
  package changes, run the additional checks documented in `docs/local-testing.md` and
  `docs/library-packages.md`; they are separate from the six harnesses. Documentation-only
  edits require link/reference and diff checks, not claims that runtime suites were rerun.
- The Core Postman collection is privately supplied and Git-ignored. Validate edits against
  the local copy with `tests/Test-PostmanCollection.cjs`; do not restore it to Git or make
  public CI depend on it. Keep the environment templates and validator tracked.
- Review security boundaries, resource ownership, concurrency, client compatibility and
  negative tests. Flag security regressions even if happy-path tests pass. Report what
  changed, verification results, remaining limitations and deployment requirements.
- For security alerts, inspect the exact scanned commit, source-to-sink path and query/model
  before changing code or assigning exploitability. For `cs/user-controlled-bypass`, inspect
  the sensitive call: its name-based model can classify `Unauthorized()` response creation
  as authentication. Prove behavior through the HTTP pipeline; do not assume attributes
  alone settle the finding or that every alert proves a bypass. Test anonymous/revoked
  sessions with missing, malformed and valid payloads, malformed principals, cross-account
  requests, and the valid path; denied requests must cause no writes/external calls.
- Keep runtime-test results separate from static-analysis results. Review sibling paths
  and request a fresh CodeQL scan of the fix before claiming an alert is resolved. Never
  claim tests prove CodeQL is clean or weaken security/suppress rules just to pass a scan.
- Pull requests run `Regression and security boundaries` without private secrets. Repository
  rules must require that check and code scanning to block merges; workflow files alone do
  not configure branch protection.
