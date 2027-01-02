# Local database artifacts

The local environment uses PostgreSQL 18 in Docker and a versioned private Azure Universal
Package. The package contains a sanitized logical QA snapshot, the private SQL assets used
by regression tests, private producer/export tooling, and validation evidence. It contains no PostgreSQL data directory or
source database credentials. The public repository contains only tooling and a version/hash
pin in `dev/local-database.lock.json`.

The QA source was PostgreSQL 16.15 at the December 6, 2026 preflight. The local container is
PostgreSQL 18, so this is a logical data/schema snapshot, not an identical server environment.
Database changes also require compatibility checks against QA's actual major version.
The scoring migration and its HTTP/database checks passed on both 16.15 and 18; QA was not upgraded.

## Everyday use

Install Docker, PowerShell 7.4+ and the SDK in `global.json`. For the first download, install
Azure CLI and its `azure-devops` extension, then sign in locally with a Reader identity for
`BattleLedger / Sengoku / sengoku-private`. Do not send credentials through chat.

```powershell
az extension add --name azure-devops
az login --tenant 22d4bb2e-1538-4fc1-a991-586254084c2e
pwsh ./scripts/Start-LocalEnvironment.ps1
```

The launcher downloads the exact pinned `sengoku-local-database` version, validates its
manifest and every file, restores it once, and starts the local API hosts. Subsequent starts
reuse the volume and local changes. Once the package and PostgreSQL image are cached, no
Azure, QA or production access is needed for database startup. NuGet restore may still need
network access when dependencies are not cached. External application transports remain
synthetic unless live Start.gg is explicitly selected.

On Windows, the known Azure CLI ArtifactTool discovery denial triggers one retry with
Microsoft ArtifactTool 0.2.582 in the ignored tools cache. Installation checks the official
source, pinned archive hash, extracted files and Microsoft signature. Package permission
errors still fail; saved CLI credentials and environment settings are preserved.

```powershell
# Database only; output contains the private settings file path, never its password.
pwsh ./scripts/LocalDatabase.ps1 -Action Up
pwsh ./scripts/LocalDatabase.ps1 -Action Status
pwsh ./scripts/LocalDatabase.ps1 -Action Stop
# Discards this scaffold's database changes and restores the selected artifact.
pwsh ./scripts/LocalDatabase.ps1 -Action Reset
```

