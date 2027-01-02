# Backend context and cross-repository handoffs

Initially reviewed December 6, 2026 (America/New_York) as a source and documentation
assessment. The subsequent scaffold and scoring rollout records below distinguish live
acceptance from that initial review. Update this map when contracts or rollout gates
change; detailed behavior belongs in the linked feature documents.

## Initial review: revisions and scope

| Repository | Local committed revision | Scope |
| --- | --- | --- |
| Sengoku-Backend | `190fa9bf50d8340fc46dc2d70cfa325698cfbbfd` | Recent changes after `1d292c4` (November 12), including November 27 league work and December 5–6 PRs #10–#16 |
| Sengoku-FrontEnd | `813cb9369e3788c8ce1546e0900c14c76c8b961a` | Current routed UI, account/feed/league clients and integration handoffs |
| Sengoku-Junes | `c317e34c6879dd61c39cbc82da84f0efdf9b3e52` | Package, catalog, VIP, media ownership and content-eligibility handoffs |

Backend and Frontend were clean at review start. Junes had an existing uncommitted
`src/Junes.Infrastructure/TwitchTokenProvider.cs` edit; it was not changed or used to infer
released behavior. Sibling repositories were read-only. Old handoffs include paths from
another workstation and historical branch/worktree positions; use revisions, not those paths,
to establish which contract is present. No remote fetch, live schema/QA request, migration,
deployment, package publication or external message was performed in that initial review.

Concurrent documentation refreshes appeared in both sibling working trees during this
assessment, including Frontend `docs/current-integration-context.md` and Junes foundation/VIP
notes. They were read for consistency and left untouched. The pinned references below retain
the committed evidence baseline; recheck those newer working copies before the next task.
Frontend's local `docs/backend-e2e-handoff.md` is an older, unversioned copy, not a file at
the reviewed commit. Its October implementation checklist is historical; use the current
Backend contract and the committed Frontend handoffs below instead.

## Recent changes now present

The December 6 follow-up reviewed Frontend `4b6351d` and Junes `57b1938` against
Backend `875f2ba`. Frontend was clean at the initial review; a later check found concurrent
uncommitted standings cutover work, which this Backend handoff does not certify.
Junes' existing uncommitted
`TwitchTokenProvider.cs` edit remains outside this review. The
[Frontend standings cutover handoff](frontend-standings-handoff.md) gives the delivered
API, verified QA evidence and exact client changes. The updated
[VIP integration record](vip-admin-integration.md) incorporates Junes' real gateway
acceptance and records the subsequently completed human-audit QA verification at Backend
`45034ae`; the existing synthetic source is now disabled at version 5.

