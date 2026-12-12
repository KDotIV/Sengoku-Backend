# QA sessions from Postman to the CLI

Use this workflow when an authorized QA check needs the BattleLedger Admin session and
CSRF boundary. The user signs in through Postman; the agent runs subsequent checks from
PowerShell without taking control of the desktop. Azure CLI still handles Azure operations,
but its identity does not authenticate Provider's browser routes.

The tooling requires Windows, PowerShell 7.4+, Node 22+ and the Postman desktop app on the
same machine. It is fixed to `https://sengoku-alexandria-qa.azurewebsites.net`. It does not
offer a production-origin override or collect an account password.

## Hand off the session

From the Backend checkout, start:

```powershell
node scripts/Receive-QaSession.cjs
```

The receiver prints the generated collection path and waits for up to 15 minutes. Ask
the user to do the following in Postman:

1. Use the existing Sengoku QA Login request if they are not already signed in.
2. Import the exact `QA-Session-Bridge-<run>.postman_collection.json` path printed by the
   receiver under this checkout's `.local-e2e/qa-session/` directory.
3. Send its single **Verify QA Admin and save local session** request.
4. Confirm **Session saved privately on this machine** passes.

The request first checks the fixed QA `/api/user/Session` response for a positive account
ID and `isAdmin: true`. It then hands that domain's session cookie to the one-use local
receiver. It does not change the private Core collection or save the token in environment,
collection or shared variables. The existing Core collection remains Git-ignored.

Before starting the CLI check, confirm the receiver reports `status: saved` and the encrypted
handoff file exists. A successful QA response or Admin identity test alone does not establish
that the local transfer completed. If the receiver is still waiting, confirm that the user
sent the freshly imported request and that both named Postman tests passed.

Each start creates a fresh random loopback port and nonce. Import the newly generated
collection for that run; a previously imported collection has an expired destination.
The receiver accepts one handoff and stops, removing its generated import and lock. It saves
only Windows-user-encrypted session material in `.local-e2e/qa-session/qa-admin-session.clixml`,
restricted to the current user.
It refuses to overwrite a pending handoff. No session token belongs in chat, command-line
arguments, console output, a committed file or a plaintext environment export.

## Run an authorized check

For a read-only Admin-session verification:

```powershell
pwsh ./scripts/Use-QaSession.ps1 -Action Verify
```

`Verify` consumes and clears the handoff. For an actual feature check, use the module
directly instead of running `Verify` first: it verifies the identity itself. Put the entire
sequence of related checks inside one lifetime:

```powershell
Import-Module ./scripts/QaSession.psm1
Invoke-QaSessionCheck -ScriptBlock {
    param($session)
    $registry = Invoke-QaSessionRequest -Session $session -Method GET -Path '/api/admin/vip-sources'
    if ($registry.Status -ne 200) { throw 'QA registry read failed.' }
    # Inspect the response in memory and emit only the evidence needed for this check.
    [pscustomobject]@{ RegistryReadPassed = $true }
}
```

The session argument is an opaque handle, not a cookie or client object. The module verifies
the Admin identity with QA before running the block. Requests stay on the fixed QA origin,
use normal TLS validation, disable redirects, and have bounded time and response size.
The helper requests `application/json` so Provider returns string results such as
the tournament intake count as JSON. Check the expected count and stored records.
An HTTP error can follow a successful catalog commit if downstream publication fails.
Unsafe methods require `-AllowWrite` and obtain fresh CSRF before a single send. This flag
is an accidental-write guard; it does not authorize a QA mutation. Use the concrete route,
complete body and fresh version approved for the task. On a conflict or uncertain response,
read and reconcile before deciding whether any later write is justified. Never replay a
PUT automatically. The helper does not implement a particular feature's rollout or
independent database/audit acceptance checks.

The local handoff must be no more than 15 minutes old when the check starts. On success or
failure, the helper disposes its clients and removes the encrypted local session file. It never logs in,
logs out, registers an account or revokes the shared Postman session. Another check after
cleanup needs a new handoff; the user can reuse their existing Postman login while valid.

To discard an unused local handoff without contacting QA:

```powershell
pwsh ./scripts/Use-QaSession.ps1 -Action Clear
```

If a receiver was killed and left `receiver.lock`, confirm that the former receiver process
has stopped before removing that lock from `.local-e2e/qa-session/`. Do not remove a live
receiver's lock or start another receiver over a pending encrypted handoff. Normal success,
cancellation and expiry clean up their own generated files. `Clear` removes only the local
session handoff; it does not stop a receiver or log out Postman.

If the session has expired or been revoked, or the account is not Admin, stop authenticated
work and ask the user to sign in and repeat the handoff. Continue independent deployment,
database or other authorized checks. Do not extract cookies from browser profiles or
Postman's application database, and do not request account passwords or raw tokens.

## Security and verification

The receiver binds only `127.0.0.1`, requires its fresh nonce and exact Host, rejects browser
Origin/CORS requests, bounds uploads and timeouts, and never logs request bodies. This
protects against accidental exposure and unrelated local/browser requests. It does not
protect a session from malicious code already running as the same Windows user.

The checked-in scripts contain no session data. Generated collections, encrypted handoffs
and synthetic test artifacts remain under `.local-e2e/qa-session/`, covered by Git ignore.
Run the focused checks on Windows:

```powershell
node tests/Test-QaSessionHandoff.cjs
pwsh ./tests/Test-QaSession.ps1 -RequireWindows
```

They exercise the local receiver, encryption, generated Postman scripts, mocked QA HTTP
contracts and cleanup with synthetic credentials. The secret-free **QA session handoff
(synthetic)** CI job runs them on Windows. They do not log in to QA or perform a QA write.
The earlier one-off handoff was used during the [VIP human-audit acceptance](vip-admin-integration.md#human-audit-export-follow-up);
that historical success is separate from verification of this reusable implementation.

## Live QA verification

The reusable handoff passed live acceptance on **December 6, 2026 (America/New_York)**
using tooling revision [`06afbb7`](https://github.com/KDotIV/Sengoku-Backend/commit/06afbb74e8c2ee6109e92f957cae7ee9ac59283b).
Both QA hosts had already passed deployment and readiness checks at that revision.
This records live Postman-to-CLI acceptance separately from the synthetic tests above.

- The tracked receiver accepted the fresh Postman handoff, reported `status: saved`, and
  exited successfully before CLI verification began.
- `pwsh -NoProfile -File ./scripts/Use-QaSession.ps1 -Action Verify` exited with code 0.
  Its fixed-origin `GET /api/user/Session` returned HTTP 200 and verified server-derived
  `userId: 491942` and `isAdmin: true`.
- Post-check filesystem checks confirmed removal of `qa-admin-session.clixml`,
  `receiver.lock`, and that run's generated Postman collection.

The check used no desktop control and sent no QA mutation requests. It did not log out or
revoke the shared Postman session. This acceptance covers live Admin identity verification
and local cleanup; live CSRF-protected writes and feature-specific audit/rollout checks
were outside its scope. No session credentials or generated handoff artifacts are retained
in this record.
