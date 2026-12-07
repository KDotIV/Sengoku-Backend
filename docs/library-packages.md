# Sengoku private libraries

Coordinated first prerelease: **1.0.0-rc.1**, .NET SDK **10.0.404**, target **net10.0**.
These are opt-in libraries, not application deployment artifacts. Every consumer must
reference `Microsoft.AspNetCore.App` and have the .NET 10 ASP.NET Core shared runtime
available (including worker applications).

| Package | Internal dependency | Intended boundary |
| --- | --- | --- |
| `Sengoku.Observability` | None | Operation logging contracts and explicit logging configuration. |
| `SengokuProvider.Library` | `Sengoku.Observability` | Existing models and selected Provider leaf services. |
| `SengokuDispatcher.Library` | `SengokuProvider.Library` | Selected Dispatcher services; also carries Discord, Service Bus, Sheets, SendGrid and spreadsheet dependencies. |

Choose only needed packages. Junes should not add Dispatcher just to obtain a query or
scheduler. The attendance feed query is not a broadcast catalog API; retain Junes's
catalog adapter boundary. Packaging does not implement stream discovery or scheduling.

## Minimal host registration

League scoring consumers can register `ILeagueScoringService` with a DI-owned, bounded
`NpgsqlDataSource` and `LeagueScoringService`; no background host is needed for reads.
The authoritative read and repaired legacy result query require private migration 004.
The existing two-argument `LegendIntakeService` constructor remains available for other
capabilities; scoring updates require its `ILeagueScoringService` dependency. See
[league scoring](league-scoring.md) for runtime grants, publication and rollout semantics.

Do **not** call `AddDispatcher` or `AddEventFeeds` just to reuse one capability. Those
extensions configure whole applications and may start workers. A package reference
alone starts nothing. The executable examples under
[`tests/PackageConsumers`](https://github.com/KDotIV/Sengoku-Backend/tree/master/tests/PackageConsumers)
are copied outside the source tree and restored as NuGet consumers in verification.

For operation logging without automatic Azure export/diagnostics, explicitly register
`OperationDataPolicy`, your `IOperationSink`, and `OperationLogger`. The Provider
fixture uses an in-memory sink and verifies that an operation completes. Production
may opt into `AddOperationLogging`; its diagnostics hosted service and Azure exporter
then need the host's explicit configuration and deployment verification.

The VIP administration feature includes accepted-save audit export. `AddJunesVipAdmin`
registers the policy, `IOperationSink` (Azure by default) and `OperationLogger` dependencies
without enabling hosted diagnostics or general log capture. It preserves a previously
registered custom policy/sink. Configure the audit destination explicitly; without an
Application Insights connection the default sink is disabled. Direct `VipAdminService`
construction now requires `OperationLogger`. Register any custom policy or full
`AddOperationLogging` configuration before the VIP extension. See the
[VIP audit contract](vip-admin-integration.md#human-audit-export-follow-up).

The Provider fixture registers `IntakeValidator`, one process-wide `RequestThrottler`,
`ICommonDatabaseService`, a DI-owned `GraphQLHttpClient`/`HttpClient`, and scoped
`IEventQueryService` using `EventQueryService`. The selected constructor requires the
catalog connection string and those dependencies. Configure a dedicated catalog
database credential and Start.gg transport only for operations that need them; never
copy API appsettings into a consuming application. The fixture's rejecting HTTP
handler and unreachable local database prove startup itself requires no external call.
It validates construction/startup, not a real catalog read or Junes schema compatibility.

The Dispatcher fixture explicitly registers `IEventFeedStore` as `EventFeedStore`,
with a catalog connection string and `IDataProtectionProvider`. It never starts
delivery, Discord, queue, calendar or intake workers. Its ephemeral protection provider
is **test-only** and performs no destination writes. Any real use of encrypted
destinations must preserve Sengoku's configured application identity and persistent
Azure key ring; package publication does not change that configuration. Register no
destination store in Junes unless that capability is actually required.

All host-owned services and HTTP clients are disposed with the host/scopes. Store
methods retain their existing connection pooling/disposal, authorization and private
SQL prerequisites. The consumer tests deliberately do not invoke database or network
methods. Existing full regression/PostgreSQL/HTTP tests cover Backend behavior.

## Feed and unattended access

Private project-scoped feed:
`https://pkgs.dev.azure.com/BattleLedger/Sengoku/_packaging/sengoku-private/nuget/v3/index.json`.
The Entra reader `sengoku_admin` is a machine identity with Feed Reader permission,
not the application admin role or PostgreSQL login. The separate
`sengoku-packages-publisher` has Contributor permission. Resource identifiers and
exact trust subjects are recorded in `docs/library-package-release.md`.

Use the credential-free `NuGet.Config` already present in Sengoku-Junes. Map
`Sengoku*` exclusively to the private source and other packages to NuGet.org. Pin the
selected version, commit the executable project's `packages.lock.json`, and run
`dotnet restore --locked-mode`. The package dependency graph is coordinated at this
release version; locks prevent a later transitive version from silently changing it.

On a trusted GitHub job, exchange the exact repository/branch OIDC identity with Entra,
request scope `https://app.vssps.visualstudio.com/.default`, and give the short-lived
token to Azure Artifacts Credential Provider **2.0.5** using the in-memory
`ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS` JSON for this exact endpoint.
Disable session/MSAL token caches. No human PAT, client password, or NuGet credential
file is needed. Credentials are masked and cleared before runtime execution.

Build-time feed credentials never belong in Junes deployment output or browser code.
Consumers must start without them. Existing downloads cannot be revoked by removing
feed access; negative tests require fresh tokens and isolated caches.

## Local package verification

```powershell
pwsh ./scripts/Build-LibraryPackages.ps1 -Version 1.0.0-rc.1 -OutputDirectory artifacts/nuget-review
```

Use a new output directory each time. Packing is limited to the three named libraries.
The validator permits only each library assembly, README, NuGet manifest and standard
package metadata; host settings, private SQL, fixtures, symbols and source are rejected.
It verifies framework/dependency versions, restores Provider and Dispatcher separately
into fresh temporary directories/caches without project references, repeats locked
restore, publishes, and starts both deployed fixtures with feed credentials removed.
It records SHA-256 checksums, dependency manifests and lock files under `evidence/`.
Generated packages stay in ignored `artifacts/`; do not upload them as public GitHub
Actions artifacts. The private feed is their artifact repository.

See [release operations](https://github.com/KDotIV/Sengoku-Backend/blob/master/docs/library-package-release.md)
for the independent workflow and required live access acceptance. Local packaging
success alone does not prove federation, reader restore, or deployment compatibility.
