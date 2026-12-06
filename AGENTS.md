# Sengoku backend working agreements

Apply these standards to every change; the user does not need to repeat “best practices.”
Use the existing feature branch. Keep changes off `master` unless explicitly requested.
Complete authorized work through verification. Ask early about product ambiguity or
compatibility decisions; continue independent work while waiting. Do not add repeated
approval gates for routine edits or tests. Report incomplete checks honestly.

## Architecture and contracts

- Keep controllers responsible for HTTP input, authenticated identity, service calls and
  response mapping. Put workflow, ownership, database, scheduling and cache decisions in
  application services/stores. Never expose database/store objects through a controller.
- Reuse existing categories/files when practical; do not create unnecessary `.cs` files.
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
  private under the existing import/export process; never commit bundles or secrets.
  State which migration is required and whether it was actually applied.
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
  ./tests/Run-LocalTests.ps1 -DatabaseRuntime Native -PostgresBin 'C:/Program Files/PostgreSQL/18/bin' -Configuration Release
  ```

  See `docs/local-testing.md` for other runtimes. Without private fixtures, build the solution
  and run `./tests/Run-RegressionTests.ps1 -Configuration Release`; report database checks as
  skipped. Never aim local harnesses at QA/production.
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
