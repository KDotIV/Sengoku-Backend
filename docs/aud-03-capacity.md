# AUD-03 QA infrastructure baseline

**The observed traffic was below the 600-browser model. Hosted capacity remains open.**
The peak across 180 one-minute bins was 49 public TV reads. At the observed guide cadence, 600
visible browsers would generate about 1,620–10,860 reads per minute in steady
use. The active browser count during this baseline is unknown.

The immediate Backend priority is to measure actual pool demand before setting
a combined limit. Each Backend host allows its main pool to grow to 100
connections. The whole QA database has 35 ordinary slots. No change to pool
sizes, compute, quotas or traffic was part of this assessment.

## Evidence and scope

QA, December 13, 2026 at 21:25 through December 14 at 00:25 UTC, end exclusive.
This is 4:25–7:25 PM Eastern on December 13. Use the [reproduction queries](aud-03-queries.md)
for the historical interval. Subsets overlap. Never sum across rows.
The earlier 20:59 opening throttles and 21:02 failures fall outside the sample.

- Junes confirmed API `a90e595` and Worker `bcdea58` at the first cluster,
  `41960c1` at the second, then Worker `85aeb82` at 22:03:31, API
  [`6000d3a`](https://github.com/KDotIV/Sengoku-Junes/blob/c361f8e/docs/watch-guide-request-limits.md#client-attribution-and-connection-setup)
  at 22:31:52 and Worker `3ba6e7b` at 23:10:10. The startup interval can
  include draining requests. Distinct role instances over time do not
  measure simultaneously running replicas.
- Backend started on `faa694b`. [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49165704187)
  and [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49165704189)
  completed readiness checks on `d73b3ac` at 21:30:05. The next
  [Dispatcher](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49175033101)
  and [Provider](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49175033023)
  checks passed on `5647d74` by 22:58:12. The [014 capture](https://github.com/KDotIV/Sengoku-Backend/actions/runs/49175733933/job/151278162360)
  ran at 23:03–23:04. PR #32 deployed after this window. The deployment
  timestamps cannot establish the revision of each request during a switch.
- Frontend confirmed paced reads (`c070d1c`), exclusive slots (`7d348c9`),
  background backoff (`7c1b10e`) and later timeline and branding builds.
  Open browsers can retain earlier code. Frontend reported no browser SDK
  at `06e2141`. There is no measured simultaneous audience or reliable
  reconstruction from request volume, addresses or sessions.

## What happened on the guide

Use the final HTTP result for each Junes public TV read across all games.
All 11 failures were guide 503s. No public TV 429 or other 5xx was observed.
The interval percentiles below are in milliseconds and rounded.

| UTC window | Reads | HTTP 200 | 503 | HTTP p95 / p99 | Acquisition max | Timed executions | Execution p95 / max |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Full three hours | 2,956 | 2,945 | 11 | 84 / 641 | 6,716 | 2,945 | 49 / 701 |
| 21:25–22:00 | 739 | 729 | 10 | 250 / 2,066 | 6,716 | 729 | 51 / 582 |
| 21:34–21:35 | 31 | 28 | 3 | 4,633 / 6,763 | 6,716 | 28 | 15 / 26 |
| 21:57–22:00 | 82 | 75 | 7 | 2,066 / 6,547 | 6,536 | 75 | 21 / 48 |
| 22:31:52–22:33 startup | 11 | 10 | 1 | 5,737 / 5,737 | 4,282 | 10 | 701 / 701 |
| 22:33–00:25 after startup | 1,749 | 1,749 | 0 | 72 / 171 | 460 | 1,749 | 51 / 484 |
| 00:00–00:25 TNS opening, all games | 518 | 518 | 0 | 73 / 178 | 168 | 518 | 58 / 250 |

**Three earlier checkout failures.** At 21:34 one failed acquisition took
6,716 ms. Two more took 6,152 and 6,536 ms at 21:58. Their telemetry cannot
separate pool contention from opening a new connection. Seven other failed
reads had no PostgreSQL timing. The old queue deadline is plausible for those
seven, but the individual causes remain unknown.

**One confirmed cold failure.** At 22:32:10 UTC two sequential physical
connection attempts exhausted 4,282 ms before any SQL ran. Junes reported
`acquire-timeout`, `physical`, retry attempted, `ReadLimit=None` and no
SQLSTATE. Zero server-reported failed connections in this minute
does not resolve the physical setup delay.

**Idle behavior is unmeasured.** After startup, 28 successful reads reported
a physical open. The other 1,721 reported an unknown checkout path. The longest gap
between observed public completions was 52.021 seconds. No gap establishes
how long an individual connection sat idle or whether it was pruned. An
approved idle-reopen test must measure the actual idle period and pool state.

Junes reports only the last attempted read. A single storage caller can
serve multiple waiting requests. `PgExecuteMs` includes client-side transfer
and release. Count it only at `PgStage=execute`. A failed acquisition's zero
is excluded. The early exporter lacks cause fields. Queue timing only
appears on expiry, so ordinary queue delay remains unknown.

## Shared infrastructure

Azure Monitor one-minute buckets, UTC. Session peaks cover the whole server.
The **margin** is 35 minus the reported peak, a conservative planning comparison
that charges every reported session to the ordinary budget. The metric does
not split reserved users, catch every sub-minute spike or show free slots
inside any process pool. Exact historical free slots are unavailable.

| UTC minutes | Peak sessions | Margin | Successful / failed connections | DB CPU / memory peak % | Plan CPU / memory peak % |
| --- | ---: | ---: | ---: | ---: | ---: |
| Full three hours | 32 | 3 | 1,120 / 8 | 22.9 / 70.7 | 100 / 94 |
| 21:34 | 25 | 10 | 5 / 0 | 13.3 / 63.7 | 29 / 81 |
| 21:57 | 23 | 12 | 6 / 0 | 12.1 / 65.6 | 11 / 83 |
| 21:58 | 26 | 9 | 6 / 0 | 9.7 / 67.2 | 22 / 81 |
| 21:59 | 25 | 10 | 15 / 0 | 11.9 / 66.3 | 39 / 80 |
| 22:32, entire failure minute | 15 | 20 | 8 / 0 | 9.7 / 61.8 | 57 / 91 |
| 22:33–00:25 | 28 | 7 | 663 / 5 | 22.9 / 70.7 | 100 / 94 |
| 00:00–00:25 | 21 | 14 | 131 / 2 | 21.8 / 66.7 | 99 / 93 |

- **Database.** PostgreSQL 16 B1ms peaked at 32 sessions at 21:31.
  The eight single failed connections fell at 21:43, 22:06, 22:29,
  22:52, 23:15, 23:38, 00:01 and 00:23. The roughly 23-minute spacing
  warrants investigation. No caller or error class was available. None
  coincided with a failing TV minute. The IOPS peak was 70, at most 25%
  of the reported disk IOPS budget. Credit minima were 288 in 158 of 180
  buckets. Disk queue depth was zero in 164 reported buckets. Keep gaps
  unknown. Database activity collection was off at review and the longest
  query series returned no samples.
- **App Service.** Both Backend hosts and both Junes services share the
  single-worker B1 plan. Nine minute maxima reached
  100% CPU. Peak minute-average CPU was 94.2% at 22:58, during the second
  Backend rollout. Peak minute-average memory was 93%. The minute maximum
  HTTP queue was zero throughout. This says nothing about the Junes
  application queue. No 100% minute contained a guide failure. The plan
  and database peaks are shared signals and cannot identify the caller.

## Separate service boundaries

| Source, full interval | Result | What the dashboard should count |
| --- | --- | --- |
| Provider final HTTP operations | 71, seven 503s at 21:29, zero 429s | All 16 Session responses were 401. No Session 429 or 5xx. Treat the other failures as unclassified middleware requests. |
| Dispatcher final HTTP operations | 52, one 503 at 22:57, zero 429s | Keep separate from upstream failures. Both hosts' observed 503s fall within their deployment jobs. |
| Provider outbound HTTP stages | 12 to Dispatcher, two 503s at 21:29 | Dependency attempts may belong to an already counted request. |
| Dispatcher outbound HTTP stages | 400 Start.gg 429s in 4,837 attempts (8.27%), about 317 affected operations | Attempts include retries. Of these throttles, 28 fell in 21:57–22:00. This does not establish a failed job or TV throttling. |
| Provider PostgreSQL stages | 18, p95 491 ms, max 491 ms | Zero reported failures. No Provider DB stage rows in the three narrower incident windows. |
| Dispatcher PostgreSQL stages | 47,519, p95 11.6 ms, max 1,012 ms | Zero reported failures. At 21:34, 21:57–22:00 and startup, p95 was 10.9, 9.7 and 239.5 ms over 1,117, 1,388 and 93 stages respectively. |

Azure site-level requests / 5xx were Provider 85 / 9, Dispatcher 31 / 3,
Junes API 3,419 / 16 and Worker 656 / 41. The site and application series
have different coverage and minute placement. For example, the Junes API
site reports a 5xx at 22:34 while the timed startup failure ended at 22:32.
The Worker role emitted only 37 final operation events and no HTTP status
rows. Reconcile platform requests, probes, restarts and missing exports
before assigning Worker failures or counting extra viewer incidents.
Do not add platform totals to application totals.

[Backend diagnostics](../Sengoku.Observability/OperationDiagnostics.cs)
record aggregate dependency durations. They do not identify an individual
pool, SQLSTATE, checkout wait, physical connect or server execution time.
A missing 53300 field is inconclusive. Operation logs had no duplicate
final markers or weighted samples in the reviewed finals. Ingestion time
was unavailable. Missing records and transport loss remain possible.
The subsequent local PostgreSQL test reproduced a failed command with
unset activity status and a separate driver error marker. Older
`Dependency.PostgreSQL` counts can understate failures. The correction
applies only to new exports after deployment.

## Connection budget

The read-only configuration review at 00:52–01:01 UTC on December 14
found one running instance per service. PostgreSQL
reported 50 maximum connections, 10 superuser reserved and 5 other reserved.
Keep those 15 outside the 35 ordinary slots. No per-pool occupancy history
was available. Configuration was checked after the historical window.

| Pool or client | Observed setting or code path | Planning consequence |
| --- | --- | --- |
| Junes API and Worker | Junes confirmed 4 for API and two Worker pools of 3 each | Allow 10 total in steady state. The four-slot API pool also serves other callers. |
| Provider and Dispatcher main pools | Each explicitly configured for minimum 10, maximum 100, 15-second connect timeout and no application name | The configured minimum alone cannot establish occupancy. Either maximum exceeds the proposed combined 12. |
| BracketRunner and league scoring | [Both hosts register](../SengokuProvider.API/ProviderApplication.cs) [independent lazy data sources](../SengokuDispatcher.Library/Configurations/DispatcherConfiguration.cs). The same settings yield 10/10 and 5/5 min/max per host when instantiated. | A main pool cap alone cannot control the total. Check actual initialization and demand. |
| Other consumers | [Scheduler](../SengokuProvider.Library/Services/Common/PostgresRequestScheduler.cs) can create a separate non-enlisted pool if enabled. A conditional customer data source may target a different server. | Scheduler enablement was not confirmed by the reviewed setting. Count only sources confirmed to hit this database. Include operator, migration, snapshot and restart overlap. |

Dispatcher reported Service Bus, scheduling and Discord enabled. Intake,
feed deliveries and outbox work can overlap. [Provider readiness](../SengokuProvider.API/ProviderReadiness.cs)
keeps a checkout during the call to [Dispatcher readiness](../SengokuDispatcher.Library/Services/Diagnostics/DispatcherReadiness.cs).
[Bracket outbox work](../SengokuDispatcher.Library/Handlers/BracketOutboxWorker.cs)
can retain a checkout while nested work runs. Test small caps with these
paths before rollout. No evidence attributes a guide incident to them.

**Proposed budget, pending measurement.** Junes 10 + Backend 12 + other
clients 8 + safety margin 5 = 35. Twelve is a target across both Backend
hosts and all their pools. With 30 ordinary slots occupied, a
second four-slot API during restart would leave one slot before any
Backend overlap. Reducing every pool to a fixed number without checking
nested work risks starving readiness and workers. Instrument before
tuning, keep the API at four and avoid simultaneous restarts during a pilot.

## Backend P0 implementation

The [opt-in monitor](operation-logging.md#postgresql-pool-telemetry) adds
bounded pool windows on Provider and Dispatcher. Local tests exercise
the actual driver, a one-connection pool, cancellation, reuse, failed
commands, implicit Dapper commands and the exporter with local ingestion.
The [pool and job queries](aud-03-queries.md#backend-pool-windows) await
hosted validation. Neither host was enabled or resized as part of this change.

Before agreeing on limits, verify an ordinary interval, active scheduled
work, a cold or idle opening and a restart. Reconcile the pools actually
present on each instance with the shared server. Investigate unknown
labels and missing windows. Timed checkouts cover explicit opens and
successful physical creation has a separate distribution. Pool-wide
metrics cannot attribute every failed handshake or infer the number
of simultaneous sessions from overlapping jobs.

## Azure workbook priorities

Begin with the [minute query and resource metrics](aud-03-queries.md).
Use separate panels for audience, public demand, app operations and platform
pressure. Every panel needs resource, environment, revision or deployment
overlay, UTC range, interval, last sample, expected coverage and freshness.
Show a missing or stale source as unavailable and incomplete coverage as
partial. A healthy queue metric cannot stand in for an application queue.

| Priority and owner | Available today | Missing evidence and acceptance |
| --- | --- | --- |
| P0 · Backend | Final inbound statuses, Session outcomes, outbound category, dependency timings. Pool telemetry implemented locally. | Verify pool coverage, wait and timeout classes, checkout and command duration, physical setup, deployment and job overlap on QA. Reconcile every pool before setting limits. |
| P0 · Junes | TV requests, quota, some acquisition and execution timing, failure cause on the new revision | Measure queue delay and depth on successes and failures, leaders versus followers, batch size and shared storage calls, checkout attempt and recovery outcome, pool occupancy, cold/idle state and guide freshness. Preserve unknown paths. |
| P0 · Operations | PG sessions, attempts, CPU, memory, credits, I/O and plan/site counters | Add client class and pool attribution, historical reserve use, wait events, sampled query duration, deployments and alert state. Reconcile missing Worker HTTP events with site 5xx. Verify sampling, ingestion lag, dropped exports, cost and access. Never send raw SQL or credential-bearing pool tags. |
| P0 · Frontend and Junes | Two distinct external paths verified once. Existing playback spot checks. | Frontend should count consenting visible browsers across tabs and separately report actual player state per channel. Junes should count admitted external addresses per instance over five complete minutes. Never sum instances as unique viewers. Keep raw IPs, accounts and browser IDs out of this workbook. Do not query PostgreSQL per heartbeat. |

At review, the Alexandria resource group returned zero Azure Monitor
metric alerts, scheduled query rules and workbooks, and one action group.
Other scopes and private workbooks were not established. Verify recipient,
backup and delivery before relying on alerts. Review every 503, repeated
quota rejection, connection pressure, stale data and reporting failure.
An alert rule, threshold and action group test still require operator review.
The browser trial also needs privacy, retention and spend decisions.

## What closes the capacity question

At 600 visible browsers with `g` active channel rows, the current estimate
is `600 × (g/30 + 1/120 + g/300)` GET/s. That gives 27/s at one row and
181/s at eight before starts, expiry, retries and transitions. The weekly
interval can change. Three full eight-row openings can demand 75 guide-family
reads in a minute behind one address against an allowance of 60. The public
100/min and 20/s policies also apply. The earlier [isolated 600-peer run](https://github.com/KDotIV/Sengoku-Junes/blob/c361f8e/docs/watch-guide-request-limits.md#december-13-traffic-response)
completed 42,960 requests. That exercise did not cover hosted ingress,
real devices, media playback or shared venue Wi-Fi.

1. **Before traffic**, agree with Frontend, Junes and operations on an
   approved off-pilot UTC window, known simultaneous browser count, split
   by network, target latency/freshness, operator, abort contact and rollback
   owner. Establish healthy telemetry and a connection margin first.
2. **Exercise progressively** from a small known group toward 600 with
   independent addresses and a separate venue scenario. Compare staggered
   refreshes with synchronized starts, verified cold and idle starts,
   reconnects, eight-row schedules and program changes. Record offered
   versus admitted reads, coalescing, playback and network counts separately.
3. **Proposed stops for approval** include an unexpected 503, repeated
   unintended 429s, a connection refusal, loss of the agreed margin or
   telemetry, stale guides or a protected owner violation. The test operator
   stops new traffic, service owners verify recovery and the designated
   release owner reverts any approved test change. Verify ordinary browsing,
   playback and worker health before resuming.
4. **Return the receipt** with actual concurrency, per-instance and
   per-window results, errors, saturation, recovery and gaps. No hosted
   load, fault injection, new collection or configuration change occurred
   in this assessment.
