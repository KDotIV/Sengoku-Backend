# Reproduce the AUD-03 baseline

Use the private Application Insights Logs view in QA. Select a range covering
December 13, 2026 at 21:10 through December 14 at 00:40 UTC for the
15-minute export buffers. The [baseline](aud-03-capacity.md) uses event
completion in the narrower half-open interval 21:25–00:25. Use the same
bounds across panels. The historical queries were run against aggregate QA
data. The new [pool queries](#backend-pool-windows) await rollout.
Only export the summarized results. Do not display raw requests or operation
packages in the workbook.

## TV health by minute

Run this complete query on `sengoku-alexandria-qa`. For a rolling panel,
replace the two bounds with aligned completed minutes and allow for ingestion
lag. Missing minutes have no implied value. In the historical check this
returned 180 bins and 2,956 reads, including 11 HTTP 503s. Seven lacked
acquisition timing, four failed at acquisition and one of those four was
a confirmed physical timeout. A physical timeout is a subset.

```kusto
let startTime = datetime(2026-12-13T21:25:00Z);
let endTime = datetime(2026-12-14T00:25:00Z);
customEvents
| where timestamp >= startTime - 15m and timestamp < endTime + 15m
| where name == "Sengoku.Operation" and cloud_RoleName == "Sengoku.Junes.Api.QA"
| where tostring(customDimensions.Title) == "Http.Request" and tobool(customDimensions.IsFinal)
| extend D = parse_json(tostring(customDimensions.Data)), E = todatetime(customDimensions.EndTime),
         ms = todouble(customDimensions.DurationMs), op = tostring(customDimensions.OperationId)
| where E >= startTime and E < endTime and tostring(D.Category) startswith "Junes.Read."
| summarize copies=count(), arg_max(timestamp, *) by requestKey = iff(isempty(op), itemId, op)
| extend code=toint(D.HttpStatusCode), acq=todouble(D.PgAcquireMs), stage=tostring(D.PgStage),
         execMs=todouble(D.PgExecuteMs), path=tostring(D.PgOpen), why=tostring(D.ReadFailure)
| summarize Reads=count(), OK=countif(code==200), Quota=countif(code==429), Unavailable=countif(code==503),
    Other5xx=countif(code between (500 .. 599) and code!=503),
    NoPg503=countif(code==503 and isnull(acq)), Checkout503=countif(code==503 and stage=="acquire"),
    PhysicalTimeout=countif(code==503 and path=="physical" and why=="acquire-timeout"),
    P95ms=percentile(ms,95), P99ms=percentile(ms,99), MaxAcquireMs=max(acq),
    TimedExec=countif(stage=="execute" and isnotnull(execMs)),
    ExecP95ms=percentile(iff(stage=="execute",execMs,real(null)),95),
    Weighted=countif(itemCount!=1), Copies=sum(copies-1)
    by Minute=bin(E,1m)
| extend QuotaPct=round(100.0 * Quota / Reads, 2)
| order by Minute asc
```
## Infrastructure metrics

In Azure Monitor Metrics use one-minute resolution in UTC, no dimension
split, and the aggregation below. Keep blanks. Sum the minute totals and
take the largest minute maximum within each interval. For an average-series
peak take the largest minute average. Never average p95 or p99 across bins.

| Resource in Alexandria | Aggregation | Metric identifiers |
| --- | --- | --- |
| PostgreSQL `alexandia-qa` | Total | `connections_succeeded`, `connections_failed` |
| Same server | Maximum | `active_connections`, `cpu_percent`, `memory_percent`, `iops`, `disk_iops_consumed_percentage`, `disk_queue_depth`, `longest_query_time_sec` |
| Same server | Minimum | `cpu_credits_remaining` |
| Shared QA App Service plan | Average and Maximum separately | `CpuPercentage`, `MemoryPercentage`, `HttpQueueLength`, `DiskQueueLength` |
| Each site below | Total | `Requests`, `Http4xx`, `Http5xx`, `CpuTime` |
| Each site below | Average | `MemoryWorkingSet` |

Collect separate site metrics for Provider, Dispatcher, Junes API and
Junes Worker in QA. Use the server parameters `max_connections`,
`superuser_reserved_connections` and `reserved_connections` as a separate
dated observation. At review the combined one-minute request for longest
query and maximum connections was unsupported. Query longest duration alone.
It returned zero populated samples. The panel should show unavailable.

## Reproduce the window comparisons

Use the **common header**, the selected **source** and exactly **one ending**
in a single query, without blank lines between fragments. The final
aggregation is required. The labels overlap. The startup slice starts
at 22:31:52, while the infrastructure comparison uses the entire 22:32
failure minute. `full` covers the three-hour sample. `steady` is the
post-startup interval and includes the opening and later releases.
The static labels only apply to this incident.

### Common header

```kusto
let startTime = datetime(2026-12-13T21:25:00Z);
let endTime = datetime(2026-12-14T00:25:00Z);
let periods = (t:datetime) {
    pack_array("full",
        iff(t < datetime(2026-12-13T22:00:00Z), "early", ""),
        iff(t >= datetime(2026-12-13T21:34:00Z) and t < datetime(2026-12-13T21:35:00Z), "first", ""),
        iff(t >= datetime(2026-12-13T21:57:00Z) and t < datetime(2026-12-13T22:00:00Z), "second", ""),
        iff(t >= datetime(2026-12-13T22:31:52Z) and t < datetime(2026-12-13T22:33:00Z), "startup", ""),
        iff(t >= datetime(2026-12-13T22:33:00Z), "steady", ""),
        iff(t >= datetime(2026-12-14T00:00:00Z), "opening", ""))
};
```

### TV source

Use `sengoku-alexandria-qa` with one of the following four TV endings.

```kusto
customEvents
| where timestamp >= startTime - 15m and timestamp < endTime + 15m
| where name == "Sengoku.Operation" and cloud_RoleName == "Sengoku.Junes.Api.QA"
| where tostring(customDimensions.Title) == "Http.Request" and tobool(customDimensions.IsFinal)
| extend D = parse_json(tostring(customDimensions.Data)), E = todatetime(customDimensions.EndTime),
         ms = todouble(customDimensions.DurationMs), op = tostring(customDimensions.OperationId)
| where E >= startTime and E < endTime and tostring(D.Category) startswith "Junes.Read."
| summarize copies=count(), arg_max(timestamp, *) by requestKey = iff(isempty(op), itemId, op)
| extend code=toint(D.HttpStatusCode), acq=todouble(D.PgAcquireMs), stage=tostring(D.PgStage),
         execMs=todouble(D.PgExecuteMs), path=tostring(D.PgOpen), why=tostring(D.ReadFailure)
```

**TV interval totals and percentiles**

```kusto
| mv-expand Window=periods(E) to typeof(string)
| where isnotempty(Window)
| summarize Reads=count(), OK=countif(code==200), Quota=countif(code==429), Unavailable=countif(code==503),
    Other5xx=countif(code between (500 .. 599) and code!=503), P95ms=percentile(ms,95), P99ms=percentile(ms,99),
    AcquireN=countif(isnotnull(acq)), AcquireP95=percentile(acq,95), AcquireMax=max(acq),
    ExecuteN=countif(stage=="execute" and isnotnull(execMs)), ExecuteP95=percentile(iff(stage=="execute",execMs,real(null)),95),
    ExecuteMax=maxif(execMs,stage=="execute"), FailedExec=countif(stage=="execute" and tostring(D.PgResult)!="ok"),
    Physical=countif(path=="physical"), Reopen=countif(tostring(D.PgReopen)=="attempted"),
    QueueN=countif(isnotnull(D.ReadQueueMs)), Weighted=countif(itemCount!=1), Duplicates=sum(copies-1),
    MissingIds=countif(isempty(op)), Instances=dcount(cloud_RoleInstance),
    LagP95=percentile(datetime_diff("second",ingestion_time(),E),95) by Window
| order by Window asc
```

**TV failures by last reported stage**

```kusto
| where code==429 or code>=500
| summarize N=count(), AcquireN=countif(isnotnull(acq)), MaxAcquireMs=max(acq),
    Executed=countif(stage=="execute"), MaxMs=max(ms), States=countif(isnotempty(tostring(D.PgState)))
    by Minute=bin(E,1m), code, stage, path, why, policy=tostring(D.ReadLimit), retry=tostring(D.PgReopen)
| order by Minute asc
```

**Peak after API deployment**

```kusto
| where E>=datetime(2026-12-13T22:31:52Z)
| summarize Reads=count() by Minute=bin(E,1m)
| summarize Peak=max(Reads), MinutesWithReports=count(), Total=sum(Reads)
```

**Idle evidence after startup**

This uses gaps between public request completions. It cannot measure a
specific pool connector's idle time.

```kusto
| where E>=datetime(2026-12-13T22:33:00Z)
| sort by E asc
| extend sinceLastEndMs=datetime_diff("millisecond", E, prev(E))
| summarize N=count(), PhysicalN=countif(path=="physical"), AcquireMax=max(acq), PgMax=maxif(execMs,stage=="execute"),
    MaxEndGapMs=max(sinceLastEndMs), GapsOver60s=countif(sinceLastEndMs>=60000), Reopen=countif(tostring(D.PgReopen)=="attempted"),
    Nonsuccess=countif(code!=200) by Path=iff(isempty(path),"missing",path)
```

### Backend source

Run separately on `sengoku-alexandria-qa` and `sengoku-dispatcher`.
Use one of the following five Backend endings. Keep the role filter.
Count final statuses once per operation, and include intermediate parts for
dependencies. An operation can have several dependency attempts.
See the [package fields](operation-logging.md#package-contract).

```kusto
customEvents
| where timestamp >= startTime - 15m and timestamp < endTime + 15m
| where name=="Sengoku.Operation" and cloud_RoleName in ("SengokuProvider.API", "SengokuDispatcher.API")
| project stamp=timestamp, Role=cloud_RoleName, Op=tostring(customDimensions.OperationId),
    Part=toint(customDimensions.PartIndex), Final=tobool(customDimensions.IsFinal),
    Title=tostring(customDimensions.Title), E=todatetime(customDimensions.EndTime),
    Stages=tostring(customDimensions.Stages), D=parse_json(tostring(customDimensions.Data)), Weight=itemCount
| where isnotempty(Op)
| summarize arg_max(stamp, *) by Role, Op, Part
```

**Inbound and Session outcomes**

```kusto
| where Final and E>=startTime and E<endTime
| summarize arg_max(stamp, *) by Role, Op
| extend code=toint(D.HttpStatusCode)
| where code between (100 .. 599)
| mv-expand Window=periods(E) to typeof(string)
| where isnotempty(Window)
| summarize Requests=count(), Session=countif(Title endswith ".Session"), Session401=countif(Title endswith ".Session" and code==401),
    Session5xx=countif(Title endswith ".Session" and code>=500), Session429=countif(Title endswith ".Session" and code==429),
    Throttles=countif(code==429), Errors=countif(code>=500), Unavailable=countif(code==503), Weighted=countif(Weight!=1)
    by Role,Window
| order by Window asc
```

**Inbound failures by minute**

`Http.Request` cannot by itself identify the route or caller.

```kusto
| where Final and E>=startTime and E<endTime
| summarize arg_max(stamp, *) by Role, Op
| extend code=toint(D.HttpStatusCode)
| where code >= 500 or code == 429
| summarize N=count() by Role, Minute=bin(E,1m), code, Group=case(Title endswith ".Session","Session",
    Title contains "Readiness" or Title contains "Health","health", Title=="Http.Request","unrouted or middleware","other")
| order by Minute asc
```

**Dependency pressure by interval**

The SQLSTATE counters are presence checks for future instrumentation.
Today [the exporter](../Sengoku.Observability/OperationDiagnostics.cs)
does not attach a SQLSTATE to a PostgreSQL stage.

```kusto
| mv-expand S=parse_json(Stages)
| extend E=todatetime(S.EndTime), Step=tostring(S.Title), Result=tostring(S.Status),
    State=coalesce(tostring(S.Data.SqlState),tostring(S.Data.SQLSTATE)), Code=toint(S.Data.HttpStatusCode),
    Destination=tostring(S.Data.Category), Ms=todouble(S.DurationMs)
| where E>=startTime and E<endTime and Step in ("Dependency.PostgreSQL","Dependency.Http")
| mv-expand Window=periods(E) to typeof(string)
| where isnotempty(Window)
| summarize DB=countif(Step=="Dependency.PostgreSQL"), DBFail=countif(Step=="Dependency.PostgreSQL" and Result!="Succeeded"),
    Timed=countif(Step=="Dependency.PostgreSQL" and isnotnull(Ms)),
    P95ms=percentile(iff(Step=="Dependency.PostgreSQL",Ms,real(null)),95), MaxMs=maxif(Ms,Step=="Dependency.PostgreSQL"),
    PgCodes=countif(Step=="Dependency.PostgreSQL" and isnotempty(State)), TooMany=countif(State=="53300"),
    HTTP=countif(Step=="Dependency.Http"), Throttles=countif(Step=="Dependency.Http" and Code==429),
    Startgg429=countif(Step=="Dependency.Http" and Code==429 and Destination=="Startgg"),
    Remote5xx=countif(Step=="Dependency.Http" and Code>=500)
    by Role,Window
| order by Window asc
```

**Dependency failures by minute**

```kusto
| mv-expand S=parse_json(Stages)
| extend E=todatetime(S.EndTime), Step=tostring(S.Title), Result=tostring(S.Status),
    State=coalesce(tostring(S.Data.SqlState),tostring(S.Data.SQLSTATE)), Code=toint(S.Data.HttpStatusCode),
    Destination=tostring(S.Data.Category), Ms=todouble(S.DurationMs)
| where E>=startTime and E<endTime and Step in ("Dependency.PostgreSQL","Dependency.Http")
| where (Step=="Dependency.PostgreSQL" and Result!="Succeeded") or (Step=="Dependency.Http" and (Code>=500 or Code==429))
| summarize N=count(), DurationMax=max(Ms) by Role, bin(E,1m), Step, Code, Result,
    Service=case(Destination in ("Discord","Dispatcher","Startgg","Other"), Destination, "unknown")
| order by E asc
```

**Outbound destinations and affected operations**

Distinct operation counts use Kusto's approximate cardinality function.

```kusto
| mv-expand S=parse_json(Stages)
| extend E=todatetime(S.EndTime), Step=tostring(S.Title), Result=tostring(S.Status),
    State=coalesce(tostring(S.Data.SqlState),tostring(S.Data.SQLSTATE)), Code=toint(S.Data.HttpStatusCode),
    Destination=tostring(S.Data.Category), Ms=todouble(S.DurationMs)
| where E>=startTime and E<endTime and Step in ("Dependency.PostgreSQL","Dependency.Http")
| where Step=="Dependency.Http"
| summarize Attempts=count(), Throttled=countif(Code==429), AffectedOps=dcountif(Op,Code==429), N5xx=countif(Code>=500)
    by Role, DestinationGroup=iff(Destination in ("Startgg","Discord","Dispatcher","Other"),Destination,"unknown")
```

## Telemetry coverage

Run this standalone query on both Backend Application Insights resources.
The HTTP status population is a subset of the final operations. A null
ingestion timestamp means delay is unknown. Unique final events alone
cannot rule out dropped operations.

```kusto
let startTime = datetime(2026-12-13T21:25:00Z);
let endTime = datetime(2026-12-14T00:25:00Z);
customEvents
| where name=="Sengoku.Operation" and timestamp >= startTime-15m and timestamp < endTime+15m
| where cloud_RoleName in ("SengokuProvider.API", "SengokuDispatcher.API", "Sengoku.Junes.Api.QA", "Junes.Worker.QA")
| extend Op=tostring(customDimensions.OperationId), T=tostring(customDimensions.Title), E=todatetime(customDimensions.EndTime),
    Final=tobool(customDimensions.IsFinal), Part=toint(customDimensions.PartIndex),
    D=parse_json(tostring(customDimensions.Data)), Role=cloud_RoleName
| where Final and E>=startTime and E<endTime
| summarize copies=count(), arg_max(timestamp, *) by Role, Id=iff(isempty(Op),itemId,Op)
| extend code=toint(D.HttpStatusCode)
| summarize FinalN=count(), NoId=countif(isempty(Op)), NoPart=countif(isnull(Part)), Extra=sum(copies-1),
    Weighted=countif(itemCount!=1), MissingWeight=countif(isnull(itemCount)),
    Multi=countif(Part>0), Http=countif(code between(100 .. 599)), NoLag=countif(isnull(ingestion_time())),
    Throttle=countif(code==429), Failure=countif(code>=500), SqlState=countif(isnotempty(tostring(D.PgState)))
    by Role
```

## Backend pool windows

Both queries passed local syntax and type checks with Kusto.Language
12.4.1 against a synthetic `customEvents` schema. They have not been run on
QA. Select at least the last two hours and run each standalone query in
the appropriate Application Insights resource. The two-minute lag buffer
is provisional. Adjust for measured ingestion delay and verify export
coverage. Keep the results private and aggregate.

### Pool occupancy and durations

Run on `sengoku-alexandria-qa` and `sengoku-dispatcher` separately.
Use the [field definitions](operation-logging.md#postgresql-pool-telemetry).
Each row describes one pool window. The stage expansion retains rows with
no durations and the summary returns counters once. A missing window or
gauge stays unavailable. Check low poll counts, unusual window lengths,
unpaired waits, unknown pools, duplicate exports and sampling before
interpreting peaks. A change in `Started` marks a new monitor lifetime.

```kusto
let stopAt = bin(now(), 1m) - 2m;
let startAt = stopAt - 1h;
customEvents
| where timestamp >= startAt - 15m
| where name == "Sengoku.Operation" and cloud_RoleName in ("SengokuProvider.API", "SengokuDispatcher.API")
| where tostring(customDimensions.Title) == "Database.Pool" and tobool(customDimensions.IsFinal)
| project stamp=timestamp, Role=cloud_RoleName, Instance=cloud_RoleInstance, Weight=itemCount,
    Op=tostring(customDimensions.OperationId), E=todatetime(customDimensions.EndTime),
    D=parse_json(tostring(customDimensions.Data)), S=parse_json(tostring(customDimensions.Stages))
| where E >= startAt and E < stopAt and isnotempty(Op)
| summarize Copies=count(), arg_max(stamp, *) by Role, Instance, Op
| extend Pool=tostring(D.Pool), Revision=tostring(D.Revision), Started=unixtime_milliseconds_todatetime(tolong(D.StartedMs))
| extend S=iff(array_length(S) > 0, S, dynamic([{}]))
| mv-apply T=S on (
    extend Label=tostring(T.Title), N=tolong(T.Data.Samples), P95=todouble(T.Data.P95Us)/1000.0, P99=todouble(T.Data.P99Us)/1000.0
    | summarize Checkouts=maxif(N, Label=="Pool.Checkout"), Checkout95ms=maxif(P95, Label=="Pool.Checkout"), Checkout99ms=maxif(P99, Label=="Pool.Checkout"),
        Waits=maxif(N, Label=="Pool.Wait"), Wait95ms=maxif(P95, Label=="Pool.Wait"), Wait99ms=maxif(P99, Label=="Pool.Wait"),
        Creates=maxif(N, Label=="Pool.Create"), Create95ms=maxif(P95, Label=="Pool.Create"), Create99ms=maxif(P99, Label=="Pool.Create"),
        Commands=maxif(N, Label=="Pool.Command"), Command95ms=maxif(P95, Label=="Pool.Command"), Command99ms=maxif(P99, Label=="Pool.Command")
)
| project E, Role, Instance, Revision, Started, Pool, WindowMs=tolong(D.WindowMs), Polls=toint(D.Polls), Copies, Weight,
    Min=tolong(D.Min), Max=tolong(D.Max), Used=tolong(D.Used), Idle=tolong(D.Idle), PeakUsed=tolong(D.PeakUsed),
    Pending=tolong(D.Pending), PeakPending=tolong(D.PeakPending), Unpaired=tolong(D.Unpaired),
    PoolTimeouts=tolong(D.PoolTimeouts), CommandFailures=tolong(D.CommandFailures),
    OpenTimeouts=tolong(D.Timeouts), Cancelled=tolong(D.Cancelled), TooMany53300=tolong(D.TooMany),
    Unavailable57P03=tolong(D.Unavailable), OtherFailures=tolong(D.OtherFailures),
    Checkouts, Checkout95ms, Checkout99ms, Waits, Wait95ms, Wait99ms,
    Creates, Create95ms, Create99ms, Commands, Command95ms, Command99ms
| order by E desc, Role asc, Instance asc, Pool asc
```

### Observed Dispatcher job overlap

On `sengoku-dispatcher`, count concurrent operations with known start
and end times. This computes the peak over the hour for each instance
from start and finish changes, keeping touching intervals separate.
It includes work already active at the left boundary if its final record
has since arrived. The result misses jobs still running, missing exports
and paths without these operation titles. It cannot identify a specific
lease, count nested connections or establish the cause of a wait.
Use shorter UTC intervals to compare with a particular pool window.

```kusto
let stopAt = bin(now(), 1m) - 2m;
let startAt = stopAt - 1h;
let jobs = materialize(
    customEvents
    | where timestamp >= startAt - 15m and cloud_RoleName == "SengokuDispatcher.API"
    | where name == "Sengoku.Operation" and tobool(customDimensions.IsFinal)
    | extend Job=tostring(customDimensions.Title), Op=tostring(customDimensions.OperationId),
        A=todatetime(customDimensions.StartTime), E=todatetime(customDimensions.EndTime)
    | where Job startswith "Schedule." or Job in ("PlayerReceived.Process","EventReceived.Process","LegendReceived.Process",
        "PlayerIntakeOutbox.Cycle","BracketOutbox.Cycle","EventFeeds.Cycle","LeagueScoring.RefreshPending","BracketRunner.RefreshDue")
    | where isnotempty(Op) and A < stopAt and E > startAt and E > A
    | summarize arg_max(timestamp, A, E) by Instance=cloud_RoleInstance, Op
    | project Instance, A=max_of(A, startAt), E=min_of(E, stopAt)
);
union (jobs | project Instance, At=A, Delta=1), (jobs | project Instance, At=E, Delta=-1)
| summarize Change=sum(Delta) by Instance, At
| sort by Instance asc, At asc
| extend Active=row_cumsum(Change, Instance != prev(Instance))
| summarize PeakObservedJobs=max(Active) by Instance
```
