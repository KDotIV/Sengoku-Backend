# Sengoku Backend

Sengoku Backend contains the browser-facing Provider API, the Dispatcher background host,
and shared .NET libraries. Start with the [current context and handoff map](docs/current-context.md)
and [working agreements](AGENTS.md) before making changes. The map distinguishes implemented
contracts from proposed Frontend/Junes work and recorded deployment evidence.

## Table of Contents

- [Prerequisites](#prerequisites)
- [Installation](#installation)
- [Configuration](#configuration)
- [Database Setup](#database-setup)
- [GraphQL Setup](#graphql-setup)
- [Running the API](#running-the-api)
- [Packages](#packages)
- [Contributing](#contributing)

## Prerequisites

- .NET 10 SDK pinned in [global.json](global.json) (`10.0.404`, allowing newer servicing patches in the same feature band)
- PowerShell 7.4 or newer for repository scripts
- PostgreSQL 18 server tools or Docker for the isolated local environment
- [start.gg Developer Account](https://developer.start.gg/)

## Installation

1. Clone the repository:
```bash
git clone https://github.com/KDotIV/Sengoku-Backend.git
cd Sengoku-Backend
```

2. Restore the .NET packages:
```bash
    dotnet restore SengokuProvider.API/SengokuProvider.API.sln
```

## Configuration

Provider and Dispatcher have separate host configuration and credentials. Supply deployment
settings through environment configuration/secret references; keep local settings private.
Use the [deployment guide](.github/DEPLOYMENT.md) for the exact setting names and host flags,
and [account authentication](docs/account-authentication.md) for sessions, CSRF and origins.
The isolated launcher supplies synthetic configuration without inheriting developer secrets.

## Database Setup

Database snapshots and SQL assets are versioned privately in Azure Artifacts, not public Git.
Follow [local database setup](docs/local-database-artifacts.md) to start persistent,
loopback-only Docker PostgreSQL with the Provider and Dispatcher. The repository pins a
verified sanitized QA dataset; automated tests use fresh databases. Do not point local harnesses
at QA or production, or commit imported SQL, configuration or credentials.

The current BracketRunner requires the private snapshot migration in addition to legacy
bracket prerequisites. Configurable feed cooldowns have their own upgrade section.
See [bracket processing](docs/bracket-processing.md), [event feeds](docs/event-feeds.md)
and [coordinated deployment](.github/DEPLOYMENT.md) before a release. Local fixture import
does not apply deployment migrations.

## GraphQL Setup

For grouped Application Insights operation tracking, App Service settings, privacy rules,
and Kusto queries, see [operation logging](docs/operation-logging.md).
Real Start.gg access requires a server-side API token supplied through private configuration.
The ordinary isolated workflow uses synthetic responses. Follow the opt-in live Start.gg
instructions in [local testing](docs/local-testing.md) when real-data acceptance is required;
do not add tokens to tracked files or browser requests.

## Running the API

After the [private artifact setup](docs/local-database-artifacts.md), start the isolated
hosts/database; the launcher downloads and caches the pinned dataset automatically:

```powershell
pwsh ./scripts/Start-LocalEnvironment.ps1
```

Provider is available at `https://localhost:7028`; Dispatcher uses the test-only internal
boundary at `http://127.0.0.1:7081`. The default environment uses synthetic external
transports. See the local guide for HTTPS/browser proxy setup and the separately opt-in
live Start.gg mode. Ctrl+C stops the hosts; `scripts/LocalDatabase.ps1 -Action Stop` stops
the database while preserving its volume.

## Packages

The three shared libraries publish to a private feed independently of application artifacts.
See [consumer requirements](docs/library-packages.md) and
[release operations](docs/library-package-release.md). Automatic publication follows both
verified Backend deployments; it does not upgrade Junes or other consumer pins.

## Contributing

For current contracts, use [accounts](docs/account-authentication.md),
[registration and BracketRunner](docs/registration-bracket-runner-integration.md),
[VIP administration](docs/vip-admin-integration.md), and
[private library release operations](docs/library-package-release.md).

The current maintainer workflow uses `master` directly; see [working agreements](AGENTS.md).
External contributors should use the fork-and-PR workflow below:

1. Fork the repository.
2. Create a new branch (git checkout -b feature-branch).
3. Make your changes and commit them (git commit -m 'Add some feature').
4. Push to the branch (git push origin feature-branch).
5. Create a new Pull Request.
6. Please note that any addition or merge of code to the original source must be approved by the original creators (anyone employed by Flow Theory).