Ctrl+C stops the API hosts, leaving the database available for other local tools. Stop
preserves its volume. Reset removes only resources with this workspace's ownership labels.
Changing the package pin preserves existing databases. To keep an older volume, use
a [separate state directory for the current pin](#preserve-an-older-docker-volume).
Reset only when ready to discard local changes. The port binds only to `127.0.0.1`; the container uses
a dedicated Docker bridge. That bridge allows outbound networking; the source credentials
are absent and application delivery transports are captured locally. The producer's scratch
database uses an internal-only network without published ports. Settings, random credentials, cached artifacts and logs stay
under ignored `.local-e2e/`. Do not share that directory or commit imported `database/` SQL.

The pinned snapshot supplies `admin@local.test` and `member@local.test`, both with password
`LocalOnly-12345!`. These are synthetic local accounts. Source accounts are disabled and
their original identities, permissions and password hashes are removed.

An already validated package directory can be supplied with `-ArtifactPath` to either
launcher. This explicit local override bypasses the repository version/hash pin, but still
checks the complete manifest and evidence. Use it only for a trusted local package.

## Tests and schema development

```powershell
pwsh ./tests/Run-LocalTests.ps1 -DatabaseRuntime Docker -Configuration Release
```

The test launcher automatically obtains missing private SQL assets from the artifact, then
creates a fresh disposable database for deterministic regression and HTTP workflows. It
does not run those workflows over the persistent QA-shaped snapshot. Snapshot serve mode
checks its restore marker and settings, skips the fixed-ID fixture seed, and uses the
synthetic account supplied by the private sanitization policy. Starting the current backend
applies repeatable migrations 004 (scoring), 005 (catalog), 006 (player intake outbox)
and 007 (shared scheduler) to the verified local copy. It also applies
[008 (Junes bracket catalog)](junes-bracket-catalog.md) when present.
The read-only provenance preflight does not apply migrations.

Hydration adds missing SQL files and preserves different existing local files, reporting
them as overrides. This protects in-progress migrations. A newer
artifact does not overwrite those files: review the reported differences when upgrading.
Database-only `LocalDatabase.ps1 -Action Up` restores the artifact schema. The backend
launcher applies the migrations listed above, including
preserved local overrides, and reports their hashes. Other migrations require an explicit local
application and testing against fresh databases. Reset restores the artifact schema.
The next backend start reapplies those migrations. Deployment migrations remain separate.

### Player intake outbox release prerequisites

Version `1.0.0-qa.20261212.2` of the private Universal Package `sengoku-local-database`
added migration 006. Azure DevOps publication and a fresh download were verified
on December 12, 2026. The manifest SHA-256 was
`d77d5474c4c06a25a7101eb3c66e82cfe08b3478c09e1a6b7be0bdf5439d9544`.
All 23 files matched the reviewed package. A clean import installed 18 SQL assets,
including `database/migrations/006_PlayerIntakeOutbox.sql`, and both private tools.
The exporter and publisher now include 006 in their inventories. The launcher requires
006 before starting either host.

The package reuses the previously sanitized snapshot from `4002d57` and preserves
the original migration 005. Policy `qa-schema-20261212-player-outbox-v3` clears all
player jobs, receipts and trace metadata when that table exists. The independent
validator rejects any surviving rows. The reviewed fingerprints cover the packaged
schema and its tested upgrade. The [schema 7 policy review](#junes-schema-7-snapshot-policy)
also covers the QA variant of 005. See the [006 rollout and
reconciliation guide](service-bus-ingestion-audit.md#rollout-and-reconciliation).

### Upgrading an existing checkout

Compare the two installed private scripts and the two
`database/local` policies with the prior verified package before refreshing them.
Preserve any edits. Set aside verified old copies outside the asset directories,
then run `Sync-PrivateDatabaseTools.ps1` and `Sync-LocalDatabaseArtifact.ps1` from
`scripts`. A divergent executable blocks loading. SQL sync preserves local overrides.

## Producing a dataset

Database publication belongs in the existing post-deployment library release workflow,
after both QA deployments and readiness checks pass for the same source revision. The
trusted snapshot job uses a dedicated identity for capture. It takes a logical dump,
restores it into a private Docker scratch database, executes the private sanitizer, dumps
the sanitized result, restores that dump again, and runs the private validator. The local
consumer never reads App Service settings or connects to the source database.

### QA snapshot reader and Key Vault

The [release workflow](../.github/workflows/publish-libraries.yml) uses the package
Publisher to prepare the pinned private assets, signs in as `sengoku-gh-snapshot-qa`
only for a new capture, then restores the Publisher before upload. The reader uses
[GitHub OIDC](https://learn.microsoft.com/en-us/azure/developer/github/connect-from-azure-openid-connect)
with issuer `https://token.actions.githubusercontent.com`, audience
`api://AzureADTokenExchange` and subject
`repo:KDotIV/Sengoku-Backend:ref:refs/heads/master`. This trust covers the master
branch. Review every workflow that can request an ID token there. No client secret,
App Service settings, subscription role or package access is required for the reader.

The [exporter](../scripts/Export-QaDatabaseSnapshot.ps1) checks the fixed QA
Provider readiness endpoint over HTTPS and rejects redirects, unready responses and
revision mismatches. Provider checks the Dispatcher revision too. Each deployment
still runs its own Azure configuration and readiness checks. The exporter reads
only `sengoku-qa-snapshot-reader-password` in `bl-sengoku-backend-qa-kv`. It fixes the
PostgreSQL server, port, QA database and `sengoku_qa_snapshot_reader` login in code.
Keep Junes and production credentials out of this vault.

Use these steps when provisioning or reviewing a snapshot reader.

1. Review the private reader policy against both QA schemas. Stage a separate
   non-owner reader and verify the required table and sequence reads, denied
   writes, denied recovery functions and absence of elevated memberships. Keep
   it disabled until the protected credential and grants are ready.
2. Review vault administrators and inherited rights, including anyone able to
   retrieve the password. Check other databases on the server for inherited
   `PUBLIC` access before enabling a cluster-wide login. Give only the QA snapshot
   service principal **Key Vault Secrets User** on the [individual secret](https://learn.microsoft.com/en-us/azure/key-vault/general/rbac-guide#secret-scope-role-assignment).
   Use the vault resource ID followed by
   `/secrets/sengoku-qa-snapshot-reader-password` as the scope. Verify the assignment
   by principal object ID. Provision a unique reader password through the protected
   operator path and store only that password in the vault. Keep passwords out of
   arguments, logs and repo variables.
3. Enable the login and verify access under the actual reader and workflow
   identities. A missing, inaccessible or malformed value stops capture before
   Docker starts the dump. The existing verified TLS, read-only session,
   sanitization, second restore, validation and cleanup checks still apply.

On December 12, 2026 the QA reader passed staging, activation and a separate TLS
login with read-only defaults. The operator verified the secret-scoped assignment
and used the vault password in memory. The existing database-wide `PUBLIC CONNECT`
grant on `cade-archives` remains in place by owner decision. No other database was
used for capture. The [hosted snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49052229269/job/150885026530)
subsequently verified the workflow login, capture and publication on `8faaca1`.

These prerequisites are independent of the [host role cutover](service-bus-ingestion-audit.md#runtime-role-separation).
The [first snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49030930559/job/150815819798)
and [second snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49030930749/job/150817312896)
for `ee6bc27` stopped on the older policy before retrieving the database password.
The existing verified package remains usable.

### Junes schema 7 snapshot policy

On December 12, 2026 the private Azure DevOps feed `sengoku-private` received
`sengoku-local-database` version `1.0.0-qa.20261212.3` with policy
`qa-schema-20261212-junes7-v4`. The manifest SHA-256 was
`1ded06643f9c6e275d1bf3269c24f4379bd154e277f0167932bbe6f886abd718`.
All 23 files matched the reviewed package on a fresh download. A clean import
installed 18 SQL assets and both private tools. The capture preflight accepted
the downloaded policies and rejected the previous SQL under the new version.

This policy release reused the exact sanitized dump from the previous package.
A fresh isolated restore passed all five validation checks. The original source
revision and nested validation evidence remain attached. No new QA data was
captured and the older dataset still lacks the new Junes tables.

The sanitizer removes active and retired replay schedules, verification and
withdrawal hashes, tournament claims, stream identities and observation history.
The validator independently rejects any row in each of these six tables. Channel
definitions remain disabled and anonymized. Schema version markers and useful
catalog relationships survive. Neither live polling nor the QA schema is modified.

The PostgreSQL 16.15 reconstruction matched all 1,555 QA schema definitions,
including the deployed 005 differences and Junes migrations 006 and 007.
Only the reviewed logical restore fingerprint was added to the PostgreSQL 18
allowlist. Synthetic fixtures exercised capture by a restricted reader, sanitization,
a second restore and independent validation. Negative checks covered each of the
six tables, player receipts, an unexpected column and a newer Junes version.

After the owner granted `SELECT` on `junes.tournament_inventory`,
`junes.tournament_stream` and `junes.tournament_stream_check`, a fresh TLS
session as the QA snapshot reader verified read-only defaults and all expected
privileges on PostgreSQL 16.15. The metadata check covered 69 tables with
486 readable columns, 14 sequences and three views. No grants were missing.

The [capture preflight](../scripts/Export-QaDatabaseSnapshot.ps1) accepts only the
reviewed policy version and checks both prepared SQL files against the verified
manifest before accessing the reader secret. For a future policy change, review
the schema, exercise the sanitizer and validator on the producer and source
majors, and verify the private publication by fresh download before updating
the pin and accepted version together.

### Scheduler migration 007

On December 12, 2026 the private Azure DevOps feed `sengoku-private` received
`sengoku-local-database` version `1.0.0-qa.20261212.4`. Its manifest SHA-256 was
`088eea3011afadd289b7b478fee4a00a402c93fa19a8d4f02c3454889c26d143`.
All 24 files matched the reviewed package on a fresh download. A clean import
installed 19 SQL assets, including Backend migration `007_RequestScheduler.sql`,
and both updated private tools. The sanitized dump is byte-identical to the
previous one. Existing volumes retain their original pin and data. Follow
the [upgrade instructions](#upgrading-an-existing-checkout) to
preserve any local tool and policy edits.

This version introduced policy `qa-schema-20261212-scheduler-v5`. The capture script
checks both policy files and migration 007 against the pinned manifest before accessing QA.
Both the scheduler state and queued tickets are transient. The sanitizer
clears both tables and independent validation rejects residual rows. Isolated
PostgreSQL 16.15 and 18 tests covered the migration, rate and cooldown sharing,
sanitization, a second restore and rejection of schema drift. The local launcher
and integration suite require 007. Publication did not apply it to QA.

### Junes schema 9 and scheduler grants

The owner reported applying Backend 007 and the corrected scheduler grants on QA.
The first grant attempt stopped before issuing grants because it expected Junes schema 7. The
[Junes deployment record](https://github.com/KDotIV/Sengoku-Junes/blob/d689426/docs/worker-azure-deployment.md#vip-discovery-rollout)
confirms that QA advanced to schema 9. Do not replay the Backend migration.

1. With [shared scheduling](service-bus-ingestion-audit.md#enabling-the-shared-scheduler)
   disabled, verify the snapshot reader has `SELECT` on
   both scheduler tables. Restricted Provider and Dispatcher roles need only
   `EXECUTE` on the acquire, cancel and pause functions for scheduling.
2. Check the reader and application privileges independently. The local role
   rehearsal used synthetic grants. Verify inherited privileges and the legacy
   `online_event_catalog_intake(jsonb)` permissions before changing host logins.

### Junes 009 snapshot policy

Private Azure package `sengoku-local-database` version `1.0.0-qa.20261212.6` introduced policy
`qa-schema-20261212-junes9-v7` and manifest SHA-256
`f2d615729829b4ca2099b09c392a6f8fd89b702e12e960fef8c8c0c51c18db0c`.
On December 12, 2026 a fresh download matched all 24 reviewed files.
A clean import installed 19 SQL assets and both private tools. Only the
sanitizer, validator and validation evidence changed in the manifest inventory.
The previous dump passed independent restore validation. That policy release
reused the older dataset, which lacked the new Junes tables.

The earlier `1.0.0-qa.20261212.5` policy only recognized the LF rehearsal
of Junes 009. QA stores CRLF in seven Junes routines and three scheduler
routines. These bytes survive the PostgreSQL 18 restore. An isolated replay
of those ten changes matched the complete QA catalog hash from a read-only
metadata check. The reader scripts and v7 policy each recognize two exact
Junes 009 fingerprints for their respective PostgreSQL versions. They preserve
byte-level checks on all definitions and require Junes markers 001–009.
Earlier approved layouts retain their own marker checks. The
sanitizer clears daily and VIP recordings, first and last airtime, replay
ownership and VIP discovery results. It clears both VIP child tables in the
same statement as their parent. The independent validator rejects residual
rows in all five tables and either derived view. Catalog relationships and
schema markers survive. Local channels remain disabled.

Isolated tests reconstructed 1,740 definitions on PostgreSQL 16.15 and matched
2,119 definitions after a PostgreSQL 18 restore. A restricted reader exported
populated synthetic data. A second restore passed all five validation categories.
Negative tests covered individual contaminated tables, missing and future
markers, unexpected columns, stale policies and altered SQL.

On December 12, 2026 at 10:42 PM Eastern, a direct TLS session as
`sengoku_qa_snapshot_reader` passed the post-grant checks on QA PostgreSQL
16.15. The reader had all 76 table and 14 sequence reads, including the
five Junes tables and both scheduler tables. None of the five views were
readable. The schema, role defaults, ownership and privilege checks passed.
Both read-only transactions rolled back.

For future repairs, if the old fingerprint check failed, run
`ROLLBACK;` in the failed pgAdmin tab and reopen the corrected private
scripts from disk. Connect directly to `qa` as database owner, review the target and
grant only missing `SELECT` privileges on `junes.daily_recording`,
`junes.daily_replay_owner`, `junes.replay_airtime`, `junes.vip_discovery`
and `junes.vip_recording`. Run the owner check, then verify a fresh direct
`sengoku_qa_snapshot_reader` session. No view, routine or application grants
are needed. If the schema differs, review the difference before proceeding.

### Hosted snapshot from d9b9527

The original hosted package was
`sengoku-local-database` version `1.0.0-ci.1797134267.gd9b95271edfa4831035b13c842b162e01ad335cd`.
The [December 12 hosted release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49064761552/job/150925575027)
captured fresh QA data after both hosts passed readiness on that revision.
The 19 SQL assets and two private tools match the reviewed `.6` package.
The v7 sanitizer and validator ran before publication. An independent download
matched both hashes in GitHub's release evidence and passed all five validation
categories after an isolated PostgreSQL 18 restore.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `7a7d8230ea5b1bcca99000c7fe0520daede6ee235c1b85ee02ae493f510967d3` |
| Sanitized snapshot | `4d816a78f18917b29fc49d889c832e4537fd08eedbca6eb359022638f6a62292` |

Local Docker verification covered startup, a stop and restart with the same
restore marker, both hosts' readiness, synthetic Admin login and logout, and
historical league schedules. The sanitizer removes derived scoring publications
that can contain names. Expect pending standings until a local publication.
Do not run the deterministic fixture seed over this dataset.

### Junes 010 snapshot policy

On December 13, 2026, the dedicated snapshot reader confirmed Junes markers
001–010 on QA PostgreSQL 16.15. The 56 new definitions matched the two
weekly tables, their dependent objects, six routines and the enabled
withdrawal trigger. The weekly routines have CRLF line endings in QA.
The first preflight found two missing reads. After the owner granted
`SELECT` on `junes.weekly_schedule` and `junes.weekly_bracket`, a fresh
read-only TLS session as `sengoku_qa_snapshot_reader` passed the full
post-grant check at 17:50 UTC. It confirmed all 78 required table reads,
14 sequence reads and no view reads. The session rolled back. No grant
rerun is needed for this layout.

Policy `qa-schema-20261213-junes10-v8` clears the complete weekly program
document, including the private eighth day, and all bracket observations,
including stale matches. Its validator checks both base tables for residual
rows. Only the reviewed 010 layout accepts markers 001–010. Older layouts
retain their own checks. The withdrawal trigger and channel catalog survive
sanitization. Local channels remain disabled.

Local rehearsal matched all 1,796 source definitions, exported a populated
synthetic database under the restricted reader and verified 2,188 definitions
after PostgreSQL 18 restore. A second restore passed all five validation
categories. Negative checks rejected altered definitions, a disabled trigger,
missing or future markers, stale policy bytes and residual weekly rows.

The first v8 policy release used private Azure package
`sengoku-local-database` version `1.0.0-qa.20261213.1`, manifest
SHA-256 `a212e6947b3b5c764df1fee668b147bef81a75e18673bb53c0d9f36228d80980`.
A fresh download matched all 24 files, including 19 SQL assets and both
private tools. Only the sanitizer, validator and sanitization evidence
changed from the [original hosted package](#hosted-snapshot-from-d9b9527).
The unchanged Junes 009 dataset passed all five validation categories
after an isolated PostgreSQL 18 restore. The v8 guard rejects a v7 policy
before QA credential lookup.

### Hosted snapshot from 5dcef4c

The hosted Junes 010 capture first shipped in `sengoku-local-database`
version `1.0.0-ci.1797184798.g5dcef4c58da3da8ce462381d98a8974fd082bbf6`.
On December 13, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49143953695)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49143953745)
passed QA readiness at that revision. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49144716079/job/151179050540)
captured QA, sanitized it under v8 and verified the Azure DevOps download.
The 19 SQL assets and both private tools match the first v8 package.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `d8c16867619d3694856a50d540d718e056d8b5b6242fd9f744b25c482430d68c` |
| Sanitized snapshot | `7ebfe1a383861429f947e8af2db24a76a5b831ee3dd43f29daa2fffe30068815` |

All five validation categories passed on a fresh PostgreSQL 18 restore.
Run the release validator before the launcher adds `sengoku_local_control`.
That local metadata changes the schema fingerprint. After startup, use the
launcher's provenance check. A Docker restart preserved the restore marker,
Junes markers 001–010, both empty weekly tables and the enabled withdrawal trigger.
The default launcher with packaged SQL and a separate persistent copy both passed
host readiness, synthetic Admin login and logout, and reads of 14 historical
leagues and 315 schedule entries. Standings are pending until locally published.

### Junes bracket catalog rollout

The first private Azure DevOps package with Backend migration 008 was
`sengoku-local-database` version `1.0.0-qa.20261213.2`. On
December 13, 2026, all 25 files downloaded from the feed matched the reviewed
package byte for byte. A clean import verified 20 SQL assets and both private
tools. The sanitized dump is unchanged from [the hosted capture](#hosted-snapshot-from-5dcef4c).
It predates 008. The package supplies the migration separately.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `5ef9c77559f5c59372cb518ef7ee3a2e9fb25612f43cb5d98ad8a7ac778a1420` |
| `database/migrations/008_JunesBracketCatalog.sql` | `2748dd00683275b76051064107703cf6edeba680767fefaa444b5edde6c04ff8` |

Private policy `qa-schema-20261213-bracket-v9` covers Junes 010 both before
and after Backend 008. Capture checks the policy and migration bytes against
the pin before obtaining credentials. The one-time historical fixture exporter
stops at 007. Use the verified private package for 008.

Backend 008 and its [catalog grants passed QA verification](junes-bracket-catalog.md#qa-verification-on-december-13)
on Junes 010. The snapshot reader needs no execution permission on this function.
The hosted capture needs a matching pin and tooling on `master`. V8 rejects
the added function and v9 rejects Junes 011. See the [011 rollout](#junes-011-snapshot-policy)
for the new snapshot reader requirements.

### Junes 011 snapshot policy

At 19:26 UTC on December 13, 2026, a read-only TLS check against QA PostgreSQL
16.15 confirmed Backend 008 and Junes markers 001–011. The 65 added definitions
matched the reviewed migration. The dedicated snapshot reader
lacked three table reads. It already had all 14 sequence reads. The read-only
pgAdmin preflight passed against QA.

After the owner applied the grants, a fresh TLS login as
`sengoku_qa_snapshot_reader` passed `03-verify-reader-session.sql` at 19:36 UTC.
All three new tables passed zero-row queries. The reader had all 81 table
reads and 14 sequence reads, no reads on the five restricted views and no
execution rights on the Worker source review or Backend catalog functions.
The check rolled back. No grant rerun is needed for this QA layout.

For a matching environment that still needs setup, run the private scripts
in fresh pgAdmin Query Tool tabs on `qa`. Connect directly as the database
owner for the first three. Check the server first,
run each file in full and read the Messages tab. Stop on error and roll back
an aborted transaction before investigating.

1. Run `00-preflight-reader.sql` and check the missing count. Skip the grant
   if it is zero.
2. In `01-grant-reader.sql`, replace `REVIEW_REQUIRED` in the confirmation
   declaration with `grant_junes_011_snapshot_reader` after reviewing the
   target. Require a pass notice and a successful commit. This grants the
   existing `sengoku_qa_snapshot_reader` only missing `SELECT` rights on
   `junes.source_account`, `junes.source_organization` and
   `junes.tournament_exclusion`.
3. Run `02-verify-reader-as-owner.sql` to check the 81 required table reads,
   14 sequence reads, restricted views and privileged routines.
4. Verify `03-verify-reader-session.sql` with the dedicated vault-backed
   snapshot login. The read-only checks roll back intentionally. Do not
   grant Worker function execution or change the catalog login.

Private policy `qa-schema-20261213-junes11-v10` clears all three review
tables together in an isolated restore. Validation checks each base table
independently, including organizations invisible through the Worker function.
Both scripts check the reviewed definition fingerprint, exact migration markers
and six identity and region collations. The capture guard requires the verified
008 migration and policy files to match the same pinned manifest.

Local PostgreSQL 16.15 reproduced all 1,862 QA definitions. A restricted export
of synthetic reviews restored on PostgreSQL 18 with 2,267 definitions. A fresh
restore of the sanitized result passed all five validation checks. Negative
tests rejected residual rows in each table, schema drift, altered security,
disabled triggers, collation changes and unexpected version markers. The grant
rehearsal covered partial grants, repeated runs, rollback and denied privileges.

The first v10 release was the private Azure DevOps package
`sengoku-local-database` version `1.0.0-qa.20261213.3`.
The manifest SHA-256 is `8829ae77118ffbddec625dd4b4b53fcfb29206416d117d17e3cb57b056b9b7eb`.
All 25 files in a fresh download matched the reviewed package. A clean import
verified 20 SQL assets and both private tools. Compared with v9, only the
sanitizer, validator and validation evidence changed in the manifest inventory.
The [sanitized Junes 010 dump](#hosted-snapshot-from-5dcef4c) passed the new
validator on a fresh PostgreSQL 18 restore.

### Hosted snapshot from 24d1ba0

The original private Azure DevOps package for this dataset was
`sengoku-local-database` version
`1.0.0-ci.1797191489.g24d1ba0ffc65319f30f260e70900d13d4d88e950`.
On December 13, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49155858154)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49155858199)
reported ready on the same merge revision. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49156577417/job/151216826721)
captured QA read-only, sanitized the restore under v10, published the package
and verified the download. The [second deployment trigger](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49156580550/job/151219101103)
reused that version.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `0e1575c83d044b9d4509ca74bc7e9486ee6235867ecb6ae9f00c8199ece43ecf` |
| Sanitized snapshot | `8e269dc1a5b87c86339418e7e1868604da38e8f210d30799a8249c826277ed9d` |

All 25 files fetched through the pin matched the independent release download.
Only the dump and validation evidence changed from the first v10 package.
A fresh PostgreSQL 18 restore passed all five validation checks. Before and
after Docker restart, the persistent copy retained its restore marker, Junes
versions 001–011, three enabled protection triggers and zero rows in both
weekly tables and all three review tables. Backend 008 returned the stored
parent, child and game for a sampled bracket.

The default launcher in a clean copy verified all 20 packaged SQL assets.
A separate volume in the working checkout preserved a local migration 005
override. Both runs passed Provider and Dispatcher readiness, internal
authentication checks, synthetic Admin sign-in and logout, and historical
reads for 14 leagues and 315 schedule entries. No league was currently
available in the date-filtered response. Standings remain pending until
published locally. The checks used synthetic Start.gg responses and captured
outbound deliveries.

### Junes 012 and 013 snapshot policy

[PR #29](https://github.com/KDotIV/Sengoku-Backend/pull/29) deployed both QA
hosts at `faa694b`. Its [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49160095662/job/151228278647)
published another Junes 011 dataset under v10. An independent download and
PostgreSQL 18 restore passed all five checks. That release predates 012 and 013.
Private Azure DevOps package `sengoku-local-database` version
`1.0.0-qa.20261213.4` shipped the v11 policy and the revalidated
[011 dataset from `24d1ba0`](#hosted-snapshot-from-24d1ba0).

Junes 012 adds `poll_archives` to the existing source account table, a second
source review reader and a filter for archive discovery. Junes 013 changes
live eligibility and two broadcast routines. Neither migration adds a table,
view or sequence. The existing table-wide `SELECT` covers the archive
preference. The snapshot login needs **no new grants** on this layout.
The separate Junes archive polling grant belongs to the Worker.

On December 13, 2026, QA still showed 011 at 20:45 UTC. At 21:05 UTC
the snapshot reader confirmed 001–013, Backend 008 and all 1,865 expected
PostgreSQL 16.15 definitions. A fresh read-only TLS login at 21:06 UTC passed
the session script and zero-row queries, including `poll_archives`. All 81
table and 14 sequence reads were available. None of the five restricted
views were readable. The reader could execute none of the five new or
changed routines, the original source review function or the bracket
catalog function.

Private policy `qa-schema-20261213-junes13-v11` pairs each reviewed
PostgreSQL 18 restore fingerprint with its exact migration history. The
sanitizer clears every source account, including archive opt-outs, along
with organizations, exclusions, schedule data, broadcast configuration,
assignments and stream observations. The validator checks the base tables
directly. Filtering a Worker response cannot establish that a table is empty.
The hosted capture also checks the pinned policy and migration 008 bytes
before reading credentials.

The isolated rehearsal used PostgreSQL 16.15 and synthetic accounts with
both archive preferences. The reader exported 012 and 013 with its existing
011 grants. The release producer sanitized each dump and validated a fresh
PostgreSQL 18 restore. Both Worker review projections were empty. Negative
tests rejected residual rows, mismatched version markers, altered defaults,
routine changes and unsafe access, including a public execution grant on
the new live helper. Seven earlier schema layouts also passed.

On December 13 all 25 files in a fresh Azure DevOps download matched the
reviewed package. The manifest SHA-256 is
`5a7cf3299e0201764920c4a319e06aa58288e7a276dc743500cd08816c4a1f26`.
Only the sanitizer, validator and validation evidence changed in the file
inventory. The repository pin passed a clean import of all 20 SQL assets,
verification of both private tools and the pre-capture policy checks.
The existing sanitized dump passed a fresh PostgreSQL 18 restore under v11.
V10 rejects 012 and 013. The [next hosted capture](#hosted-snapshot-from-d73b3ac)
used v11 to publish a fresh Junes 013 dataset.

For a repeat check on 013 only, open the private `02-verify-reader-as-owner.sql`
in a fresh pgAdmin Query Tool tab connected directly as the QA database
owner. Check the server and `qa` database, run the entire file and read the
Messages tab. The expected result is a pass notice followed by an intentional
rollback. Run `03-verify-reader-session.sql` separately as the dedicated
vault-backed reader. Both checks refuse schema drift, missing reads, writes
and unexpected routine access. Investigate any failure before changing
permissions. Do not replay the 011 grant script against a newer schema.

### Hosted snapshot from d73b3ac

On December 13, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49165704187)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49165704189)
reported ready on `d73b3ac`. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49166418463/job/151248387292)
published `1.0.0-ci.1797197004.gd73b3ac42b67d706023562f9f9ecce786b6431cb`
before the 014 migration. The [other deployment trigger](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49166426090/job/151250510774)
reused it. An independent download and isolated PostgreSQL 18 restore
verified 001–013, all five validation categories, nine empty private tables,
Backend 008 and the three protection triggers.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `ee9d1cb0edc84e3d19adb7f85ceac116e4e91266059a9111afa25b95d709ada5` |
| Sanitized snapshot | `efa2ee885e0c2ad4657886e0d941cdaaf8bf4482f135347baeaf5d31365252bb` |

### Junes 014 snapshot policy

At 21:43 UTC on December 13, the dedicated QA snapshot reader confirmed
Junes 001–014 and Backend 008 on PostgreSQL 16.15. All 1,927 definitions
matched the isolated rehearsal. The reader had 81 of 83 table reads and
all 14 sequence reads. It could read none of the five restricted views or
execute any of the 16 new or replaced routines. The read-only pgAdmin
preflight passed against QA.

The two new tables are private. Policy `qa-schema-20261213-junes14-v12`
clears every live window, including unclaimed and expired intervals, and
removes the activation row. A row in `live_policy` enables the policy even
when inserted with defaults. The validator checks each base table separately.
Keep the live capture triggers, overlap constraint and channel catalog intact.

After the owner granted both reads, the dedicated login passed the read-only
TLS verification at 21:57:26 UTC on December 13. All 83 tables and 14
sequences were readable, including zero-row checks on both new tables.
The five restricted views remained inaccessible. The login had no execution
rights on the 16 changed routines, source review or bracket catalog functions.
QA needs no further grants or migration rerun for 014.

For another verification of the 014 layout, use the private reader scripts
in fresh pgAdmin Query Tool tabs. Start as the database owner on `qa`.
Confirm the server, execute each file in full and
check Messages. Stop on errors and roll back any aborted transaction.

1. Run `00-preflight-reader.sql`. Expect zero missing reads on the verified
   QA database. Skip the grant if the count is zero.
2. After reviewing the target, replace `REVIEW_REQUIRED` in the confirmation
   declaration in `01-grant-reader.sql` with `grant_junes_014_snapshot_reader`.
   It grants the existing `sengoku_qa_snapshot_reader` only missing `SELECT`
   rights on `junes.live_policy` and `junes.live_window`. Confirm the new read
   count and a successful commit.
3. Run `02-verify-reader-as-owner.sql` and require a pass notice for 83
   tables and 14 sequences. Steps 1 and 3 intentionally roll back.
4. Verify `03-verify-reader-session.sql` using the separate vault-backed
   reader login. Check direct reads with zero-row queries. Do not run the
   Junes migration or grant the snapshot login Worker execution privileges.

The isolated PostgreSQL 16.15 rehearsal checked the grant with two, one
and zero missing reads, including rollback after an injected error. A dump
under the restricted login restored on PostgreSQL 18. The v11 policy
rejected 014. The v12 producer removed both claimed and standby windows
and the activation row. A fresh restore passed all five validation checks
and retained 2,342 definitions, five protection triggers and the exclusion
constraint. Tests rejected overlapping windows, residual activation, hidden
owner data, schema drift and unsafe permissions. Nine older layouts passed.

Private Azure DevOps package `sengoku-local-database` version
`1.0.0-qa.20261213.5` introduced the v12 policy.
The manifest SHA-256 is
`ff2888d092b6a1e51d883c68b616b4a16656aa46d6d669385c2d068548494fbf`.
On December 13 a fresh download matched all 25 files. The pin passed a clean
import of 20 SQL assets, both private tools and the pre-capture policy checks.
Compared with the [hosted 013 dataset](#hosted-snapshot-from-d73b3ac), only
the sanitizer, validator and validation evidence changed in the manifest
inventory. The existing dump passed a fresh PostgreSQL 18 restore under v12.

### Hosted snapshot from 5647d74

On December 13, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49175033023)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49175033101)
reported ready on `5647d74`. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49175733933/job/151278162360)
published the Junes 014 package
`1.0.0-ci.1797202279.g5647d74a40f34c6757842a70dfafa569ee923c05`
before Junes applied 015. Only the dump and sanitization evidence changed
in the v12 manifest inventory. All 20 SQL files and both private tools match
the reviewed policy release.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `46f02fb3ce4a04778e43da6fccfaf905b92f45faa0f2bfcf664d9c39b280179d` |
| Sanitized snapshot | `603a5a4e9241f406fcbceddf0367a44263e3bfaa7c286418d1a6e53c8c1a0d85` |

An independent download and network-isolated PostgreSQL 18 restore passed
all five validation categories. The database retained Junes 001–014, both
exclusive live routines, five protection triggers, the overlap constraint
and Backend 008. All eleven checked private tables were empty, including
`junes.live_window` and `junes.live_policy`.

The default launcher in a clean copy used all 20 packaged SQL files. A
[separate Docker volume](#preserve-an-older-docker-volume) preserved the
checkout's migration 005 override. Before and after restart the same volume
retained its restore marker and returned the expected Granblue and both
SNK Sundays bracket mappings. Provider and Dispatcher passed readiness,
internal key rejection, synthetic Admin login and logout, and league API
checks. All 14 league standings were pending as expected because the
sanitizer clears publications. The schedule returned 315 rows.

**Watch Guide verification.** The [014 Worker](https://github.com/KDotIV/Sengoku-Junes/blob/85aeb82/src/Junes.Infrastructure/Registration.cs#L81-L97)
requires 014 and separate execution grants for `enable_exclusive_live()` and
`read_private_guide(integer)`. API readiness alone does not check this.
The sanitized 014 restore intentionally starts without activation or live
owners. Use an isolated Junes 014 fixture with synthetic activation and
windows for playback tests. Verify that an outage, failed roster read or
restart retains the same owner and bounds, with standby until fresh proof
returns or the window ends. Keep these cases separate from Backend catalog
checks and never import production or QA live assignments.

### Junes 015 snapshot policy

Junes reported applying 015 at 23:07 UTC on December 13, 2026. At 23:23
UTC a read-only TLS session as the dedicated QA snapshot login independently
confirmed PostgreSQL 16.15, Backend 008 and Junes 001–015. All 1,969
definitions matched the isolated PostgreSQL 16 rehearsal. The reader had
83 of 85 table reads and all 14 sequence reads. It could read none of the
five restricted views or execute any of the 21 checked live routines.

Only `junes.live_series` and `junes.broadcast_inventory` lacked table
`SELECT`. The first contains reviewed series and broadcaster rules.
The second can hold mixed-game segments, an empty array indicating a mixed
parent, or an exact endpoint and slug. All these forms are private.
Policy `qa-schema-20261213-junes15-v13` clears both tables in the isolated
restore, including the inventory rows that reference the parent inventory.
The validator checks each base table directly. Preserve the 014 protections
and keep both additional Worker functions inaccessible to the reader.

**QA verification.** At 23:44 UTC on December 13, after the owner applied
the grants, the dedicated reader passed a read-only TLS check for all
85 tables and 14 sequences. Both new tables resolved without fetching rows.
The five restricted views and all 21 checked routines remained inaccessible.
No further grants or migration reruns are needed for this layout.

**Reader procedure.** To recheck the 015 layout in pgAdmin, use the private
015 scripts. Confirm the QA server and connect to `qa` as its owner. Open
each file in a fresh Query Tool tab, run it in full and check Messages.
Stop on errors and roll back any aborted transaction.

1. Run `00-preflight-reader.sql`. Expect zero missing reads on the verified
   QA layout. Skip step 2 when the count is zero.
2. In `01-grant-reader.sql`, replace the confirmation value `REVIEW_REQUIRED`
   with `grant_junes_015_snapshot_reader`. Confirm a successful commit and
   a grant count matching the preflight. The script grants only missing
   table reads to `sengoku_qa_snapshot_reader`.
3. Run `02-verify-reader-as-owner.sql`. Require a pass for 85 tables and
   14 sequences. The rollbacks in steps 1 and 3 are intentional.
4. Verify `03-verify-reader-session.sql` through the separate vault-backed
   reader login. It checks effective permissions and resolves both new
   tables without returning data. Leave the 015 migration and Worker
   grant scripts alone.

The read-only preflight passed on QA before the grants. In isolated
PostgreSQL 16.15 the pgAdmin scripts handled two, either one or zero
missing reads and rolled back on an injected error. They rejected the
wrong login, unexpected privileges, schema drift and missing confirmation.
The restricted export used synthetic records only. PostgreSQL 18 restored
2,392 definitions. The existing v12 policy rejected 015. After v13
sanitization, a fresh restore passed all five checks and retained the
five protection triggers and live overlap constraint. The validator
rejected leftover series rules, empty markers, mixed segments and endpoint
records separately. Ten earlier layouts also passed.

**Published policy.** The v13 release used private Azure DevOps package
`sengoku-local-database` version
`1.0.0-qa.20261213.6`. Its manifest SHA-256 is
`fc4ea16e9f95dc21562337f0f102dba777a47a0edfbab51b1942d564ca1866b9`.
A fresh download matched all 25 reviewed files. The pin passed a clean
import of 20 SQL assets, both private tools and the pre-capture checks.

The v13 release retains the [014 dataset](#hosted-snapshot-from-5647d74)
from `5647d74`, restored and revalidated on PostgreSQL 18. Only the
sanitizer, validator and validation evidence changed in the manifest
inventory.

### Hosted snapshot from c6c5b6d

After [PR #32](https://github.com/KDotIV/Sengoku-Backend/pull/32), the
hosted capture published the Junes 015 dataset from `c6c5b6d` as
`1.0.0-ci.1797207906.gc6c5b6d842be7b1b5f471834d16464e7a94c750f`.
The independent restore confirmed the Backend 008 catalog function and
zero series, broadcast inventory, live window and activation rows.
The v14 release revalidated this same dump on PostgreSQL 18.

### Junes 016 snapshot policy

On December 18, 2026 at 21:32 UTC the dedicated QA snapshot login verified
PostgreSQL 16.15, Backend 008 and Junes 001–016 over a read-only TLS session.
The missed-start constraint was valid. Both new Worker permissions were
effective. The reader retained access to all 85 tables and 14 sequences,
with no access to the five restricted views or execution of the 25 checked
live routines. The existing table grant covers the five new columns on
`junes.live_window`.

**No SQL changes are required.** For an optional pgAdmin recheck, connect
directly to the QA database as its owner and run the private 016
`00-verify-reader-as-owner.sql` in full in a fresh Query Tool tab. Check
Messages for the pass notice with 85 tables and 14 sequences. The final
rollback is intentional. On failure, roll back and review the schema and
privileges before changing access. Do not rerun 015 grants. Backend already
ran `01-verify-reader-session.sql` as the dedicated reader.

Policy `qa-schema-20261218-junes16-v14` checks the reviewed restore schema,
exact migration sequence, missed-start collation and validated constraint.
It clears every live window and the activation state in the isolated copy.
Validation rejects a recorded miss, an open backup window or an assigned
alternate even if that state is absent from the public guide.

The local PostgreSQL 16.15 rehearsal matched all 1,979 QA definitions.
The synthetic restricted export restored 2,402 definitions on PostgreSQL 18.
The previous policy rejected 016. The v14 producer passed a fresh restore
and all five data checks.

**Published policy.** The initial v14 policy release used the
[015 dataset](#hosted-snapshot-from-c6c5b6d) in `sengoku-local-database`
version `1.0.0-qa.20261218.1` with manifest
SHA-256 `35e6e09b6bb8683ce58e27e2430b83d0a39696c7a013dcb098aad1e68a3c8ef4`.
At 21:45 UTC on December 18 a fresh download matched all 25 reviewed files.
A clean import verified 20 SQL assets and both private tools. The capture
check accepted the pinned policy and rejected a stale v13 preparation.

### Hosted snapshot from 848433f

On December 19, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50434900224)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50434900090)
passed QA readiness at `848433f`. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50435799082/job/155621667911)
published and verified the Junes 016 dataset. PR #35 selected
`1.0.0-ci.1797649191.g848433f1a1f1d55dfef110a31b9856e0cbbae172`.
Only the dump and its validation evidence changed from the initial v14
release. All 20 SQL files and both private tools match.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `e679e845b7bc62ca214d1985005be5dccac8e26e1ee860fd20327088e44bde55` |
| Sanitized snapshot | `d76a8e588eed2b1cfcd360c1a16d5dd407156172217b15ba26e8739ddeb9b513` |

An independent PostgreSQL 18 restore passed all five sanitization checks.
The database retained Junes 001–016, the five missed-start columns, four
new routines, validated constraint, live-window overlap protection and
five triggers. All 13 inspected private tables were empty. Playback tests
need synthetic live windows and alternate sources.

The persistent volume retained its restore marker and Backend 008 catalog
mappings for Granblue and both SNK Sundays brackets across a restart.
The default launcher in a clean checkout used all 20 packaged SQL files.
The existing checkout retained its local migration 005 override. In both
tests, Provider and Dispatcher passed readiness, Dispatcher rejected a
missing internal key, and the synthetic Admin signed in and out using CSRF
protection. All 14 leagues returned pending standings because sanitization
clears scoring publications. The schedule returned 324 rows.

### Junes 017 snapshot policy

The owner applied Junes 017 and its three Worker grants after the
[016 snapshot from PR #35](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50517072062/job/155875353525)
published at revision `20162c9`. On December 19, 2026 at 17:52–17:53 UTC
the dedicated snapshot login verified PostgreSQL 16.15, Backend 008 and
Junes 001–017 over read-only TLS. The new constraint was validated, roster
rotation was enabled and all three grants were effective for the Worker
runtime. The reader could read all 85 tables and 14 sequences. It had no
view access or execution rights on the 35 checked live routines.

**No reader grants are needed.** The existing table-level SELECT on
`junes.broadcast_config` covered `late_keys` and `prior_youtube_units`.
The dedicated session resolved both columns without fetching rows.
For an optional pgAdmin recheck, connect directly to `qa` as the database
owner. Run the private 017 `00-verify-reader-as-owner.sql` in a fresh
Query Tool tab. Expect a pass notice for 85 tables and 14 sequences and
an intentional rollback. On failure, roll back and review the reported
schema or privilege difference. Keep Worker execution rights separate.

The private `qa-schema-20261219-junes17-v15` policy checks the restored
schema, exact migration sequence, late-key collation and validated
nonnegative usage constraint. Sanitization clears the entire roster
configuration along with runtime sources, observations and assignments.
Validation rejects even a default configuration row with no late keys
or a prior usage count of zero.

In isolated Docker, PostgreSQL 16.15 matched all 1,992 QA definitions.
The restricted synthetic export restored 2,416 definitions on PostgreSQL 18,
including its separate NOT NULL constraint for `late_keys`. The old v14
policy rejected 017. The v15 tests verified a clean second restore,
rejected residual roster data and unexpected schema or access changes,
and passed all 12 earlier schema profiles in the rehearsal.

**Published policy.** PR #36 selected
`sengoku-local-database` version `1.0.0-qa.20261219.1` from the
private Azure DevOps feed. At 18:06 UTC on December 19, a fresh download
matched all 25 staged files. A clean import loaded 20 SQL assets and both
private tools. The package retains the sanitized **016** dataset from
`20162c9`. Only the sanitizer, validator and validation evidence changed
from that hosted package. The producer separately packaged and validated
the synthetic 017 export.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `55de87bea529c5d25ed490ed2d3d3f8b7e5b24a5ddebca9d193a1a2f059bf965` |
| Sanitized snapshot | `61ca87944dd578795ec56fcfc10e8200f25250bd8bec8dddbc47ff90d233f6a7` |

The pin accepted the v15 preparation and rejected stale v14 inputs.
A clean PostgreSQL 18 restore of the downloaded package passed all five
data checks. It retained Junes 001–016 with empty roster, source,
assignment and observation tables.

### Hosted snapshot from a81cac6

On December 19, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50523544289/job/155895569896)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50523544290/job/155895486546)
passed QA readiness at `a81cac6`. The [first release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50524270885/job/155897760435)
published and verified the sanitized Junes 017 dataset. The
[second release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50524276803/job/155900084236)
verified the same version and skipped QA capture.

The hosted 017 release produced
`1.0.0-ci.1797704819.ga81cac67ed8f2f14e854e01f8f5aed29adb6f382`.
Only the dump and validation evidence changed. The 20 SQL files and both
private tools match the initial v15 policy package.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `97f4a60009be02baa2e153bae64b32752754999b13302ced316d792f99a02765` |
| Sanitized snapshot | `ddc31093e4592383ea0b4c742288d32f5d30666b52ac952bfd4ba5afb0f13299` |

An isolated PostgreSQL 18 restore passed all five sanitization checks.
The persistent Docker volume retained its restore marker, Junes 001–017,
both late registration columns, the usage constraint and six enabled
triggers across a restart. All 14 inspected private tables were empty.
Backend 008 returned the expected Granblue and both SNK Sundays brackets.

The default launcher in a clean checkout used all 20 packaged SQL files.
The working checkout retained its local migration 005 override. Both
starts applied migrations 004–008 and passed Provider and Dispatcher
readiness. Dispatcher rejected a missing internal key. The synthetic
Admin signed in and out with CSRF protection. The API returned 324
schedule rows and 14 historical leagues. None were active on the test
date. All 14 standings responses were pending as expected because
sanitization clears scoring publications.

### Junes 018 and 019 snapshot policy

On December 19, 2026 the dedicated snapshot reader confirmed Junes
001–018 at 19:00:34 UTC and 001–019 at 19:01:36 UTC on QA PostgreSQL
16.15. Migration 018 added five polling routines and replaced three.
Migration 019 replaced three routines. Neither changed the stored
columns, tables or sequences. Both layouts have 1,997 definitions.
The private `qa-schema-20261219-junes19-v16` policy requires the exact
restored schema fingerprint and matching migration sequence for each
layout. Sanitization still clears the entire roster configuration,
including late admission keys and previous usage, and the private
runtime, scheduling and broadcast data.

**No reader grants are needed.** Both checks confirmed SELECT on all
85 tables and 14 sequences. The Worker runtime can execute
`polling_coverage_input` and `admit_scheduled_coverage`. The snapshot
reader cannot execute either entry point or the three new helpers.
After the Junes Worker rollout, a direct read-only TLS check at
19:16:05 UTC confirmed 019, resolved the private columns without
fetching data rows and found no readable views or execution rights
on the 40 checked live routines.

For an optional pgAdmin recheck, open a fresh Query Tool on `qa` as
the database owner. Run the complete private **019**
`00-verify-reader-as-owner.sql`. Expect a pass notice for 85 tables
and 14 sequences followed by an intentional rollback. If it fails,
review the reported difference before changing privileges. Do not
repeat either migration or apply an older grant script.

In isolated Docker, PostgreSQL 16.15 reproduced every QA definition
for each migration. Each restricted synthetic export restored 2,421
definitions in PostgreSQL 18. The v15 policy rejected both exports.
The v16 policy rejected swapped 018 and 019 markers, altered routine
permissions and residual private records. Both sanitized exports passed
validation after a fresh restore with their schema intact. All 13
earlier schema profiles passed the compatibility checks.

**Published policy.** PR #37 selected
`1.0.0-qa.20261219.2` of `sengoku-local-database` in the
private Azure DevOps feed. At 19:27 UTC on December 19 a fresh download
matched all 25 staged files. A clean import loaded 20 SQL files and both
private tools without overrides. Only the sanitizer, validator and
validation evidence changed among the 24 payloads.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `f748d73be8c029211f06bc6cc6ad966694003bbbecff4956446e20e11688555c` |
| Sanitized snapshot | `ddc31093e4592383ea0b4c742288d32f5d30666b52ac952bfd4ba5afb0f13299` |

The package retains the [hosted 017 dataset](#hosted-snapshot-from-a81cac6)
from `a81cac6` byte for byte. An isolated PostgreSQL 18 restore of the
download passed all five checks with Junes 001–017 and empty roster,
source, assignment and observation tables. The pin accepted the v16
preparation and rejected stale v15 inputs. The producer also built
and validated separate synthetic 018 and 019 packages.

### Hosted snapshot from 91cb196

On December 19, 2026, [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50532949869/job/155924885752)
and [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50532949856/job/155925060865)
passed QA readiness on the same merge revision. The [first release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50533595880/job/155925573537)
skipped capture while Provider was deploying. The [second release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50533687870/job/155927081034)
captured, sanitized, published and verified the Junes 019 snapshot.

The original hosted 019 package was
`1.0.0-ci.1797710357.g91cb196ba009cd7c91d8bc41fd515da766ce3022`.
Only the snapshot and its validation evidence changed from the initial
v16 package. All 20 SQL files and both private tools matched.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `e6a74a5440387705fe9a9eb40be141c4565dd8e495551e549a6aa0953ebff45e` |
| Sanitized snapshot | `168af512f7f2ebf3fa984ae67b77caf448a0b431718c4e61d9f4d31a79608bb0` |

An independent download and isolated PostgreSQL 18 restore passed all
five sanitization checks. The dedicated Docker volume retained the same
restore marker across a restart. Both checks found Junes 001–019, the
nine polling routines, six enabled triggers, the overlap constraint and
14 empty private tables. Backend 008 returned the expected Granblue
bracket and both SNK Sundays brackets.

The default launcher in a clean checkout used all 20 packaged SQL files.
The working copy kept its existing migration 005 override. Both starts
applied Backend migrations 004–008 and passed Provider and Dispatcher
readiness. Dispatcher rejected requests without the internal key.
The synthetic Admin signed in and out with CSRF protection. Both runs
returned 14 historical leagues and 324 schedule rows. None of the
leagues were active on the test date. All 14 standings responses were
pending because sanitization clears scoring publications.

### Junes 020 snapshot policy

On December 19, 2026 at 21:28:19 UTC the dedicated snapshot reader
confirmed Junes 001–020 on QA PostgreSQL 16.15. Compared with 019,
the schema changed only in `registered_live_until`,
`complete_broadcast_source` and `live_candidates`. Both versions have
1,997 definitions. The private `qa-schema-20261219-junes20-v17` policy
checks the exact restored definitions against the complete migration
sequence. It also checks the type and collation of
`junes.stream_assignment.program_key`. Sanitization clears all stream
assignments and observations, including Twitch category evidence.

**No reader grants are needed.** The snapshot login retained SELECT
on all 85 tables and 14 sequences, including the existing program key
column. Neither the reader nor PUBLIC can execute any of the three
changed routines. Of those three, the Worker and its runtime login
can execute only `complete_broadcast_source`. The final read-only TLS
session at 21:38:09 UTC confirmed all 41 restricted routines and 18
role checks across the three changed signatures.

For an optional pgAdmin recheck, connect directly to `qa` as the database
owner. In a fresh Query Tool tab run the complete private 020
`00-verify-reader-as-owner.sql` script. Expect a pass notice for 85 tables
and 14 sequences followed by an intentional rollback. If the check fails,
review the exact mismatch before changing access. Do not rerun the
migration or apply older grant scripts.

**Local verification.** The isolated PostgreSQL 16 rehearsal matched all
1,997 QA definitions. After export with a restricted reader, the PostgreSQL
18 restore matched all 2,421 expected definitions. The synthetic category
assignment and observation were removed. Validation rejected reintroduced
category evidence, mismatched 019 and 020 markers and an unreviewed 021
marker. The v16 policy rejected 020 as expected. The v17 checks also
passed on 018, 019 and thirteen earlier schema profiles.

**Published policy.** The initial v17 package was
`sengoku-local-database` version `1.0.0-qa.20261219.3` from the
private Azure DevOps feed. At 21:44 UTC on December 19 a fresh download
matched all 25 staged files. A clean import loaded 20 SQL files and both
private tools without overrides. Only the sanitizer, validator and
validation evidence changed among the 24 payloads.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `cd0e3234eaacdb6bb8d546985962bbce16f398f1c13054b8dce86d90c20cbe8d` |
| Sanitized snapshot | `168af512f7f2ebf3fa984ae67b77caf448a0b431718c4e61d9f4d31a79608bb0` |

The package retains the [hosted 019 dataset](#hosted-snapshot-from-91cb196)
byte for byte. An isolated PostgreSQL 18 restore of the download passed all
five checks with Junes 001–019 and empty roster, source, assignment and
observation tables. The capture checks accepted v17 and rejected stale
v16 inputs. The producer separately built and validated a synthetic 020
package.

### Hosted snapshot from 138ffc2

On December 19, 2026, [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50545226563/job/155963342141)
and [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50545226541/job/155963332886)
passed QA readiness on the PR #38 merge revision. The [first release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50545949682/job/155965645495)
captured, sanitized and published the 020 snapshot and verified the Azure
DevOps download. The [second release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50545951659/job/155967831634)
verified the existing package and skipped the QA read and upload.

The original hosted 020 package was
`1.0.0-ci.1797717695.g138ffc2440025031889ffcfacb9032bee0c02151`.
Only the dump and its validation evidence changed from the initial v17
package. All 20 SQL files and both private tools matched.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `4abec73bfd58a728028fa3330ef76199948679f7a75f79c437c527f30211446f` |
| Sanitized snapshot | `ff137b02f7b774f5871f1a35bd8e7620b0b0e3ac920dee517a89d565a73e87dc` |

An independent PostgreSQL 18 restore passed all five sanitization
checks and matched all 2,421 reviewed definitions. Before and after a
restart, the dedicated Docker volume had the same restore marker,
Junes 001–020, the three Twitch category routines, nine polling routines,
six enabled triggers, the overlap constraint and 14 empty private tables.
Backend 008 returned the expected Granblue and both SNK Sundays brackets.

The default launcher loaded all 20 packaged SQL files in a clean copy.
The working checkout retained all three local SQL overrides, including
migration 005. Both starts applied Backend migrations 004–008 and passed
Provider and Dispatcher readiness. Dispatcher rejected a request without
its internal key. The synthetic Admin login and logout passed with CSRF.

Both runs returned 14 historical leagues and 324 schedule rows. None of
the leagues were active on the test date. All 14 standings responses
were pending because sanitization clears scoring publications.

### Junes 023 snapshot policy

At 00:14:13 UTC on December 20, 2026 the dedicated reader confirmed the
complete 001–023 history on QA PostgreSQL 16.15. All 22 reviewed routine
bodies, execution permissions, the polling trigger and the new evidence
columns matched the Junes release. The check read metadata only. The
owner's separate installation check reported empty controls.

**Reader grants verified.** Initially the reader could select 85 of 88 tables and
all 14 sequences. The only missing reads were on `junes.operator_control`,
`junes.operator_audit` and `junes.operator_adjustment`. Existing grants
cover the 022 columns. Keep all six views, including `junes.operator_edits`,
inaccessible to the reader. At 00:29:21 UTC the dedicated login verified
all 88 tables and 14 sequences, zero readable views and no access to
elevated Junes routines. It resolved the new fields with zero-row reads.

The owner has already applied the grants. For recovery only, use the
private 023 operator kit in pgAdmin, connected directly as the
database owner to QA. Run each file in a fresh Query Tool tab. Stop on
any error. No migration or application grant needs to be repeated.

1. Run `00-preflight-reader.sql` and check the number of missing reads.
2. If any are missing, run `01-grant-reader.sql` and confirm the success
   notice and transaction commit. If uncertain, check the preflight again.
3. Run `02-verify-reader-as-owner.sql` and confirm 88 tables and 14 sequences.
   The read-only checks deliberately roll back.
4. Backend runs `03-verify-reader-session.sql` through the dedicated login.
   It checks effective privileges and resolves the new columns with zero rows.

The original Junes installation test expects owner-only table access.
Once the owner grants the three reads, the installation test's
`private_tables` result changes by design.
Use the scoped Backend verification to check the three allowed reads
and reject any broader access. Keep the derived view private.

**Private policy v18.** The sanitizer clears controls,
heartbeat, audit records, reasons, receipts and dependent adjustments.
It clears the live windows and source rows that carry category checks,
probe counts and previous poll generations. Validation checks the three
tables even when the derived edits view is empty. The exact 023 schema
and migration sequence are required for this profile. Partial 021 and
022 installations are unsupported.

In isolation PostgreSQL 16 matched all 2,115 QA definitions. A restricted
export restored to PostgreSQL 18 with 2,560 definitions. The synthetic
operator records were present before sanitization and absent after a
second restore. The validator refused residual controls, an audit row
hidden from the view, adjustment rows, changed definitions and missing
or future version markers. The 020 policy rejected the new schema.
The v18 tests also passed on synthetic 018, 019, 020 and thirteen earlier
schema profiles. The grant rehearsal verified rollback after a simulated
failure, recovery from partial grants and a repeat with zero new grants.

**Policy package.** PR #42 used `sengoku-local-database` version
`1.0.0-qa.20261220.1` from the private Azure DevOps feed to introduce
`qa-schema-20261220-junes23-v18`.
At 00:34 UTC a fresh download matched all 25 files. A clean import loaded
20 SQL assets and both private tools. Only the sanitizer, validator and
validation evidence changed among the 24 payload files.

| Item | SHA-256 |
| --- | --- |
| Manifest | `273b1671a2e3131a3ffb7a3df8e12dde11b762e1da8e0f33ee51b457a3dbfdec` |
| Retained 020 dump | `ff137b02f7b774f5871f1a35bd8e7620b0b0e3ac920dee517a89d565a73e87dc` |

The policy package retained the [sanitized 020 dataset](#hosted-snapshot-from-138ffc2).
At 00:35 UTC a fresh PostgreSQL 18 restore passed all five checks with
001–020 present and no roster, source, assignment or observation rows.
The repository accepted the v18 preparation and rejected stale v17 inputs.
The producer separately sanitized and validated a synthetic 023 database.

### Hosted snapshot from eff98a6

On December 20, 2026, [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50570123593/job/156041348816)
and [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50570123579/job/156041306351)
passed QA readiness at `eff98a6`. The [release job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50570805050/job/156043548373)
captured and sanitized Junes 023, published it to Azure DevOps and verified
the download at 02:39 UTC. The first 023 release was
`1.0.0-ci.1797733434.geff98a6a8eabe51296ad1abb1ffb125d3c03edc9`.

An independent download matched the release receipt. Only the dump and
sanitization evidence changed from the v18 policy package. All 20 SQL
files and both private tools matched.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `060a16c1d19f8db5299943848354103d8154240fa857db01af66155531399402` |
| Sanitized snapshot | `fc1ea77003ca560ed76e9b754f05224666409dfce9a21f49fdc50f87eb1ef044` |

A network-isolated PostgreSQL 18 restore passed all five sanitization
checks and matched all 2,560 reviewed definitions. A separate Docker volume
retained its restore marker across a restart. Checks before and after restart
confirmed migrations 001–023, seven enabled triggers, the expected security
modes and search paths of 22 routines, disabled channels, 17 empty private
tables and an empty operator edits view. Backend 008 resolved the expected
Granblue and both SNK Sundays brackets.

The default launcher in a clean copy used all 20 packaged SQL files.
The working checkout preserved its three local SQL overrides, including
migration 005. Both starts applied Backend migrations 004–008 and passed
Provider and Dispatcher readiness, internal key rejection and synthetic
Admin login and logout with CSRF. Operator status returned HTTP 503 with
the explicit disabled message.

Both runs returned 14 historical leagues and 324 schedule rows. No league
was active on the test date. All 14 standings responses correctly reported
`pending` because sanitization clears scoring publications.

Do not retry older workflows against 023. Hosted controls were off during this capture.

### Hosted snapshot from 0393072

On December 20, 2026, [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50576676802/job/156061859191)
and [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50576676787/job/156061871163)
passed QA readiness at the PR #43 merge commit. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50577313213/job/156063786925)
captured fresh Junes 023 data, sanitized it with policy v18 and verified
the Azure DevOps download at 03:54 UTC. PR #44 pinned
`1.0.0-ci.1797737932.g0393072a29eca2bd1d3f15091b6f1aab046c68ea`.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `dc8b04a565e717e046e88e49420c152e8e447ce561ddc0c49ce784d09631d771` |
| Sanitized snapshot | `e6b65303ccde3811b063fe9b514fbb911ecd0d210ad1456da5ad6e22089833d9` |

The independent download matched the release receipt. Only the dump and
sanitization evidence changed from `eff98a6`. An isolated PostgreSQL 18
restore passed all five checks and matched all 2,560 reviewed definitions.
The dedicated volume retained its restore marker across a restart.
Both checks confirmed Junes 001–023, 17 empty private tables, an empty
operator edits view, disabled channels and the three expected bracket mappings.

The working checkout preserved three local SQL overrides. A clean copy
started with all 20 packaged SQL files. In both runs, Provider and Dispatcher
passed readiness, the synthetic Admin signed in and out with CSRF, and
operator status returned HTTP 503 with the disabled message. The league
API returned 14 historical leagues and 324 schedule rows. All 14 standings
responses reported `pending` as expected after sanitization.

### Hosted snapshot from 32c7ce4

On December 20, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50584846093/job/156086996902)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50584845665/job/156087006826)
passed QA readiness at the PR #45 merge commit. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50585456851/job/156088884247)
published a fresh Junes 023 dataset to Azure DevOps and verified its download
at 05:28 UTC. The [second trigger](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50585463488/job/156090637114)
verified the existing package and skipped capture and publication.
The PR #45 package was
`1.0.0-ci.1797743646.g32c7ce441959f6a4942b404818b150df54604b73`.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `9c8dbb5883d163bf9fa6d08444b34a98870280d8741408e4b800949fc3a386c0` |
| Sanitized snapshot | `6cc54ecc5bea37561e7ab4d38b5e03f23223e5ff8c17050ff4a18663eab19662` |

All 25 downloaded files matched the release evidence. Compared with the
previous pin, only the dump and its sanitization evidence changed among the
payload files. A network-isolated PostgreSQL 18 restore passed all five
v18 checks and matched 2,560 reviewed definitions. All 17 private tables
and the operator edits view were empty.

The dedicated volume retained its restore marker across a restart. Both
checks confirmed Junes 001–023, seven enabled triggers, the security modes
and search paths of 22 routines, disabled channels and the expected Granblue
and SNK Sundays bracket mappings.

The working checkout preserved three local SQL overrides. A clean copy
used the default launcher with all 20 packaged SQL files. Both starts
applied Backend migrations 004–008 and passed Provider and Dispatcher
readiness, internal key rejection and synthetic Admin login and logout
with CSRF. Both returned 14 historical leagues and 324 schedule rows.
All 14 standings responses reported `pending` because sanitization clears
scoring publications.

The capture preceded [hosted Admin activation](tv-fgc-operator-controls.md#service-boundary-and-release-gates).
The local snapshot used synthetic external services and returned the expected
disabled response for operator status.

### Hosted snapshot from 53f0676

[PR #47](https://github.com/KDotIV/Sengoku-Backend/pull/47) pinned the Junes 023
snapshot from [PR #46](https://github.com/KDotIV/Sengoku-Backend/pull/46),
`1.0.0-ci.1797775685.g53f0676eea46bf2496f3e24ae57439196ca72484`.
On December 20, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50635352068)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50635352031)
passed readiness on the same revision. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50636131431/job/156247138083)
published and verified the package in Azure DevOps at 14:22 UTC.
The [second trigger](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50636152387/job/156249638995)
verified the same version without another capture.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `c15b09ec1526991ad9d058c8f4255f5efb332deb3bfc20e0950564b8783fa0ca` |
| Sanitized snapshot | `77af99aabd076dd70065550ba2bba599e0e7c90c497d9d4de24d673765b75e54` |

All 25 files matched the release evidence. Only the dump and sanitization
report changed from PR #45 among the 24 payload files. The network-isolated
PostgreSQL 18 restore passed the five [v18 checks](#junes-023-snapshot-policy)
and matched all 2,560 reviewed definitions. The persistent volume retained
its restore marker across a restart. Both checks confirmed 17 empty private
tables, an empty operator edits view, disabled channels, seven triggers,
22 routine signatures and security settings, and the expected Granblue and
SNK Sundays bracket mappings.

The working checkout retained three local SQL overrides. A clean copy started
with all 20 packaged SQL files. Both applied migrations 004–008 and passed
Provider and Dispatcher readiness, internal key rejection and synthetic Admin
login and logout with CSRF. Both returned 14 historical leagues and 324 schedule
rows. All 14 standings responses were `pending` because sanitization clears
scoring publications.

This capture followed Admin activation and preceded [AUD-04 activation](tv-fgc-operator-controls.md#december-20-qa-verification).
Both features remain enabled in QA. Both local starts used synthetic services
and returned the expected disabled HTTP 503 for operator status and the
live network read. The local launcher requires no hosted configuration change.

### Hosted snapshot from 49fe25f

[PR #48](https://github.com/KDotIV/Sengoku-Backend/pull/48) pinned the Junes 023
snapshot from [PR #47](https://github.com/KDotIV/Sengoku-Backend/pull/47),
`1.0.0-ci.1797779451.g49fe25f476ec04c2384fed2e0a77165bad011fdb`.
On December 20, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50642028691)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50642028863)
passed QA readiness at `49fe25f`. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50642862088/job/156268514485)
published the new dataset to Azure DevOps and verified its download at
15:25 UTC. The [second trigger](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50642864934/job/156270793552)
verified the same package without repeating capture or upload.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `87d22261be8764a21a6d9cd503007a1816cf8fd8d850a2d2d67750f7d21821fc` |
| Sanitized snapshot | `d3450c9da9eebe4a6f4bc39d4bc4bb5a819febfd4470ed246bc3e559d4fbec06` |

All 25 files passed verification. The dump and sanitization report changed
from PR #46. The 22 SQL and tooling files stayed identical. A network-isolated
PostgreSQL 18 restore passed all five [v18 checks](#junes-023-snapshot-policy)
and matched all 2,560 reviewed schema definitions. All 17 private tables and
the operator edits view were empty.

The dedicated volume retained its restore marker across a restart. Both
checks confirmed Junes 001–023, seven enabled triggers, 22 routine signatures
and security settings, and the Granblue and SNK Sundays bracket mappings.
The working checkout preserved three local SQL overrides. A clean copy ran
the default launcher with all 20 packaged SQL files. Both starts applied
Backend migrations 004–008 and passed Provider and Dispatcher readiness,
internal key rejection, and synthetic Admin login and logout with CSRF.
The league APIs returned 14 historical leagues and 324 schedule rows.
With scoring publications cleared, each standings response correctly
reported `pending`.

Hosted Admin controls and AUD-04 remained enabled. Local requests for
operator status and live networks returned the expected HTTP 503 with the
disabled message. The snapshot launcher uses synthetic external services.

### Hosted snapshot from c336015

[PR #49](https://github.com/KDotIV/Sengoku-Backend/pull/49) pinned the Junes 023
snapshot from [PR #48](https://github.com/KDotIV/Sengoku-Backend/pull/48),
`1.0.0-ci.1797872803.gc336015ff037a941ca4a236ea32b8cf7f423478d`.
On December 21, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50853901839)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50853901778)
passed QA readiness at `c336015`. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50855436794/job/156966251605)
published the sanitized package to Azure DevOps and verified its download at
17:21 UTC. The [second trigger](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50855456296/job/156970621553)
verified the same package at 17:26 UTC without another capture or upload.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `22817a910020851cc36ee8e2e9cfad5af9bb1d523259c5bd06352d31959e3e6e` |
| Sanitized snapshot | `fe6a5fe64ad295ad8f239a4612c7e0436fa8edf05745b9f0d60547957d0e764f` |

All 25 files passed verification. Only the dump and sanitization report
changed from the PR #47 package. The 22 SQL and tooling files stayed
identical. This refresh requires no QA migration or reader grants.
A network-isolated PostgreSQL 18 restore passed all five
[v18 checks](#junes-023-snapshot-policy) and matched all 2,560 reviewed
schema definitions. All 17 private tables and the operator edits view were empty.

The dedicated volume retained its restore marker across a restart.
Both checks confirmed Junes 001–023, the seven enabled triggers, 22 routine
signatures and security settings, and the Granblue and SNK Sundays brackets.
The working checkout preserved three local SQL overrides. A clean copy
started with all 20 packaged SQL files using the default launcher.

Both local starts applied Backend migrations 004–008. Provider and Dispatcher
passed readiness checks. The HTTP tests verified internal key rejection,
synthetic Admin login and logout with CSRF, 14 historical leagues and
324 schedule rows. Standings returned `pending` for each league because
sanitization clears published scores.

Hosted Admin controls and AUD-04 stayed enabled. The local launcher kept
both features disabled and used synthetic external services. Local requests
for operator status and live networks returned the expected HTTP 503.

### Junes 024 snapshot policy

Both [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50862193413)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50862193160)
deployed at `f87e4a8` after PR #49. The
[snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50863581437/job/156994778265)
failed during capture. The log withheld the private error details. The
023 policy rejects the 024 schema in isolation, and the reader initially
lacked the three new table reads.

On December 21, 2026 at 18:22 UTC, the dedicated reader verified Junes
001–024 on QA PostgreSQL 16.15. All eight checks passed, including the
25 reviewed routines, privileges, private tables and triggers. The
installation check expects owner-only access before reader setup.
After granting access, use the Backend reader checks to verify scope.
Do not replay the migration or the one-time history import.

**Reader grants verified.** At 18:33 UTC the QA owner transaction
granted only table-level `SELECT` on the three new tables to
`sengoku_qa_snapshot_reader`. A separate read-only login then verified
91 of 91 tables, 14 of 14 sequences, no access to any of the six views
and no execution rights on elevated Junes routines. Column checks used
zero-row queries. No application role or hosted setting changed.

For recovery, use the private 024 operator kit. In a fresh pgAdmin tab
on QA as the database owner run `00-preflight-reader.sql`. Only run
`01-grant-reader.sql` if reads are missing. Follow with
`02-verify-reader-as-owner.sql` and check `03-verify-reader-session.sql`
through the dedicated reader connection. The isolated grant rehearsal
covered failed transactions, repeat application, partial access and
rejection of unexpected privileges. No further QA SQL is needed now.

**Private policy v19.** `qa-schema-20261221-junes24-v19` empties
`junes.bracket_polling`, `junes.bracket_history` and
`junes.archive_exclusion` on the isolated restore. It removes nested
polling evidence, imported and verified-live history and reviewed account
exclusions. Each table must be empty even when the others contain no rows.
The new profile requires the complete 001–024 sequence, exact schema,
reviewed column collations and validated constraints.

The synthetic PostgreSQL 16 rehearsal matched all 2,189 QA definitions.
The restricted export restored on PostgreSQL 18 with 2,649 definitions.
Sanitization and a second restore passed all five checks with the same
schema. Individual residue tests covered polling, both history sources
and both exclusion providers. Both policies rejected missing and future
markers, disabled triggers, changed routine security, collation drift and
an unvalidated constraint. All 17 previously supported restore profiles
in the rehearsal also passed.

**Published policy package.** PR #50 selected
`sengoku-local-database` version `1.0.0-qa.20261221.1` from the
private Azure DevOps feed. On December 21 at 21:00 UTC a fresh download
matched all 25 files, including the manifest. A clean import loaded all
20 SQL assets and both private tools. Only the sanitizer, validator and
sanitization evidence changed among the 24 payload files.

| Item | SHA-256 |
| --- | --- |
| Manifest | `8e02fcb6518e6d385138cc63ac77d48d60d4cbbcce68e084d700535e3c5d4556` |
| Retained 023 dump | `fe6a5fe64ad295ad8f239a4612c7e0436fa8edf05745b9f0d60547957d0e764f` |

At 21:01 UTC a fresh PostgreSQL 18 restore of the unchanged
[PR #48 dataset](#hosted-snapshot-from-c336015) passed all five checks.
It retained Junes 001–023 with empty operator, live window and polling
state. The capture preflight accepted v19 and rejected stale v18 inputs.
The producer separately sanitized and validated a synthetic 024 database
using the downloaded policy.

### Hosted snapshot from 3a54ce3

The [repository pin](../dev/local-database.lock.json) selects the first
hosted Junes 024 snapshot from [PR #50](https://github.com/KDotIV/Sengoku-Backend/pull/50),
`1.0.0-ci.1798404090.g3a54ce366d1ac4c9c6eb6302933591360048ce79`.
On December 27, 2026, [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/52168531372)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/52168531384)
passed QA readiness on `3a54ce3`. The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/52169354174/job/161322258732)
published the sanitized dataset to Azure DevOps and verified its download
at 20:55 UTC. The [second trigger](https://github.com/KDotIV/Sengoku-Backend/actions/runs/52169356299/job/161324922985)
verified the same package at 21:01 UTC without another capture or upload.

| Verified file | SHA-256 |
| --- | --- |
| Manifest | `c74ea57015e004570bbb82372547532707d6a364042a06ee11119065531ea445` |
| Sanitized snapshot | `7c51542378bc5f99c22aeb908ec3be61987d6242daba311d90f145573bd1edc5` |

The independent download matched both release receipts. All 25 files
passed verification. Only the dump and sanitization report changed from
the [v19 policy package](#junes-024-snapshot-policy). A network-isolated
PostgreSQL 18 restore passed all five sanitization checks and matched all
2,649 reviewed definitions. This refresh requires no QA SQL or grants.

The persistent volume kept its restore marker across restart. Before and
after restart, the checks confirmed Junes 001–024, nine enabled triggers,
the 25 reviewed 024 routine signatures, and the Granblue and SNK Sundays
brackets. All 20 private tables and the operator edits view were empty.

The working checkout preserved three local SQL overrides. The default
launcher in a clean copy used all 20 packaged SQL files. Both starts
applied Backend migrations 004–008 and passed Provider and Dispatcher
readiness, internal key rejection and synthetic Admin login and logout
with CSRF. The API returned 14 historical leagues and 333 schedule rows.
No league was current on the test date. All 14 standings responses were
`pending` because sanitization clears published scores.

Hosted Admin controls and AUD-04 remained enabled. Both local starts used
synthetic external services and returned the expected HTTP 503 for the
disabled local operator status and live network endpoints.

### Preserve an older Docker volume

Docker state is tied to both the package version and the manifest hash.
Use a separate state directory for each release to preserve earlier volumes.
Run these commands from the repository root in PowerShell 7.4 or later.
Reuse this directory on subsequent starts.

```powershell
$db = ./scripts/LocalDatabase.ps1 -Action Up -StateDirectory .local-e2e/database-3a54ce3
./tests/Run-LocalTests.ps1 -Snapshot -Serve -Configuration Release -DatabaseSettings $db.SettingsPath
```

After stopping the hosts, use `./scripts/LocalDatabase.ps1 -Action Stop -StateDirectory .local-e2e/database-3a54ce3`
to stop that database and retain its volume.

### Snapshot policy requirements

The private policies must cover the complete current schema and reject unexpected schema
drift. In particular, replace account identities/password hashes with synthetic test
identities; remove sessions, OAuth states and provider tokens; clear or replace encrypted
destinations, webhook URLs and external credentials; clear pending deliveries, outboxes,
leases and jobs; and create documented synthetic accounts and useful scenarios. Consider
private player/profile fields and free text, not just login tables. Do not preserve source
Data Protection keys. The policy must state which useful tournament/league data is retained.

The validator must return exactly one JSON object with boolean results calculated from
actual database state:

```json
{"credentials":true,"sessions":true,"destinations":true,"pendingWork":true,"syntheticAdmin":true}
```

Constant `true` values are not a validation policy. The producer separately proves a clean
restore, requires every category to pass, and binds the evidence to the exported dump's
SHA-256, policy version and source revision. SQL output remains in the private ignored
producer workspace because database errors may contain sensitive values. Never upload
raw dumps, SQL, validation output or private logs as public GitHub Actions artifacts.

For an existing dump, the same producer can run without any live source connection:

```powershell
pwsh ./scripts/Build-LocalDatabaseArtifact.ps1 `
  -QaDumpPath '<private QA custom-format dump>' `
  -SanitizationSqlPath '<private sanitizer.sql>' `
  -ValidationSqlPath '<private validator.sql>' `
  -DatabaseRoot './database' -Version '1.0.0' -PolicyVersion 'qa-v1' `
  -SourceRevision '<full reviewed source commit>'
```

`Export-LocalDatabaseArtifact.ps1` packages an already validated dump and its evidence;
it does not sanitize data. Its `-Publish` switch uploads only to the fixed private feed.
Hashes establish integrity and provenance, not independent proof of sanitization. The
reviewed policy and trusted publisher are essential.

## Published dataset and release setup

The initial sanitized QA dataset is published privately as `1.0.0-qa.20261206.1`, from QA
source revision `4002d5725d4c4279e427ee01acc670b095c5fe1b`. The initial manifest had
SHA-256 `c4f64ce2f688f9b59a08a12b51972609bc9ee56737e9ce65cf837af712bdcfc5`.
It includes the complete historical SQL assets and reviewed private policies
(`qa-schema-20261206-v1`), so subsequent releases do not require replacement fixture ZIPs.
The captured database precedes migration 004; that migration is included for local startup
and fresh integration databases. Publishing this artifact did not migrate QA.

The one-time recovery completed in [the existing release workflow](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47724015248)
using its manual `bootstrap_database_assets=true` option. It copies the historical SQL secret into the
private `sengoku-database-bootstrap` Universal Package and verifies the downloaded bytes.
This manual mode skips library publication and QA capture; it makes no sanitization claim.
Only trusted `master` workflow code can publish it. The already published historical bundle
can be recovered when needed:

```powershell
pwsh ./scripts/Bootstrap-PrivateDatabaseAssets.ps1 -Action Download `
  -Version '0.0.0-bootstrap.20261206.1' `
  -ManifestSha256 'eda525363fd1e4f6b739c3a237cacfccf8f55952375a3bcd5cd78913190b78bd'
```

The download fills missing SQL files and preserves local differences, including migration
004 and newly reviewed policy scripts. Those assets were combined with the validated sanitized
dump to build the first complete database package. This bridge avoids another manually
transferred ZIP; it is not the normal recurring dataset workflow. The workflow changes
must be reviewed and available on `master` before dispatching it.

The workflow is `.github/workflows/publish-libraries.yml`, job `database-snapshot`, after
successful library publication. Set `LOCAL_DATABASE_SNAPSHOTS_ENABLED=true` only after
the policies and initial assets are available. The dedicated QA identity reads the
source and the package Publisher uploads the validated result. The workflow
rechecks deployment evidence before privileged stages. Repeated completion events verify
and reuse the already published version instead of capturing a different database under
the same immutable version. Published packages are downloaded again and hash-checked.

Normal releases load `database/local/sanitize.sql` and `database/local/validate.sql` and
their policy version from the pinned artifact. For first bootstrap only, the existing
private fixture secret can include those two files; the legacy exporter includes them
when both exist. A missing policy, required SQL asset, permission or source connection
fails the release step. Do not enable a placeholder policy to get a green workflow.

Record a selected package version and manifest SHA-256 in the lock.
New snapshot versions are immutable; selecting a newer local dataset is an explicit pin
update. Publication does not modify the repository or reset developer volumes.

Trusted-master integration CI switches from the legacy fixture secret to the pinned
artifact when both pin fields are populated. Backend-master federation was added to the
existing Reader identity on December 6, 2026, with user approval; the existing Junes
binding is retained. Repository variable `LOCAL_DATABASE_READER_CLIENT_ID` was set to
`cbdf196b-c11c-4e0c-ab99-a1704a288e08` and read back. Hosted Reader acceptance remains a
separate check after the pinned consumer workflow is published.
Private assets never go to pull-request jobs. The existing legacy CI import remains
available for unpinned bootstrap checkouts so deployment gates are not silently disabled.

The smoke tests create only small synthetic datasets:

```powershell
pwsh ./tests/Test-LocalDatabaseArtifact.ps1
pwsh ./tests/Test-LocalArtifactTool.ps1
pwsh ./tests/Test-LocalDatabaseDocker.ps1 -IncludeLauncherChecks -Configuration Release
pwsh ./tests/Test-LocalDatabaseProducer.ps1
pwsh ./tests/Test-LocalDatabaseRelease.ps1
pwsh ./tests/Test-PrivateDatabaseBootstrap.ps1
```

These smoke checks establish packaging, sanitization execution and Docker lifecycle
behavior. Separately, the private policies passed tests on the captured QA schema and its
local migration 004 variant. The approved QA capture from source `4002d57` was sanitized
and independently restored: 241,407 players, 92,856 tournament links, 783,273 standings,
14 leagues and 26 games remained, with zero source passwords, sessions, private profiles,
feed destinations or queued deliveries/comms. The raw dump and temporary credentials were
deleted. The complete package passed another restore/validation before private publication.
The full six regression harnesses, library automation checks and historical-fixture
PostgreSQL/HTTPS integration suite passed locally. The final QA snapshot also passed 26
local checks covering startup/migration, readiness, Admin login/CSRF, preserved data and
local edits across database and host restarts; its source archive stayed unchanged.
Hosted Reader consumption and recurring publication also passed. The
[scoring-commit CI run](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47732253846)
downloaded the private artifact and completed the PostgreSQL/HTTPS integrations. After
both QA hosts deployed `99e7e06`, the existing
[post-deployment release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47732860008)
captured QA with migration 004 present, sanitized it, verified independent restores, and
published/download-verified dataset
`1.0.0-ci.1796608579.g99e7e064cfc6e0981689c5e324e324ea2e3a7b68`.
Its manifest SHA-256 is
`38ad10146ae760cd1ad9773d31f31871d68ac75445273989ff16849f99333fd6`.
That recurring publication did not replace the repository's then-current pin
`1.0.0-qa.20261206.1` or developers' existing volumes.

The earlier catalog repair and private tooling update pinned `1.0.0-qa.20261207.2`, manifest SHA-256
`a503790e828b99b6714d491e1775e8ab001bc3f0f9946c7ca138525500eed367`.
This is a private SQL/policy refresh over the identical sanitized snapshot from `4002d57`,
not a fresh QA capture. It includes migration 005 and policy `qa-schema-20261207-catalog-v2`;
an independent restore passed all privacy checks and retains the original attestation as
provenance. Fresh hydration verified all 17 SQL assets, and publication was verified by a
fresh private-feed download. The policy accepts only the reviewed existing and post-005
schema fingerprints, including the PostgreSQL 16 dump-to-18 restore representation.
Existing local volumes remain intact. See [catalog repair](catalog-integrity-repair.md)
for runtime/cleanup acceptance, which is separate from package publication.

The owner requested that the fixture exporter and snapshot publisher stop being tracked.
They now ship as the two explicitly allowlisted `tooling/*.ps1` files in the checked private
manifest. `Sync-PrivateDatabaseTools.ps1` verifies the pinned artifact and hydrates the
Git-ignored scripts without executing them or overwriting divergent files. The public
`Invoke-PrivateDatabaseTool.ps1` wrapper selects only `PublishSnapshot` or `ExportFixtures`.
QA capture/bootstrap helpers verify the same pin before loading shared private functions.
No arbitrary executable path or unpinned package is accepted by this loader. SQL overrides
retain their existing behavior; executable overrides fail closed and require review.
The recurring snapshot producer carries both verified tools into each new private package.
Deployment gates and separate Reader/Publisher/QA identities remain unchanged. The release
and bootstrap safeguard tests now run after private hydration in trusted CI; public PR
checks exercise the loader and producer with synthetic tool files and no private access.

References: [Azure Universal Packages](https://learn.microsoft.com/en-us/azure/devops/artifacts/quickstarts/universal-packages?view=azure-devops),
[CLI download/publish](https://learn.microsoft.com/en-us/cli/azure/artifacts/universal?view=azure-cli-latest),
[PostgreSQL logical restore](https://www.postgresql.org/docs/18/app-pgrestore.html).
