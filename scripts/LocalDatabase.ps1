#Requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Up','Stop','Reset','Status')][string] $Action = 'Up',
    [string] $ArtifactPath,
    [string] $LockPath,
    [string] $StateDirectory = '.local-e2e/database',
    [switch] $SkipHydration,
    [ValidateRange(30,3600)][int] $CommandTimeoutSeconds = 900
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$stateRoot = [IO.Path]::GetFullPath($StateDirectory, $repo)
$localRoot = [IO.Path]::GetFullPath((Join-Path $repo '.local-e2e')) + [IO.Path]::DirectorySeparatorChar
$pathComparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
if (!$stateRoot.StartsWith($localRoot, $pathComparison)) {
    throw "Database state must stay within this checkout's ignored .local-e2e directory."
}
foreach ($pathPart in @($stateRoot, $repo)) {
    if ($pathPart.Contains("`n") -or $pathPart.Contains("`r") -or $pathPart.Contains('"')) { throw 'Unsupported database state path.' }
}
function Assert-NoLink([string] $Path) {
    $candidate = $Path
    while ($candidate -and $candidate.Length -ge $repo.Length) {
        if (Test-Path -LiteralPath $candidate) {
            if ((Get-Item -LiteralPath $candidate -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Linked paths are not supported for local database state.'
            }
        }
        $candidate = [IO.Path]::GetDirectoryName($candidate)
    }
}
Assert-NoLink $stateRoot
New-Item -ItemType Directory -Path $stateRoot -Force | Out-Null
if (!$IsWindows) {
    [IO.File]::SetUnixFileMode($stateRoot, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute)
}
function Protect-File([string] $Path) {
    if (!$IsWindows) { [IO.File]::SetUnixFileMode($Path, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite) }
}
$dockerExecutable = @(Get-Command docker -CommandType Application -ErrorAction Stop)[0].Source
$lockStream = $null
try {
    Assert-NoLink (Join-Path $stateRoot 'lifecycle.lock')
    try { $lockStream = [IO.File]::Open((Join-Path $stateRoot 'lifecycle.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
    catch { throw 'Another local database lifecycle command is already running for this state directory.' }
    Protect-File (Join-Path $stateRoot 'lifecycle.lock')

    $stateFile = Join-Path $stateRoot 'state.json'
    $settingsFile = Join-Path $stateRoot 'settings.json'
    $envFile = Join-Path $stateRoot 'compose.env'
    $passwordFile = Join-Path $stateRoot 'database-password.txt'
    foreach ($ownedFile in @($stateFile, $settingsFile, $envFile, $passwordFile, (Join-Path $stateRoot 'lifecycle.lock'), (Join-Path $stateRoot 'last-error.log'))) {
        Assert-NoLink $ownedFile
    }
    $composeFile = Join-Path $repo 'dev/database.compose.yml'
    $pathIdentity = if ($IsWindows) { $stateRoot.ToLowerInvariant() } else { $stateRoot }
    $pathHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($pathIdentity))).ToLowerInvariant()
    $project = 'sengoku-local-' + $pathHash.Substring(0, 16)
    $state = if (Test-Path -LiteralPath $stateFile) { Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json -AsHashtable } else { $null }
    if ($state -and ($state.formatVersion -ne 1 -or $state.project -ne $project -or $state.ownerId -notmatch '^[a-f0-9]{32}$')) {
        throw 'Local database ownership state is invalid; refusing to operate on Docker resources.'
    }

    function Docker([string[]] $Arguments, [switch] $AllowFailure, [string] $FailureMessage = 'Docker database command failed.') {
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = $dockerExecutable
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        # Compose's process environment otherwise overrides the reviewed env file.
        foreach ($variable in @('DB_PROJECT','DB_OWNER_ID','DB_PASSWORD_FILE','DB_SNAPSHOT_FILE')) { $null = $start.Environment.Remove($variable) }
        foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
        $process = [Diagnostics.Process]::Start($start)
        try {
            $stdoutTask = $process.StandardOutput.ReadToEndAsync()
            $stderrTask = $process.StandardError.ReadToEndAsync()
            if (!$process.WaitForExit($CommandTimeoutSeconds * 1000)) {
                $process.Kill($true)
                $process.WaitForExit()
                throw 'Docker database command timed out. Stop or reset this owned local environment before retrying.'
            }
            $stdout = $stdoutTask.GetAwaiter().GetResult()
            $stderr = $stderrTask.GetAwaiter().GetResult()
            if ($process.ExitCode -ne 0 -and !$AllowFailure) {
                # pg_restore errors can contain private schema/data; keep details local.
                [IO.File]::WriteAllText((Join-Path $stateRoot 'last-error.log'), $stderr)
                Protect-File (Join-Path $stateRoot 'last-error.log')
                throw "$FailureMessage Private details are in the local state directory's last-error.log."
            }
            return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $stdout.Trim() }
        } finally { $process.Dispose() }
    }
    function Compose([string[]] $Arguments, [switch] $AllowFailure, [string] $FailureMessage = 'Docker Compose database command failed.') {
        if (!(Test-Path -LiteralPath $envFile)) { throw 'The local Compose environment file is missing.' }
        Docker (@('compose','--project-name',$project,'--env-file',$envFile,'--file',$composeFile) + $Arguments) -AllowFailure:$AllowFailure -FailureMessage $FailureMessage
    }
    function Verify-OwnedResources {
        if (!$state) { throw 'No ownership state exists for these Docker resources.' }
        $containers = (Docker @('ps','-a','--filter',"label=com.docker.compose.project=$project",'--format','{{.ID}}')).Output -split "`n" | Where-Object { $_ }
        foreach ($container in $containers) {
            $owner = (Docker @('inspect','--format','{{index .Config.Labels "io.sengoku.local-db.owner"}}',$container.Trim())).Output
            if ($owner -ne $state.ownerId) { throw 'A container has an unexpected owner label; refusing destructive lifecycle action.' }
        }
        foreach ($resource in @(@('volume', ($project + '_data')), @('network', ($project + '_local')))) {
            $inspection = Docker @($resource[0], 'inspect', $resource[1]) -AllowFailure
            if ($inspection.ExitCode -eq 0) {
                $item = @($inspection.Output | ConvertFrom-Json)[0]
                if ($item.Labels.'io.sengoku.local-db.owner' -ne $state.ownerId -or $item.Labels.'com.docker.compose.project' -ne $project) {
                    throw 'A database volume or network has unexpected ownership; refusing lifecycle action.'
                }
            }
        }
    }
    function Result([bool] $Running, [int] $Port = 0) {
        [pscustomobject]@{
            Running = $Running; Initialized = [bool]$state.initialized
            SettingsPath = $settingsFile; StateDirectory = $stateRoot
            DatasetVersion = $state.packageVersion; ManifestSha256 = $state.manifestSha256
            DatasetKind = $state.datasetKind; Port = $Port
        }
    }

    # Respect Docker's context precedence but do not send private snapshots to a remote engine.
    $endpoint = if ($env:DOCKER_HOST -and !$env:DOCKER_CONTEXT) { $env:DOCKER_HOST }
        else { (Docker @('context','inspect','--format','{{.Endpoints.docker.Host}}')).Output }
    $localEndpoint = $endpoint -match '^npipe:/{2,4}\./pipe/' -or $endpoint -match '^unix:///'
    if (!$localEndpoint -and $endpoint -match '^tcp://') {
        $endpointUri = [Uri]$endpoint
        $localEndpoint = $endpointUri.IsLoopback
    }
    if (!$localEndpoint) { throw 'The local database scaffold requires a local Docker engine; remote Docker contexts are not supported.' }

    if ($Action -in @('Stop','Status') -and !$state) {
        return [pscustomobject]@{ Running = $false; Initialized = $false; StateDirectory = $stateRoot; SettingsPath = $null }
    }
    if ($Action -eq 'Stop') {
        Verify-OwnedResources
        $null = Compose @('stop','database')
        return Result $false
    }
    if ($Action -eq 'Status') {
        Verify-OwnedResources
        $id = (Compose @('ps','--status','running','-q','database')).Output
        return Result ([bool]$id)
    }

    $sync = @{}
    if ($ArtifactPath) { $sync.ArtifactPath = $ArtifactPath }
    if ($LockPath) { $sync.LockPath = $LockPath }
    if ($SkipHydration) { $sync.SkipHydration = $true }
    $artifact = & (Join-Path $PSScriptRoot 'Sync-LocalDatabaseArtifact.ps1') @sync
    if (!$artifact -or !$artifact.ManifestSha256 -or !(Test-Path -LiteralPath $artifact.SnapshotPath -PathType Leaf)) {
        throw 'The snapshot artifact could not be verified.'
    }
    if ($artifact.Manifest.postgresMajor -ne 18) { throw 'This scaffold requires a PostgreSQL 18 snapshot.' }

    if ($Action -eq 'Reset' -and $state) {
        Verify-OwnedResources
        $null = Compose @('down','--volumes','--remove-orphans')
        # These exact files belong to this verified state directory; no recursive deletion.
        foreach ($ownedFile in @($stateFile, $settingsFile, $envFile, $passwordFile)) {
            if (Test-Path -LiteralPath $ownedFile) { Remove-Item -LiteralPath $ownedFile -Force }
        }
        $state = $null
    }
    if ($state) {
        if (!$state.initialized) { throw 'The earlier restore did not complete. Use -Action Reset to recreate this local database.' }
        if ($state.manifestSha256 -ne $artifact.ManifestSha256 -or $state.packageVersion -ne $artifact.Manifest.packageVersion) {
            throw 'The pinned snapshot changed. Existing local data was preserved; use -Action Reset to switch snapshots explicitly.'
        }
        Verify-OwnedResources
        if (!(Test-Path -LiteralPath $passwordFile)) { throw 'Local database password file is missing; use explicit Reset.' }
    } else {
        $existingContainers = (Docker @('ps','-a','--filter',"label=com.docker.compose.project=$project",'--format','{{.ID}}')).Output
        $existingVolume = Docker @('volume','inspect',($project + '_data')) -AllowFailure
        $existingNetwork = Docker @('network','inspect',($project + '_local')) -AllowFailure
        if ($existingContainers -or $existingVolume.ExitCode -eq 0 -or $existingNetwork.ExitCode -eq 0) {
            throw 'Docker resources already exist without matching local state. Refusing to adopt or overwrite them.'
        }
        $state = @{
            formatVersion = 1; project = $project; ownerId = [Guid]::NewGuid().ToString('N')
            packageVersion = $artifact.Manifest.packageVersion; manifestSha256 = $artifact.ManifestSha256
            datasetKind = $artifact.Manifest.datasetKind; sourceRevision = $artifact.Manifest.sourceRevision
            restoreToken = [Guid]::NewGuid().ToString('N'); initialized = $false
        }
        $password = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
        [IO.File]::WriteAllText($passwordFile, $password)
        Protect-File $passwordFile
        $state | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $stateFile
        Protect-File $stateFile
    }
    function EnvPath([string] $Path) { $Path.Replace('\','/').Replace('$','$$') }
    @(
        "DB_PROJECT=$project", "DB_OWNER_ID=$($state.ownerId)",
        ('DB_PASSWORD_FILE="' + (EnvPath $passwordFile) + '"'),
        ('DB_SNAPSHOT_FILE="' + (EnvPath $artifact.SnapshotPath) + '"')
    ) | Set-Content -LiteralPath $envFile
    Protect-File $envFile

    try {
        $null = Compose @('up','--detach','--wait','--wait-timeout','90','database') -FailureMessage 'PostgreSQL did not become ready.'
        Verify-OwnedResources
        if (!$state.initialized) {
            $null = Compose @('exec','-T','database','pg_restore','--exit-on-error','--single-transaction','--no-owner','--no-privileges',
                '--username','sengoku_local','--dbname','sengoku_local','/snapshot/snapshot.dump') -FailureMessage 'Snapshot restore failed; the local database is not ready.'
            foreach ($safeValue in @($state.packageVersion, $state.manifestSha256, $state.datasetKind, $state.sourceRevision, $state.restoreToken)) {
                if ($safeValue -notmatch '^[A-Za-z0-9.-]+$') { throw 'Unsafe snapshot metadata.' }
            }
            $markerSql = @"
CREATE SCHEMA sengoku_local_control;
CREATE TABLE sengoku_local_control.snapshot_metadata (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    package_version text NOT NULL, manifest_sha256 text NOT NULL,
    dataset_kind text NOT NULL, source_revision text NOT NULL, restore_token text NOT NULL);
INSERT INTO sengoku_local_control.snapshot_metadata VALUES
    (true,'$($state.packageVersion)','$($state.manifestSha256)','$($state.datasetKind)','$($state.sourceRevision)','$($state.restoreToken)');
"@
            $null = Compose @('exec','-T','database','psql','--no-psqlrc','--set','ON_ERROR_STOP=1','--username','sengoku_local','--dbname','sengoku_local','--command',$markerSql)
            $state.initialized = $true
            $state | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $stateFile
        }
        $marker = (Compose @('exec','-T','database','psql','--no-psqlrc','--set','ON_ERROR_STOP=1','--tuples-only','--no-align',
            '--username','sengoku_local','--dbname','sengoku_local','--command',
            'SELECT package_version, manifest_sha256, dataset_kind, source_revision, restore_token FROM sengoku_local_control.snapshot_metadata WHERE singleton;')).Output
        $expectedMarker = @($state.packageVersion, $state.manifestSha256, $state.datasetKind, $state.sourceRevision, $state.restoreToken) -join '|'
        if ($marker -ne $expectedMarker) { throw 'Database snapshot provenance does not match the verified local state; use explicit Reset.' }
        $mapping = (Compose @('port','database','5432')).Output
        if ($mapping -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'PostgreSQL is not bound exclusively to loopback.' }
        $port = [int]$Matches[1]
        $password = [IO.File]::ReadAllText($passwordFile)
        if ($password -cnotmatch '^[A-F0-9]{48}$') { throw 'The generated local database password file is invalid; use explicit Reset.' }
        @{
            ConnectionStrings = @{ AlexandriaConnectionString = "Host=127.0.0.1;Port=$port;Database=sengoku_local;Username=sengoku_local;Password=$password" }
            LocalDatabaseSnapshot = @{
                FormatVersion = 1; PackageVersion = $state.packageVersion; ManifestSha256 = $state.manifestSha256
                DatasetKind = $state.datasetKind; SourceRevision = $state.sourceRevision; RestoreToken = $state.restoreToken
            }
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $settingsFile
        Protect-File $settingsFile
        return Result $true $port
    } catch {
        # Stop only this owned project. Keep the volume and diagnostic state; reset is explicit.
        try { Verify-OwnedResources; $null = Compose @('stop','database') -AllowFailure } catch { }
        throw
    }
} finally { if ($lockStream) { $lockStream.Dispose() } }