The reusable Postman-to-CLI session handoff is on master at `06afbb7`; both QA hosts passed
deployment and readiness checks at that revision. Its [live QA verification](qa-session-handoff.md#live-qa-verification)
on December 6, 2026 (America/New_York) confirmed the fresh receiver handoff followed by a
read-only CLI `GET /api/user/Session`: HTTP 200, `userId: 491942`, `isAdmin: true`, and exit
code 0. The encrypted local session, receiver lock and generated collection were confirmed
removed. No desktop control, QA mutation requests or shared-session revocation occurred.
This acceptance does not establish live CSRF-write or feature-specific audit behavior.

Delivery history now requires Admin **and** ownership at the existing
`GET /api/event-feeds/subscriptions/{subscriptionId}/deliveries` route. The newest-50
`FeedDelivery[]` response and ordinary subscriber flows are unchanged; permission removal
takes effect on the next request, malformed identity fails closed, and no database migration
is required. See the [history contract and response codes](event-feeds.md#admin-only-delivery-history).
The full six-harness Docker/PostgreSQL/HTTPS run and 48 release automation checks passed
locally, including real-session role revocation and history ordering. Hosted verification
for its code commit is recorded below. The December 12 read-only check verified the host
revision without repeating the authenticated QA history tests.

The December 6 [Service Bus intake audit](service-bus-ingestion-audit.md) confirmed live QA
consumption and a draining player backlog, but found false-success, commit/publication,
retry/settlement, missing-parent and concurrency hazards. Its KQL, queue observations and
phased repair plan are recorded separately from the Admin-history change. The owner chose
assessment first: intake concurrency remains one and no Service Bus behavior, queue settings,
DLQ replay or polling was changed. The temporary receiver grant was removed after read-only,
bounded peeks. Additional callback parallelism requires replay-safe writes and coordination
across messages, scheduled/direct paths and replicas.

The follow-up [catalog integrity and online-event audit](catalog-integrity-audit.md)
measured 6,500 ID-only child rows whose IDs all match parent tournament IDs, consistent
with `EnsureLinkIdExists` mixing the two identity domains. QA has 78 parents without game
associations, 1,007,482 blank address rows and no nonnull-parent orphans; the TNS pilot
`980392` was absent from Backend and Junes catalog records. At audit time automatic
discovery used state filters. The audit separates these blockers from historical missing child starts
and unused `player_ids`, which Junes does not require. Stop creating incomplete rows and
repair validated parent/child persistence before historical reconciliation or concurrency.
The assessment is read-only; no cleanup, migration, intake, polling or source activation
was performed. The Admin-history fix merged in
[PR #18](https://github.com/KDotIV/Sengoku-Backend/pull/18). Its code commit `a74cf1c`
passed hosted regression, synthetic session-handoff and CodeQL checks. The private hosted
database job was skipped for the PR; isolated Docker/PostgreSQL/HTTPS passed locally.

Local database scaffolding uses a persistent PostgreSQL 18 Docker volume backed by the
[pinned private Azure package](local-database-artifacts.md#hosted-snapshot-from-3a54ce3). Tests use fresh databases and the same
artifact's SQL assets. Scaffold commit `69323d4` and scoring commit `99e7e06` are on
master; both revisions passed hosted checks and matching QA deployments. The
[one-time bootstrap](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47724015248)
published historical SQL privately at `0.0.0-bootstrap.20261206.1`. It is a SQL recovery
package, not a QA data snapshot. The approved QA capture was sanitized, independently
restored and published privately with all historical assets. Raw capture and temporary
credentials were deleted. Schema-reviewed private sanitization policies passed on the
observed QA schema and its local migration 004 variant; full local regression and
PostgreSQL/HTTPS integration passed after SQL recovery. Hosted dataset consumption and
recurring snapshot release acceptance are tracked separately in
[database artifacts](local-database-artifacts.md). Publication extends the existing
post-deployment library workflow; no separate private repository or pipeline is required.
Local consumers never connect to QA.

### December 12 intake and Discord follow-up

Before PR #19, both QA hosts reported `bee458a`. The hosted [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47916460952/job/146967581627)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47916461042/job/146967582372)
runs failed the same duplicate-child integration test and skipped deployment. QA has
a variant of private migration 005. Its fingerprint differs from the rehearsed cleanup.
Keep historical cleanup separate until the schema differences and dependencies are reconciled.

[PR #19](https://github.com/KDotIV/Sengoku-Backend/pull/19) merged as `5414e39`.
Both [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49003705023)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49003705143)
deployed successfully and reported ready at that revision. The [catalog follow-up](catalog-integrity-repair.md) restores
duplicate-child rejection, connects scheduled online topic 105 to the worker and
checks pagination before writing. A proven online-only tournament can omit its
venue. Local, hybrid and unknown attendance still require a venue or street address.
The new writer uses the existing shared catalog function on QA and in the pinned package.

The [TNS handoff](catalog-integrity-repair.md#tns-online-intake-and-junes-handoff)
records eight upcoming QA tournaments, 16 verified brackets and exact game IDs.
Junes QA returned all six eligible editions with matching times. BlazBlue and 2XKO
have no enabled channels. [PR #20](https://github.com/KDotIV/Sengoku-Backend/pull/20)
added the four missing games on master. The December 12 QA startup scans on
`e2036ba` captured all eight parents. Broadcast polling was disabled during that check.

The [Junes discovery update](catalog-integrity-repair.md#junes-scheduled-discovery)
extends the scheduled online and state searches to a rolling 14 days ahead in UTC.
Fatal Fury (`73221`) completes online coverage of the eight pilot game IDs.
Revision `ee6bc27` superseded the earlier ten-day cutoff on QA. Readiness alone
does not confirm fresh editions for each game.

The local [JP/KR venue searches](catalog-integrity-repair.md#japan-and-south-korea-venue-discovery)
are independently disabled by default. They preserve worldwide online intake
and the current bracket projection. Junes reviews online competition countries
by exact bracket or approved numbered series for the same game.
Deploy both hosts with [lookup safeguards](catalog-integrity-repair.md#shared-province-lookup)
before adding the separately reviewed regional capital rows.
The [private organizer handoff](private-tournament-leads.md) produces local
review candidates only. Junes independently checks the handoff version,
enabled sources and duplicate identities. No new playback source is enabled.

Junes owns the [Watch Guide schedule and polling controls](https://github.com/KDotIV/Sengoku-Junes/blob/c86ec2a324acf78e73212d2501bc86e302e1b267/docs/watch-guide-demo.md)
and the [exclusive playback contract](https://github.com/KDotIV/Sengoku-Junes/blob/85aeb82/docs/watch-guide-replay-handoff.md#exclusive-playback-contract-from-migration-014).
For all eight channels, a locked live program owns its full interval, including
breaks, late starts and outages. The [viewer](https://github.com/KDotIV/Sengoku-FrontEnd/blob/7d348c9/docs/watch-guide-integration-handoff.md#exclusive-live-windows)
shows standby if the owner is unavailable. Never substitute another feed or
recording. Only a fresh guide can authorize playback at recovery or slot end.
Junes reported Worker `85aeb82` on QA at 22:03 UTC and confirmed that
Strive went to standby and returned to the same live owner without a replay.
Backend catalog rows supply identity and timing evidence only.

Keep the [Junes read coalescing](https://github.com/KDotIV/Sengoku-Junes/blob/85aeb82/docs/watch-guide-request-limits.md#december-13-traffic-response)
and Frontend request pacing (`c070d1c`) in place. On December 13 from 21:49
through 21:59 UTC the Junes API reported seven 503s. Neither Backend host
reported inbound 429s or 5xx responses. Azure reported zero PostgreSQL
connection failures and a peak of 26 connections in that interval. Two of
the seven 503s recorded an acquisition failure. The other five lacked
database timings. The Junes acquisition timer combines pool waits and
connection setup. Distinguish those paths before changing pool limits.

At 22:10 UTC on December 13, Junes verified that one QA API instance
counted the workstation and an Azure client separately. Both catalogue
requests returned 200 and the instance retained two external address
entries. This proves separation for that pair only. Viewers sharing a
public address still share its limits.

Junes also reported 42,960 successful local HTTP reads from 600 synthetic
clients over five refresh waves with a four-connection pool and enforcement
enabled. The rehearsal included a live, standby and recovery sequence at
the same guide version. Hosted capacity for 600 viewers remains open.

Frontend `7c1b10e` and Junes API `6000d3a` deployed later that evening.
At 22:32 UTC Junes traced one startup 503 to two failed physical connection
attempts before SQL execution. The server reported a peak of 15 connections
and no failed connections that minute. Do not infer a cause for earlier
failures from this single observation.

The [AUD-03 infrastructure baseline](aud-03-capacity.md) and
[aggregate queries](aud-03-queries.md) cover 21:25–00:25 UTC on December
13–14. All 11 guide 503s fell outside the eight server connection failure
minutes. A subsequent configuration check found both Backend main pools
allow 10–100 connections each against 35 ordinary server slots. Measure
actual demand and restart overlap before assigning a combined budget.
Hosted capacity for 600 browsers and idle-reopen recovery remain open.
The first Backend P0 change adds [optional per-pool telemetry](operation-logging.md#postgresql-pool-telemetry)
and [dashboard queries for pools and job overlap](aud-03-queries.md#backend-pool-windows).
The monitor is off by default. No QA settings or pool budgets changed.
Explicit checkouts and driver-wide commands have different coverage.
Historical command failure counts can miss driver-only error markers.

The [Junes bracket catalog v1 handoff](junes-bracket-catalog.md) records the
seven-day Guide's Worker-only lookup, including historical IDs and same-game
siblings. The [v9 package](local-database-artifacts.md#junes-bracket-catalog-rollout)
introduced Backend migration 008 in `1.0.0-qa.20261213.2`.
All 25 downloaded files matched. On December 13, the owner applied the QA
grants and reported a successful direct catalog runtime probe. Backend and
Junes independently [verified effective access](junes-bracket-catalog.md#qa-verification-on-december-13)
at 19:21 UTC on Junes 010. Junes later reported Worker `bcdea58` on QA
with eight fresh guide projections at 19:29 UTC.

After the owner granted the three missing Junes 011 reads, the QA snapshot
login verified all 81 table and 14 sequence reads at 19:36 UTC on December 13.
The first [v10 package](local-database-artifacts.md#junes-011-snapshot-policy)
shipped as `1.0.0-qa.20261213.3` with the revalidated Junes 010 dump.
[PR #28](https://github.com/KDotIV/Sengoku-Backend/pull/28) deployed both
QA hosts at `24d1ba0`. Its [hosted Junes 011 snapshot](local-database-artifacts.md#hosted-snapshot-from-24d1ba0)
passed the clean launcher and persistent Docker checks, including Backend 008
and synthetic Admin login.

[PR #29](https://github.com/KDotIV/Sengoku-Backend/pull/29) deployed both hosts
at `faa694b` and published an 011 snapshot before Junes migrated. At 21:06 UTC
on December 13, the dedicated QA reader verified Junes 001–013, all 81 table
and 14 sequence reads, and no execution rights on the five changed routines.
The [012 and 013 snapshot policy](local-database-artifacts.md#junes-012-and-013-snapshot-policy)
shipped as `1.0.0-qa.20261213.4`. All 25 downloaded files matched
the reviewed package. [PR #30](https://github.com/KDotIV/Sengoku-Backend/pull/30)
deployed both hosts at `d73b3ac` and published the [verified 013 snapshot](local-database-artifacts.md#hosted-snapshot-from-d73b3ac).

After the owner granted the two new reads, the QA snapshot login verified
Junes 014, all 83 tables and 14 sequences at 21:57 UTC on December 13.
The [014 policy](local-database-artifacts.md#junes-014-snapshot-policy)
shipped as `1.0.0-qa.20261213.5`. All 25 downloaded files matched the reviewed
package. [PR #31](https://github.com/KDotIV/Sengoku-Backend/pull/31) deployed
both QA hosts at `5647d74` and published the [verified 014 dataset](local-database-artifacts.md#hosted-snapshot-from-5647d74).
Backend verified the download and isolated restore before releasing the
015 hold. The local snapshot deliberately excludes live ownership and
activation. Verify playback separately using synthetic data and Worker grants.

The dedicated QA snapshot login confirmed [Junes 015](local-database-artifacts.md#junes-015-snapshot-policy)
on December 13. After the owner granted the two new reads, the 23:44 UTC
check passed for all 85 tables and 14 sequences. The five restricted views
and 21 checked routines remained inaccessible. All 25 files in the private
v13 release `1.0.0-qa.20261213.6` matched the reviewed package on download.
That release carried the revalidated 014 dataset. The later
[hosted 015 dataset](local-database-artifacts.md#hosted-snapshot-from-c6c5b6d)
was restored and revalidated locally for the v14 policy review.

On December 18 the dedicated QA reader verified [Junes 016](local-database-artifacts.md#junes-016-snapshot-policy)
and the same 85 table and 14 sequence reads. Existing access covers all five
new live-window columns. No grants were needed. The v14 policy release
`1.0.0-qa.20261218.1` carried the sanitized 015 dataset. All 25 files
matched on download. The capture check rejected a stale v13 preparation.

On December 19, [PR #34](https://github.com/KDotIV/Sengoku-Backend/pull/34)
deployed both QA hosts at `848433f`. PR #35 selected the
[hosted 016 dataset](local-database-artifacts.md#hosted-snapshot-from-848433f)
with the same v14 policy. Use a [separate state directory](local-database-artifacts.md#preserve-an-older-docker-volume)
to keep existing Docker volumes. The sanitized data excludes private live
and backup assignments. Review any later Junes schema change before capture.

After [PR #35](https://github.com/KDotIV/Sengoku-Backend/pull/35),
the [hosted 016 publication](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50517072062/job/155875353525)
at `20162c9` completed before the owner applied Junes 017. At 17:53 UTC on
December 19 the dedicated reader confirmed [017 and its existing access](local-database-artifacts.md#junes-017-snapshot-policy).
No additional reader grants were needed. The initial v15 policy package
`1.0.0-qa.20261219.1` retained the sanitized 016 dataset from `20162c9`.

[PR #36](https://github.com/KDotIV/Sengoku-Backend/pull/36) deployed both
QA hosts at `a81cac6` and produced the [hosted 017 dataset](local-database-artifacts.md#hosted-snapshot-from-a81cac6).
On December 19 the dedicated snapshot reader verified
[Junes 018 and then 019](local-database-artifacts.md#junes-018-and-019-snapshot-policy)
in QA. All 85 tables and 14 sequences remain readable. No reader grants
were needed. The initial v16 package retained the 017 dataset.

[PR #37](https://github.com/KDotIV/Sengoku-Backend/pull/37) deployed both
QA hosts at `91cb196`. The initial v17 package combined the
[verified 019 snapshot](local-database-artifacts.md#hosted-snapshot-from-91cb196)
with the [Junes 020 policy](local-database-artifacts.md#junes-020-snapshot-policy).
The dedicated reader confirmed 020 without additional grants.

[PR #38](https://github.com/KDotIV/Sengoku-Backend/pull/38) deployed
both QA hosts at `138ffc2` on December 19. That release produced the
[hosted 020 snapshot](local-database-artifacts.md#hosted-snapshot-from-138ffc2).
The second release reused the same package. Local PostgreSQL 18 retained
the verified dataset across a restart. Use a [separate state directory](local-database-artifacts.md#preserve-an-older-docker-volume)
to preserve earlier Docker volumes.

[PR #39](https://github.com/KDotIV/Sengoku-Backend/pull/39) deployed
[Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50549745223/job/155977369128)
and [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50549745238/job/155977416341)
at `fce33dc`. The [fresh 020 capture](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50550458529/job/155979557555)
passed sanitization, private publication and download verification at 23:00 UTC on December 19.

[PR #41](https://github.com/KDotIV/Sengoku-Backend/pull/41) deployed both QA hosts at
`ce394a6`. The [last hosted 020 capture](https://github.com/KDotIV/Sengoku-Backend/actions/runs/50556096209/job/155997167230)
passed publication and download verification before the owner applied Junes 021–023.
On December 20 the dedicated QA reader verified 88 tables and 14 sequences
after the owner granted three scoped reads.

[PR #42](https://github.com/KDotIV/Sengoku-Backend/pull/42) deployed both QA hosts at
`eff98a6` with the [reviewed v18 policy](local-database-artifacts.md#junes-023-snapshot-policy)
and produced the [first 023 dataset](local-database-artifacts.md#hosted-snapshot-from-eff98a6).
[PR #44](https://github.com/KDotIV/Sengoku-Backend/pull/44) pinned the
[PR #43 dataset](local-database-artifacts.md#hosted-snapshot-from-0393072).

[PR #49](https://github.com/KDotIV/Sengoku-Backend/pull/49) pinned the
[023 snapshot from PR #48](local-database-artifacts.md#hosted-snapshot-from-c336015)
and deployed both QA hosts at `f87e4a8`. Its snapshot failed after QA
advanced to [Junes 024](local-database-artifacts.md#junes-024-snapshot-policy).
Junes then deployed Worker `8597f75`. On December 21 the dedicated QA reader verified all 91 table
and 14 sequence reads after the three scoped grants. No further SQL is
pending for 024. The private v19 policy clears bracket polling, history and
archive exclusions. Do not rerun the PR #49 workflow against 024.

[PR #50](https://github.com/KDotIV/Sengoku-Backend/pull/50) deployed both QA hosts
at `3a54ce3` on December 27 with the v19 policy. The [repository pin](../dev/local-database.lock.json)
now selects the [first hosted Junes 024 snapshot](local-database-artifacts.md#hosted-snapshot-from-3a54ce3).
The PostgreSQL 18 restore passed all five sanitization checks. The local
volume retained its restore marker across restart. Use a
[separate state directory](local-database-artifacts.md#preserve-an-older-docker-volume)
to keep earlier volumes.

The [TV_FGC operator workflow](tv-fgc-operator-controls.md) uses a separate synthetic
Junes fixture. Provider owns session, Admin, CSRF, alias and audit handling. Junes owns
delayed-start evidence, recovery, active broadcast protection and atomic schedule changes.
The five schedule operations require a current Admin session and the exact
`https://battleledger.io` origin, even when other sites can use account routes.
POSTs also require CSRF. Hosted QA controls were enabled after the PR #45 capture.
The owner confirmed synchronized status and eight channels on December 20.
The local launcher keeps controls off by default. The snapshot contains no operator decisions.
Local verification requires no changes to [hosted settings](tv-fgc-operator-controls.md#service-boundary-and-release-gates).

The [AUD-04 live network read](tv-fgc-operator-controls.md#live-network-read)
was enabled in QA after the PR #46 capture. It requires a current Admin session
and the exact BattleLedger origin. Junes expires each live entry after five minutes
of inactivity. The private Azure workbook shows aggregate counts only. The
local Docker launcher keeps both operator and network access off by default.
See the [December 20 verification](tv-fgc-operator-controls.md#december-20-qa-verification).

Bracket format, online region
and actual completion times are unknown in Backend storage. A stored status
has no independent observation time. Junes reconciles exact provider evidence
and owns the schedule and playback decisions.

The [player outbox and recovery procedure](service-bus-ingestion-audit.md#rollout-and-reconciliation)
requires private migration 006 before either new writer runs. On `afef8ef`,
[Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49007736109) and
[Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49007736173)
skipped deployment after hosted integration failed on the missing migration and a
missing JSON Accept header in the restored QA helper. The follow-up restores the
header and checks TNS jobs at the database transaction boundary. The [published
private package](local-database-artifacts.md#player-intake-outbox-release-prerequisites)
includes 006 and the previously sanitized dataset. A fresh download matched the
reviewed manifest and all files. The new pin passed the private bootstrap and release
checks, all six regression suites and Docker PostgreSQL 18/HTTPS integration in a
clean local copy. QA migration 006 matched the private package. On December 12,
[Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49010027174) and
[Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49010027172)
passed readiness on `e2036ba`. The outbox recorded all 16 TNS receipts including
both 2XKO brackets. See [state search failures](catalog-integrity-repair.md#state-searches-and-repeated-venues)
and [runtime role separation](service-bus-ingestion-audit.md#runtime-role-separation)
for the remaining rollout work. The separate [library release](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49010719811)
stopped on the exact 10.0.404 SDK check when the runner selected 10.0.405.
Library and snapshot publication were skipped on that attempt.

On December 12, 2026 the [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49014767195)
and [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49014767244)
reruns deployed `8f20f83`. Both live readiness endpoints returned HTTP 200 for the
same commit. The [library job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49016483090/job/150768647359)
accepted SDK 10.0.405, published three packages and verified clean restores and
anonymous denial. Independent Azure Artifacts downloads matched the source revision.
The [snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49016483090/job/150769205635)
failed while retrieving the password before a dump started.

The [QA snapshot reader](local-database-artifacts.md#qa-snapshot-reader-and-key-vault)
passed staging and was enabled on December 12. After the three Junes inventory
grants, a fresh read-only TLS session verified access to 486 columns across
69 tables, plus 14 sequences and three views. The operator retrieved the reader
credential from the Backend vault. The dedicated master-federated identity has
one verified secret-scoped read assignment.

On December 12 the [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49030319373)
and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49030319455)
reported ready on `ee6bc27`. The [library job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49030930559/job/150815383903)
published three packages. Both subsequent snapshot attempts stopped at the
pre-capture policy check. No QA data dump started.

The subsequent [schema 7 policy release](local-database-artifacts.md#junes-schema-7-snapshot-policy)
was verified locally against the QA migration 005 variant, replay and tournament
inventory. All 23 files downloaded from the private Azure feed matched the reviewed
package. The pin retains the previous sanitized dataset. After both hosts
deployed `8faaca1`, the [hosted snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49052229269/job/150885026530)
verified workflow access, capture and publication.

The Dispatcher HTTP fix preserves response status when a gateway returns
HTML, malformed JSON or an empty error. See the [feed and Admin error contract](event-feeds.md#dispatcher-errors)
and [December 12 concurrency decision](service-bus-ingestion-audit.md#december-12-concurrency-decision).
Keep intake at one callback per queue. The QA review found HTTP 429s during Player work
and outstanding Event dead letters. Deployment slots were deferred.
The [December 13 Connecticut investigation](catalog-integrity-repair.md#connecticut-and-overlapping-state-codes)
reproduced a Spanish parent with the same state code and no child list.
US state and game searches now include the country filter locally. The
redacted PostgreSQL replay verified seven parents and 19 brackets. The
[Player receipt comparison](service-bus-ingestion-audit.md#player-receipt-comparison)
found two active ownership conflicts and one candidate for guarded recovery.
QA acceptance, Player recovery and Comms retries remain in the
[open intake and delivery tasks](service-bus-ingestion-audit.md#open-intake-and-delivery-tasks).

The [HTTP attribution and shared request scheduler](service-bus-ingestion-audit.md#p2-http-attribution-and-shared-request-scheduling)
passed local PostgreSQL 16.15 and 18 tests. The shared budget defaults off.
The owner reported applying [Backend migration 007](local-database-artifacts.md#scheduler-migration-007)
and the corrected scheduler grants on QA. Historical HTTP stages cannot identify
the source of the 429s.

The [Junes 009 snapshot policy](local-database-artifacts.md#junes-009-snapshot-policy)
shipped in the private `.6` package with the previous dataset. The corrected reader scripts and policy
recognize the exact QA line endings in ten stored routines. After the owner
applied the five missing grants, a direct QA reader session passed the
December 12 checks for all 76 tables and 14 sequences.

Both QA hosts passed readiness on `61f3da2`. Before the reader grants,
[release 45](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49059159595/job/150907633788)
and [release 46](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49059161949/job/150909030939)
published libraries but failed at the QA capture step. The logs suppress the
underlying command error. Azure DevOps had no snapshot for that revision.
Its `.3` pin predates Junes 009 support.

[PR #23](https://github.com/KDotIV/Sengoku-Backend/pull/23) deployed both hosts at
`d9b9527`. The [hosted snapshot job](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49064761552/job/150925575027)
captured QA, sanitized the dataset under v7 and verified the Azure DevOps
publication. Independent download,
PostgreSQL 18 restore, local API checks and Docker restart all passed.

On December 13 a direct QA snapshot reader session confirmed all 78 table
and 14 sequence reads after the owner granted access to the two Junes 010
tables. The [Junes 010 snapshot policy](local-database-artifacts.md#junes-010-snapshot-policy)
first shipped in `1.0.0-qa.20261213.1` with the earlier Junes 009 dataset.
[PR #26](https://github.com/KDotIV/Sengoku-Backend/pull/26) deployed both QA
hosts at `5dcef4c`. The initial v9 and v10 packages reused the [Junes 010 capture](local-database-artifacts.md#hosted-snapshot-from-5dcef4c)
from that release. The v8 checks passed on the restored dump. Docker startup,
restart, both hosts, synthetic Admin authentication and historical schedules
passed locally. Use a [separate volume](local-database-artifacts.md#preserve-an-older-docker-volume) to keep older data.

The [P1 intake safeguards](service-bus-ingestion-audit.md#december-12-p1-intake-safeguards)
deployed with `ee6bc27`. Each delivery gets a new scope, with no prefetch and a shared Start.gg
budget per process. Player and standing writes are atomic. Multi-player entrants
hold the capture for review with `TeamEntrantUnsupported`. Migration 006 remains
required. No new migration, live replay or concurrency change was made.

The [Discord delivery follow-up](event-feeds.md#delivery) matches all current candidate
IDs before limiting parent editions. A never-attempted OnInsert message refreshes
when its cooldown ends. Prior sends, ambiguous reservations, retries and scheduled
snapshots stay protected. Both inspected QA feeds are in-person only. No feed settings,
polling, concurrency or delivery history were changed during the read-only review.

On December 12, all four QA deliveries marked sent in the previous week contained one
parent each. The two pending messages had zero attempts and contained one and two parents.
Another two and four parents respectively matched at inspection time, well beyond the
first five or ten raw changes. One per feed would start before the scheduled send.
Counts can change before dispatch. Each feed still enforces its existing limits.

The branch passed all six regression harnesses, 48 release automation checks, 116
catalog assertions and the local HTTPS workflow on disposable PostgreSQL 18 and
16.15 with the pinned SQL. `CalendarDeliveryChecks` covers an old pending job, four
concurrent claimants, overflow, frozen retries, closed registrations and expiry.
Discord and broker I/O were simulated. This is local evidence only.

### Earlier catalog evidence

The original P2 Docker regression/PostgreSQL/HTTPS run passed, including 87 catalog checks
and 48 release automation checks. Private artifact `1.0.0-qa.20261207.2` was published and
verified by a fresh download: it adds 005 and reviewed policies over byte-identical prior
sanitized data, with fresh restore/validation evidence and original provenance retained.
It also distributes the fixture exporter/snapshot publisher privately, as requested;
the public wrapper verifies their manifest before use, and trusted CI hydrates them before
dependent checks. Both scripts remain Git-ignored and automatic snapshots remain enabled.
The private cleanup operator passed million-row backup/delete/restore rehearsal and final
focused schema/control safeguards; its reviewed script hashes and evidence are frozen.
Read-only QA fingerprint differences were explained by historical physical metadata and
reproduced locally before deriving the post-005 guard. No live cleanup has occurred.
The owner approved removing invalid feed-candidate work only for otherwise
unreferenced strict placeholders; referenced addresses/history remain protected for repair
or review. The child/outbox transaction is live on `e2036ba`. Broader settlement
and replay policy are still pending. Intake concurrency and disabled Junes polling are unchanged.
The location-worker PR finding was reproduced on `af21ce9` and corrected: incomplete
pages and exhausted 429 retries propagate their original failure instead of completing
as empty intake. The original message reaches the existing dead-letter path; valid empty
captures still complete. This does not implement automatic replay or a new retry policy.
The worker regressions cover later-page GraphQL errors/missing data/metadata, bounded
429 exhaustion, zero database/send effects, original-message settlement and valid controls.
Namespace cleanup uses `using` directives; AGENTS.md now records that convention. The
final incremental solution build after those edits passed with zero warnings/errors.
Code commit `af21ce9` passed [hosted CI](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47757463429)
and [CodeQL](https://github.com/KDotIV/Sengoku-Backend/actions/runs/47757460010), including
public artifact/Docker/package checks. Private integration was skipped on the PR; the
full private workflow passed locally. CodeQL reported no new alerts in the changed code.
Read-only QA inspection confirmed the prerequisites for Dispatcher-only maintenance while
keeping Provider artwork and SCM available. That preflight predates the changed QA schema.

| Change / evidence | Current meaning |
| --- | --- |
| League integration, `250691a` | Session-derived `GET/POST /api/leagues/{leagueId}/registration`, legacy write authorization and corrected league-read DTO/query handling are present. The old account-creating registration route returns 410. These changes do not repair the legacy score publication workflow. |
| Configurable feed cooldown, `357be53` | `cooldownHours` is 0–168; default 5, zero disables the additional cooldown. Omitted/null means default on create and preserve on update. Admin/version/CSRF controls remain. Apply only the documented upgrade section to an already-shared database. |
| .NET 10 / worker lifecycle, PR #10 (`e644a70`) | SDK `10.0.404` is pinned with `latestPatch`; projects target `net10.0`. `HostedServiceDriver` coordinates owned-worker startup, cancellation, failure propagation and scoped async disposal. Provider/Dispatcher must deploy at the same revision with persistent Data Protection keys intact. |
| BracketRunner and security, PR #11 (`0b1843d`) | Saved watches, current-round captures, shared card cache and refresh worker replace legacy imports for the main UI. HTTP security inventory, pre-validation identity checks and retry/error classification were strengthened; do not weaken them to silence static analysis. |
| Played history / first private packages, PR #12 (`d15ea59`) and acceptance PR #13 (`bd9940b`) | Actual played sets, final placement, entrant count and separate byes are captured. The three .NET libraries were published at immutable `1.0.0-rc.1`; reader/publisher/access acceptance is recorded separately from host deployment. |
| Automatic library publication, PR #14 (`b54b31c`) | Publication waits for both successful deployment/readiness runs for the exact source commit, then builds/tests/validates packages. Deterministic commit-based versions and ZIP timestamps support safe retry. Consumer pins are not upgraded automatically. |
| VIP proxy / Postman, PRs #15–#16 (`861ad53`, `190fa9b`) | Admin session/CSRF protects Provider GET/PUT to the Junes registry. PUT is complete replacement with an optimistic version; omitted required JSON members fail. Postman supports create/load/replace/disable without exposing the service key. |

Read [local testing](local-testing.md), [deployment](../.github/DEPLOYMENT.md),
[event feeds](event-feeds.md), [legacy league authorization](legacy-league-authorization.md),
[BracketRunner integration](registration-bracket-runner-integration.md),
[bracket processing](bracket-processing.md), [VIP integration](vip-admin-integration.md),
[package consumption](library-packages.md) and [release operations](library-package-release.md)
for the authoritative details.

## BracketRunner contract to preserve

- `POST /api/players/BracketRunner/Lookup` and `POST /api/players/BracketRunner/Snapshots`
  require session and CSRF. Analysts may select another Start.gg player; verified ownership
  belongs to the separate legacy import flow. `GET .../Snapshots/{watchId}` is public and
  storage-only. Preserve stable watch IDs and the 202/429 refresh states.
- Watches are unique by game-event slug and external player ID. Database leases fence stale
  snapshot/card writers; incomplete upstream downloads retain the last complete capture.
  A shared player-card cache already exists (`HistoryHours`, default 6), along with saved
  watch snapshots. The frontend's caching follow-up is a performance investigation, not
  evidence that no cache exists.
- `playedSetsStatus: Complete` plus an actual array is required for known played history.
  `[]` verifies zero played sets; missing/null history remains unknown. Preserve server order,
  rematches, grand-final resets, earlier pools, unknown scores and separate byes. Future path
  candidates cannot stand in for actual played sets.
- The private `003_bracket_runner_snapshots.sql` migration is a prerequisite. Completed-history
  fields are additive snapshot data and did not add a separate migration.
- Implementation is intentionally grouped in existing files: `PlayerController.cs`,
  `Models/Players/BracketVictoryPathData.cs`, Dispatcher `Workflows/Players/PlayerOperations.cs`
  and `IPlayerOperations.cs`, `Services/Players/BracketCheckpointStore.cs`, and
  `Handlers/BracketOutboxWorker.cs`. Search for types before assuming each has its own file.

The frontend now uses the Portrait dossier / Blended row **Competitor Path** presentation.
Its latest handoff records real local Start.gg acceptance and a later QA-backed, read-only
public-watch check at Backend `bd9940b` (Lucky: eight played sets, 7–1, first of 26, one bye).
The QA read checked anonymous sharing; it did not independently replay generation or prove
deployed cross-origin cookie/CORS behavior. These are recorded prior results, not tests rerun
for this context refresh.

## Outstanding frontend integration

1. **League scoring backend implemented; frontend cutover remains separate.**
   The batch-seven follow-up adds `GET /api/leagues/{leagueId}/standings`, backend-owned
   per-game best-three policy, atomic publication, explicit baselines/deltas, no-op retries,
   source-change refresh and the repaired Admin PUT/legacy total read. See
   [the implemented contract and private migration](league-scoring.md). The frontend must
   still replace `league-rankings.ts` aggregation with returned scores/ranks/counts/deltas.
   Private migration `004_league_scoring.sql` was applied atomically to QA on December 6
   with refresh disabled for the rollout. Full private-fixture PostgreSQL/HTTPS integration,
   all 14 restored leagues' publication/legacy reads, and PostgreSQL 16.15 compatibility
   passed. Both QA hosts passed readiness at `99e7e06`; the guarded database operator
   published all 14 historical baselines with 147 player/game totals and verified stable
   no-op replay plus public/legacy storage-only readback. Refresh is enabled; the actual
   Dispatcher processed a guarded unchanged-input canary without advancing the baseline.
   Anonymous writes were denied without side effects, and an existing QA Admin's Postman
   session successfully performed the CSRF-protected no-op publication for league `404590`.
   Controlled QA correction/removal remains distinct from the passed local integration
   coverage; see the rollout record before frontend cutover.
2. **Opponent context and prefixes remain pending.** Lookup choices have `prefix`, but saved
   `BracketPlayerCard` has no separate prefix. Future path entries lack authoritative current
   round, potential meeting round and ordered prerequisite opponents. Preserve the interim
   labels “Current round not published” / “Players to beat are not yet confirmed.” Do not
   infer those fields from gamerTags, path-step numbers or arbitrary set references. Additive
   data must survive saved/public snapshots and preserve completed-history semantics.
3. **Feed cooldown support is now present in Frontend.** The reviewed `4b6351d` source
   models `cooldownHours` and tests create/update omission and explicit values. Preserve
   Backend omission semantics and use the effective server value rather than resetting it.
4. **VIP editor implemented; deployment acceptance remains separate.** Frontend has
   `/admin/vip-sources`, session/CSRF access, complete versioned replacement and uncertain-save
   reconciliation. Its public `junesApiUrl` still needs the approved deployment origin and
   browser acceptance. Ordinary-user source requests have a separate pending contract.
   Twitter/X, Instagram and email-with-Excel remain proposals without supported delivery contracts.

The November handoff's blank feeds screen, missing admin/calendar UI and raw preview POST
warnings are no longer current: routes and typed clients exist, and
`UserService.previewStartggProfile` uses `protectedPost`. Preserve existing account flows.
The removed legacy league runner overlay is distinct from the retained player-import page
at `/bracket-runner/imports`.

## Junes integration and rollout

Junes owns its catalog projection, source registry, discovery and broadcast eligibility;
Provider owns the browser account/Admin/CSRF boundary. Junes reads Sengoku catalog data
through a dedicated read-only database role and writes its own schema. Its separately
deployable API/Worker currently reference only `Sengoku.Observability` `1.0.0-rc.1` directly.
Do not register broad Provider/Dispatcher startup just to reuse a library.

- **VIP proxy:** Provider uses server-only `Junes__VipAdmin__BaseUrl` and
  `Junes__VipAdmin__GatewayKey`; Junes receives `X-Junes-Admin-Key`. No browser cookies,
  CSRF or role headers cross that service boundary. Creates use version 0; updates/disable
  send the last accepted version and all required fields. There is no DELETE route. Do not
  retry ambiguous writes automatically. Weekly `gameId` values are Junes game IDs, not Twitch
  category IDs. The Frontend editor is implemented. Junes `57b1938` records real QA proxy
  read/write and gateway-audit acceptance; browser acceptance and source activation remain separate.
- **Content eligibility:** Current Junes code requires fresh provider liveness, an unambiguous
  enabled game and positive tournament/podcast evidence. VIP membership, recurring windows
  or a recognized category alone do not qualify a stream. Reviewed dated programs remain
  repository configuration; the VIP DTO did not gain a program-management capability.
- **Version-specific rollout:** Junes' current record confirms migration 005 and
  `grant-content-eligibility.sql` from DatabaseAssets `1.0.0-rc.3` applied to QA, with both
  hosts verified at `873f71d` on schema 5. Junes Worker polling remains disabled. Later VIP
  acceptance retained one disabled synthetic source at version 4; Backend's later audit
  verification saved that unchanged disabled definition at version 5. These supersede the
  deployment-time empty-registry count. Do not enable polling or real sources from these checks.
- **Human VIP audit:** Junes verified four persisted versions attributed to gateway
  `sengoku-backend`; that does not identify the human administrator. Its latest handoff
  requested retained export of Provider's accepted `VipSourceSaved` record. Backend
  `45034ae` was deployed on both QA hosts for its December 6 verification, which matched one retained
  human event to the new version-5 gateway audit, with 401/400/409 negative checks and
  polling still disabled. See the [audit contract and QA evidence](vip-admin-integration.md#human-audit-export-follow-up).
- **Media transfer remains in shadow:** `socials`, `viewership` and `matcherino_slug` are the
  approved legacy columns for a staged transfer. `LegendQueryService` still selects
  `tlink.viewership`; Junes identifies `event_feed_matching_editions`, `event_feed_upcoming`
  and `event_feed_upcoming_v2` as additional database consumers. The intended reader contract
  is `junes.bracket_media_compat`, joined by `tournament_link_id`, with narrowly scoped grants.
  Preserve API response fields and migrate/test all readers and writers before switching phase.
  A phase-only flip would leave the shadow importer blocking ordinary bracket intake.
  Coordinate trigger replacement, parity, stale-writer rejection and new immutable library
  versions; dropping columns is a later reviewed migration using `RESTRICT`, not `CASCADE`.

Source-specific rollout records outrank older paragraphs that still say the proxy is pending,
Junes has no application host, or DatabaseAssets rc.2 is the latest package. Do not rewrite
historical acceptance as evidence for a newer deployment.

## Cross-repository reading order

These links pin the reviewed sibling revisions, so subsequent edits do not silently change
the evidence. Check their newer versions before beginning implementation.

| Repository | Handoff | Use |
| --- | --- | --- |
| Frontend | [Batch-six gap review][fe-gaps] | Implemented feeds/account/league work and remaining deployment checks |
| Frontend | [Live Start.gg and completed history][fe-live] | Accepted history contract, local/QA evidence and its limitations |
| Frontend | [Matchup context][fe-matchups] | Pending prefixes, candidate rounds and prerequisite relationships |
| Frontend | [Batch-seven scoring][fe-scoring] | Proposed scoring policy, persistence/API work and acceptance matrix |
| Junes | [Backend package handoff][ju-packages] | First immutable release and independent consumption evidence |
| Backend | [Standings cutover](frontend-standings-handoff.md) | Delivered API, verified QA rollout and Frontend implementation/acceptance steps |
| Junes | [Foundation][ju-foundation] / [VIP admin][ju-vip] | Ownership, implemented editor, QA gateway acceptance and human-audit follow-up |
| Junes | [Media ownership][ju-media] | Compatibility readers, grants and staged cutover prerequisites |
| Junes | [Content eligibility][ju-content] / [Worker deployment][ju-deployment] | Completed schema-5 rollout; polling and source activation remain disabled |

## Verification for the next change

QA Admin/session checks can use the tracked [Postman-to-CLI handoff](qa-session-handoff.md).
Start its local receiver and ask the user to send the generated Postman request; subsequent
checks use `Invoke-QaSessionCheck` from `scripts/QaSession.psm1`. This replaces desktop
control and ad hoc password/session export for that workflow. The encrypted handoff is
short-lived and removed after use; QA mutations still need task-specific authorization.

For backend behavior changes, build and run the six console harnesses plus isolated
PostgreSQL/HTTPS integration with PowerShell 7.4+ and the pinned SDK:

```powershell
./tests/Run-LocalTests.ps1 -DatabaseRuntime Docker -Configuration Release
```

Without private fixtures, use the solution Release build followed by
`./tests/Run-RegressionTests.ps1 -Configuration Release`, explicitly reporting database
checks skipped. The runner also invokes `Test-LibraryReleaseAutomation.ps1`.
`dotnet test` alone does not execute these console harnesses. The Core Postman collection
is now privately supplied and Git-ignored; edits to that local copy require
`node tests/Test-PostmanCollection.cjs [collection-path]`. Public CI retains the backend
HTTP/security tests and does not require the collection. Package changes need
`scripts/Build-LibraryPackages.ps1` and clean consumer verification. See the linked guides
for arguments and evidence. PR workflows are secret-free; private fixture integration and
publication remain restricted to trusted code. Required repository checks are separate
settings, not guaranteed by workflow YAML.

The initial documentation assessment checked source references, Markdown links and diff
whitespace only. Later runtime and deployment evidence is recorded in the owning feature
documents; prior pass reports remain tied to their recorded revisions.

[fe-gaps]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/813cb9369e3788c8ce1546e0900c14c76c8b961a/docs/backend-handoff-gap-review.md
[fe-live]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/813cb9369e3788c8ce1546e0900c14c76c8b961a/docs/bracket-runner-live-startgg-handoff.md
[fe-matchups]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/813cb9369e3788c8ce1546e0900c14c76c8b961a/docs/bracket-runner-matchup-context-handoff.md
[fe-scoring]: https://github.com/KDotIV/Sengoku-FrontEnd/blob/813cb9369e3788c8ce1546e0900c14c76c8b961a/docs/batch-seven-backend-scoring-handoff.md
[ju-packages]: https://github.com/KDotIV/Sengoku-Junes/blob/c317e34c6879dd61c39cbc82da84f0efdf9b3e52/docs/sengoku-backend-handoff.md
[ju-foundation]: https://github.com/KDotIV/Sengoku-Junes/blob/c317e34c6879dd61c39cbc82da84f0efdf9b3e52/docs/backend-foundation.md
[ju-vip]: https://github.com/KDotIV/Sengoku-Junes/blob/57b193849024e898e1dd2d6ef460f0d434ecc5c8/docs/vip-admin-handoff.md
[ju-media]: https://github.com/KDotIV/Sengoku-Junes/blob/c317e34c6879dd61c39cbc82da84f0efdf9b3e52/docs/metadata-ownership-handoff.md
[ju-content]: https://github.com/KDotIV/Sengoku-Junes/blob/c317e34c6879dd61c39cbc82da84f0efdf9b3e52/docs/content-eligibility.md
[ju-deployment]: https://github.com/KDotIV/Sengoku-Junes/blob/57b193849024e898e1dd2d6ef460f0d434ecc5c8/docs/worker-azure-deployment.md
