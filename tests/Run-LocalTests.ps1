param(
    [ValidateSet('Auto','Native','Docker')][string] $DatabaseRuntime = 'Docker',
    [string] $PostgresBin,
    [string] $DatabaseSettings,
    [string] $LiveStartggSettings,
    [string] $ArtifactPath,
    [string] $LockPath,
    [ValidateSet('Debug','Release')][string] $Configuration = 'Debug',
    [switch] $Serve,
    [switch] $Snapshot,
    [switch] $NoBuild,
    [string] $JunesOperatorConnection,
    [switch] $TestLiveNetworks
)
$ErrorActionPreference = 'Stop'
if ($TestLiveNetworks -and !$JunesOperatorConnection) {
    throw 'A disposable Junes operator connection is required to rehearse live network reads.'
}
if ($PSBoundParameters.ContainsKey('JunesOperatorConnection')) {
    if (!$Serve -or $Snapshot -or $DatabaseSettings -or $DatabaseRuntime -ne 'Docker' -or $LiveStartggSettings) {
        throw 'The local Junes operator exercise requires -Serve, a disposable Docker database and synthetic Start.gg.'
    }
    $JunesOperatorConnection = (Resolve-Path -LiteralPath $JunesOperatorConnection).Path
}
if ($Snapshot -and (!$Serve -or !$DatabaseSettings)) { throw 'Snapshot mode requires -Serve and settings from LocalDatabase.ps1. Regression tests require a fresh database.' }
if ($DatabaseSettings) {
    $DatabaseSettings = (Resolve-Path -LiteralPath $DatabaseSettings).Path
    $suppliedSettings = Get-Content -LiteralPath $DatabaseSettings -Raw | ConvertFrom-Json
    if ($suppliedSettings.LocalDatabaseSnapshot -and !$Snapshot) { throw 'Persistent snapshot settings cannot be used for deterministic tests. Use Start-LocalEnvironment.ps1 or a fresh test database.' }
    if ($Snapshot -and !$suppliedSettings.LocalDatabaseSnapshot) { throw 'Snapshot provenance is missing. Start the database with LocalDatabase.ps1.' }
}
if ($LiveStartggSettings) {
    if (!$Serve) { throw 'Live Start.gg is an explicit serve-only mode; regression/integration suites remain isolated.' }
    $LiveStartggSettings = (Resolve-Path -LiteralPath $LiveStartggSettings).Path
}
$repo = (Resolve-Path "$PSScriptRoot/..").Path
Push-Location $repo
$ownedCluster = $null
$container = $null
$oldPgPassword = $env:PGPASSWORD
$oldDockerPassword = $env:POSTGRES_PASSWORD
function Invoke-PgControl([string[]] $ControlArguments, [string] $LogPrefix) {
    # Avoid a native PowerShell pipeline inheriting the daemon's output handles on Windows.
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = (Get-Command (Join-Path $PostgresBin 'pg_ctl')).Source
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    foreach ($argument in $ControlArguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(60000)) { throw 'PostgreSQL control command timed out.' }
        if ($process.ExitCode -ne 0) { throw "PostgreSQL control command failed. Inspect $LogPrefix" }
    } finally { $process.Dispose() }
}
try {
    if (!$Snapshot) {
        $required = @('database/schema/local-baseline.sql','database/schema/local-seed.sql','database/schema/event-feed-calendar-current.sql',
            'database/schema/event-feed-tables-before.sql','database/schema/event-feed-functions-before.sql',
            'database/migrations/001_bracket_processing.sql','database/migrations/002_bracket_matchup_keys.sql',
            'database/migrations/003_bracket_runner_snapshots.sql','database/migrations/004_league_scoring.sql',
            'database/migrations/005_CatalogIntegrity.sql','database/migrations/006_PlayerIntakeOutbox.sql',
            'database/migrations/007_RequestScheduler.sql',
            'database/migrations/20261006_user_startgg_profile.sql','database/migrations/20261009_user_authentication.sql',
            'database/migrations/20261010_registration_bracket_e2e.sql','database/migrations/20261020_shared_event_feeds.sql')
        if ($ArtifactPath -or $LockPath -or @($required | Where-Object { !(Test-Path -LiteralPath $_) }).Count) {
            $artifactArguments = @{}
            if ($ArtifactPath) { $artifactArguments.ArtifactPath = $ArtifactPath }
            if ($LockPath) { $artifactArguments.LockPath = $LockPath }
            $artifact = & "$repo/scripts/Sync-LocalDatabaseArtifact.ps1" @artifactArguments
            Write-Host "Private SQL assets available from database artifact $($artifact.Manifest.packageVersion)."
        }
        foreach ($file in $required) {
            if (!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-Item -LiteralPath $file).Length -eq 0) {
                throw "The private SQL asset $file is missing or empty. See docs/local-database-artifacts.md."
            }
        }
    }
    $run = Join-Path $repo ('.local-e2e/run-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $run -Force | Out-Null
    if (!$DatabaseSettings) {
        if (!$PostgresBin) {
            $initdb = Get-Command initdb -ErrorAction SilentlyContinue
            if ($initdb) { $PostgresBin = Split-Path $initdb.Source }
            elseif ($IsWindows) {
                $installation = Get-ChildItem 'C:/Program Files/PostgreSQL' -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
                if ($installation) { $PostgresBin = Join-Path $installation.FullName 'bin' }
            }
        }
        if ($DatabaseRuntime -eq 'Auto') { $DatabaseRuntime = if ($PostgresBin) { 'Native' } else { 'Docker' } }
        $password = [Convert]::ToHexString([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
        if ($DatabaseRuntime -eq 'Docker') {
            if (!(Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Install PostgreSQL 18 or Docker, or supply -PostgresBin.' }
            $container = 'sengoku-local-' + [Guid]::NewGuid().ToString('N')
            $env:POSTGRES_PASSWORD = $password
            docker run --rm --detach --name $container --publish '127.0.0.1::5432' -e POSTGRES_DB=sengoku_local -e POSTGRES_USER=sengoku_local -e POSTGRES_PASSWORD postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328 | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Unable to start the disposable PostgreSQL container.' }
            $mapping = docker port $container 5432/tcp
            $port = [int]($mapping.Split(':')[-1])
            $ready = $false
            for ($i=0; $i -lt 30; $i++) {
                docker exec $container pg_isready -h 127.0.0.1 -U sengoku_local -d sengoku_local 2>&1 | Out-Null
                if ($LASTEXITCODE -eq 0) { $ready=$true; break }
                Start-Sleep -Seconds 1
            }
            if (!$ready) { throw 'Local PostgreSQL did not become ready.' }
        }
        else {
            if (!$PostgresBin -or !(Test-Path (Join-Path $PostgresBin 'initdb.exe')) -and !(Test-Path (Join-Path $PostgresBin 'initdb'))) { throw 'PostgreSQL server tools are required.' }
            $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
            $listener.Start(); $port = $listener.LocalEndpoint.Port; $listener.Stop()
            $cluster = Join-Path $run 'postgres'
            $passwordFile = Join-Path $run 'postgres-password.txt'
            [IO.File]::WriteAllText($passwordFile, $password)
            & (Join-Path $PostgresBin 'initdb') -D $cluster -U sengoku_local --auth=scram-sha-256 --pwfile=$passwordFile --encoding=UTF8 --locale=C --no-instructions *> (Join-Path $run 'initdb.log')
            if ($LASTEXITCODE -ne 0) { throw "initdb failed. Inspect $run/initdb.log" }
            $ownedCluster = $cluster
            Invoke-PgControl @('-D',$cluster,'-l',(Join-Path $run 'postgres.log'),'-o',"-h 127.0.0.1 -p $port",'-w','start') (Join-Path $run 'postgres.log')
            $env:PGPASSWORD = $password
            & (Join-Path $PostgresBin 'createdb') -h 127.0.0.1 -p $port -U sengoku_local sengoku_local
            if ($LASTEXITCODE -ne 0) { throw 'Creating the local database failed.' }
        }
        $DatabaseSettings = Join-Path $run 'settings.json'
        @{ConnectionStrings=@{AlexandriaConnectionString="Host=127.0.0.1;Port=$port;Database=sengoku_local;Username=sengoku_local;Password=$password"}} | ConvertTo-Json | Set-Content -LiteralPath $DatabaseSettings
    }
    $DatabaseSettings = (Resolve-Path -LiteralPath $DatabaseSettings).Path
    $settings = Get-Content -LiteralPath $DatabaseSettings -Raw | ConvertFrom-Json
    if ($settings.LocalDatabaseSnapshot -and !$Snapshot) { throw 'Persistent snapshot settings cannot be used for deterministic tests. Use Start-LocalEnvironment.ps1 or a fresh test database.' }
    if ($Snapshot -and !$settings.LocalDatabaseSnapshot) { throw 'Snapshot provenance is missing. Start the database with LocalDatabase.ps1.' }
    $connection = $settings.ConnectionStrings.AlexandriaConnectionString
    # Validate BEFORE invoking any harness that creates/drops isolated schemas.
    $parts = @{}
    foreach ($part in $connection.Split(';')) { if ($part.Contains('=')) { $k,$v=$part.Split('=',2); $parts[$k.Trim()]=$v.Trim() } }
    if ($parts.Host -notin @('127.0.0.1','localhost','::1') -or $parts.Database -notlike 'sengoku_local*') { throw 'Only a loopback sengoku_local* database is allowed.' }
    if (!$NoBuild) {
        dotnet build SengokuProvider.API/SengokuProvider.API.sln -m:1 --configuration $Configuration
        if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    }
    if (!$Serve) {
        # Check the database marker before any regression harness can create schemas.
        # This still rejects a snapshot if its JSON provenance was accidentally removed.
        & dotnet run --project tests/LocalEnvironment/LocalEnvironment.csproj --configuration $Configuration --no-build --no-launch-profile -- $DatabaseSettings --validate-database
        if ($LASTEXITCODE -ne 0) { throw 'Database provenance validation failed; no regression harness was started.' }
        & ./tests/Run-RegressionTests.ps1 -DatabaseSettings $DatabaseSettings -Configuration $Configuration
        if ($LASTEXITCODE -ne 0) { throw 'Regression checks failed.' }
    }
    $arguments = @('run','--project','tests/LocalEnvironment/LocalEnvironment.csproj','--configuration',$Configuration,'--no-build','--no-launch-profile','--',$DatabaseSettings)
    if ($Serve) { $arguments += '--serve' }
    if ($JunesOperatorConnection) { $arguments += @('--junes-operator-connection', $JunesOperatorConnection) }
    if ($TestLiveNetworks) { $arguments += '--test-live-networks' }
    if ($Snapshot) { $arguments += '--snapshot' }
    if ($LiveStartggSettings) { $arguments += @('--live-startgg-settings', $LiveStartggSettings) }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Local workflow checks failed.' }
}
finally {
    if ($ownedCluster -and (Test-Path (Join-Path $ownedCluster 'postmaster.pid'))) { Invoke-PgControl @('-D',$ownedCluster,'-m','fast','-w','stop') $ownedCluster }
    if ($container) { docker stop $container | Out-Null }
    $env:PGPASSWORD=$oldPgPassword; $env:POSTGRES_PASSWORD=$oldDockerPassword
    Pop-Location
    # Keep only local, ignored files for diagnosis; no database server remains running.
}
