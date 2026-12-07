#Requires -Version 7.4
#Requires -PSEdition Core
<#
Build a private, sanitized local database package from an existing custom-format dump.
This script has no source database connection or publication capability. The input dump
and both SQL policies must come from the trusted private producer, never a pull request.

The validation SQL runs against a second restore of the sanitized dump. It must emit
exactly one JSON object containing the boolean keys credentials, sessions, destinations,
pendingWork and syntheticAdmin, all true. It must reject unreviewed schema changes and
check actual database state; SELECT true constants are not a production policy.
No private sanitation SQL is supplied here because the complete schema is private.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $QaDumpPath,
    [Parameter(Mandatory)][string] $SanitizationSqlPath,
    [Parameter(Mandatory)][string] $ValidationSqlPath,
    [Parameter(Mandatory)][string] $DatabaseRoot,
    [string] $PrivateToolRoot,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9][a-z0-9._-]{0,99}$')][string] $PolicyVersion,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{40}$')][string] $SourceRevision,
    [ValidateSet('sanitized-qa','synthetic')][string] $DatasetKind = 'sanitized-qa',
    [ValidatePattern('^(?:docker\.io/library/)?postgres(?::18(?:\.[0-9]+)*(?:-[a-z0-9.-]+)?)?@sha256:[a-f0-9]{64}$')]
    [string] $PostgresImage = 'postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328',
    [string] $OutputDirectory,
    [switch] $DiscardPrivateDiagnostics,
    [ValidateRange(30,3600)][int] $CommandTimeoutSeconds = 900
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'LocalDatabaseArtifact.psm1') -Force
Assert-LocalArtifactVersion $Version
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$owner = [Guid]::NewGuid().ToString('N')
$workRoot = Assert-LocalArtifactPath (Join-Path $repo ".local-e2e/producer/$owner")
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo ".local-e2e/artifacts/$Version-$owner" }
$output = Assert-LocalArtifactPath ([IO.Path]::GetFullPath($OutputDirectory, $repo))
if (Test-Path -LiteralPath $output) { throw 'Artifact output must be a new directory.' }
$inputs = @{}
foreach ($entry in @{
    'source.dump'=$QaDumpPath; 'sanitize.sql'=$SanitizationSqlPath; 'validate.sql'=$ValidationSqlPath
}.GetEnumerator()) {
    $path = Assert-LocalArtifactPath ([IO.Path]::GetFullPath($entry.Value))
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw 'A required private producer input file is missing.' }
    if ($path.IndexOfAny([char[]]",`r`n") -ge 0) { throw 'Private input paths cannot contain commas or newlines.' }
    $inputs[$entry.Key] = $path
}
$assetRoot = Assert-LocalArtifactPath ([IO.Path]::GetFullPath($DatabaseRoot))
if (!(Test-Path -LiteralPath $assetRoot -PathType Container)) { throw 'The private database asset directory is missing.' }
$stream = [IO.File]::OpenRead($inputs['source.dump'])
try {
    $header = [byte[]]::new(5)
    if ($stream.Read($header,0,5) -ne 5 -or [Text.Encoding]::ASCII.GetString($header) -cne 'PGDMP') {
        throw 'The source must be a PostgreSQL custom-format logical dump.'
    }
} finally { $stream.Dispose() }
$docker = @(Get-Command docker -CommandType Application -ErrorAction Stop)[0].Source
$exporter = Join-Path $PSScriptRoot 'Export-LocalDatabaseArtifact.ps1'
if (!(Test-Path -LiteralPath $exporter -PathType Leaf)) { throw 'The local database artifact exporter is missing.' }
New-Item -ItemType Directory -Path $workRoot | Out-Null
if (!$IsWindows) { [IO.File]::SetUnixFileMode($workRoot, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) }
$passwordPath = Join-Path $workRoot 'password.txt'
[IO.File]::WriteAllText($passwordPath, [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)))
if (!$IsWindows) { [IO.File]::SetUnixFileMode($passwordPath, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite) }
$containerName = "sengoku-snapshot-$owner"
$networkName = "$containerName-isolated"
$label = "io.sengoku.snapshot-producer.owner=$owner"
$script:commandNumber = 0

function Invoke-PrivateDocker {
    param([string[]] $Arguments, [string] $Stage, [switch] $Capture, [switch] $AllowFailure)
    $script:commandNumber++
    $prefix = '{0:D3}-{1}' -f $script:commandNumber, $Stage
    $stdoutPath = Join-Path $workRoot "$prefix.stdout.log"
    $stderrPath = Join-Path $workRoot "$prefix.stderr.log"
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $docker
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = $null
    $stdout = $null
    $stderr = $null
    try {
        $stdout = [IO.File]::Open($stdoutPath, [IO.FileMode]::CreateNew)
        $stderr = [IO.File]::Open($stderrPath, [IO.FileMode]::CreateNew)
        $process = [Diagnostics.Process]::Start($start)
        $outTask = $process.StandardOutput.BaseStream.CopyToAsync($stdout)
        $errorTask = $process.StandardError.BaseStream.CopyToAsync($stderr)
        if (!$process.WaitForExit($CommandTimeoutSeconds * 1000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw "Private producer stage '$Stage' timed out. Details remain in the ignored producer workspace."
        }
        $null = $outTask.GetAwaiter().GetResult()
        $null = $errorTask.GetAwaiter().GetResult()
        $stdout.Dispose(); $stdout = $null
        $stderr.Dispose(); $stderr = $null
        if ($process.ExitCode -ne 0 -and !$AllowFailure) {
            throw "Private producer stage '$Stage' failed. Details remain in the ignored producer workspace."
        }
        $captured = $null
        if ($Capture) {
            if ((Get-Item -LiteralPath $stdoutPath).Length -gt 65536) { throw "Private producer stage '$Stage' returned an oversized result." }
            $captured = [IO.File]::ReadAllText($stdoutPath).Trim()
        }
        return [pscustomobject]@{ ExitCode=$process.ExitCode; Output=$captured }
    } finally {
        if ($null -ne $process) { $process.Dispose() }
        if ($null -ne $stdout) { $stdout.Dispose() }
        if ($null -ne $stderr) { $stderr.Dispose() }
    }
}

function Remove-OwnedDockerResources {
    # Names are generated by this invocation; label checks also prevent accidental
    # deletion after an external rename/replacement. Never prune unrelated resources.
    $inspection = Invoke-PrivateDocker @('container','inspect','--format','{{index .Config.Labels "io.sengoku.snapshot-producer.owner"}}',$containerName) 'inspect-container' -Capture -AllowFailure
    if ($inspection.ExitCode -eq 0) {
        if ($inspection.Output -cne $owner) { throw 'Snapshot container ownership changed; refusing cleanup.' }
        $null = Invoke-PrivateDocker @('rm','--force','--volumes',$containerName) 'remove-container'
    }
    $inspection = Invoke-PrivateDocker @('network','inspect','--format','{{index .Labels "io.sengoku.snapshot-producer.owner"}}',$networkName) 'inspect-network' -Capture -AllowFailure
    if ($inspection.ExitCode -eq 0) {
        if ($inspection.Output -cne $owner) { throw 'Snapshot network ownership changed; refusing cleanup.' }
        $null = Invoke-PrivateDocker @('network','rm',$networkName) 'remove-network'
    }
}

$result = $null
$localEndpointVerified = $false
try {
    # Docker may otherwise copy the private source to a remote configured engine.
    # Context inspection reads local CLI configuration; it does not contact that engine.
    $endpoint = if ($env:DOCKER_CONTEXT) {
        (Invoke-PrivateDocker @('context','inspect',$env:DOCKER_CONTEXT,'--format','{{.Endpoints.docker.Host}}') 'docker-context' -Capture).Output
    } elseif ($env:DOCKER_HOST) { $env:DOCKER_HOST }
    else { (Invoke-PrivateDocker @('context','inspect','--format','{{.Endpoints.docker.Host}}') 'docker-context' -Capture).Output }
    $localEndpoint = $endpoint -match '^npipe:/{2,4}\./pipe/[^/?#\r\n]+$' -or $endpoint -match '^unix:///[^?#\r\n]+$'
    if (!$localEndpoint -and $endpoint -match '^tcp://') {
        $uri = $null
        if ([Uri]::TryCreate($endpoint,[UriKind]::Absolute,[ref]$uri)) {
            $address = $null
            $localEndpoint = $uri.Host -ieq 'localhost' -or
                ([Net.IPAddress]::TryParse($uri.Host.Trim('[',']'),[ref]$address) -and [Net.IPAddress]::IsLoopback($address))
        }
    }
    if (!$localEndpoint) { throw 'Snapshot production requires a local Docker endpoint; remote Docker contexts are not supported.' }
    $localEndpointVerified = $true
    Write-Host 'Restoring the private input into an isolated PostgreSQL producer.'
    $null = Invoke-PrivateDocker @('network','create','--internal','--label',$label,$networkName) 'create-network'
    $arguments = @('create','--name',$containerName,'--network',$networkName,'--label',$label,
        '--security-opt','no-new-privileges=true',
        '--env','POSTGRES_USER=sengoku_local','--env','POSTGRES_DB=sengoku_local_sanitize',
        '--env','POSTGRES_PASSWORD_FILE=/private/password.txt',
        '--mount',"type=bind,source=$passwordPath,target=/private/password.txt,readonly")
    foreach ($entry in $inputs.GetEnumerator()) {
        $arguments += @('--mount',"type=bind,source=$($entry.Value),target=/private/$($entry.Key),readonly")
    }
    $null = Invoke-PrivateDocker ($arguments + @($PostgresImage)) 'create-container'
    $null = Invoke-PrivateDocker @('start',$containerName) 'start-container'
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $probe = Invoke-PrivateDocker @('exec',$containerName,'pg_isready','--host=127.0.0.1','--username=sengoku_local','--dbname=sengoku_local_sanitize') 'ready' -AllowFailure
        if ($probe.ExitCode -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (!$ready) { throw 'The isolated snapshot producer database did not become ready.' }
    $major = (Invoke-PrivateDocker @('exec',$containerName,'psql','--no-psqlrc','--tuples-only','--no-align',
        '--username=sengoku_local','--dbname=sengoku_local_sanitize','--command=SHOW server_version_num') 'server-version' -Capture).Output
    if ($major -notmatch '^18[0-9]{4}$') { throw 'The snapshot producer requires PostgreSQL 18.' }
    $null = Invoke-PrivateDocker @('exec',$containerName,'pg_restore','--exit-on-error','--single-transaction',
        '--no-owner','--no-acl','--username=sengoku_local','--dbname=sengoku_local_sanitize','/private/source.dump') 'restore-source'
    $null = Invoke-PrivateDocker @('exec',$containerName,'psql','--no-psqlrc','--set=ON_ERROR_STOP=1','--single-transaction',
        '--username=sengoku_local','--dbname=sengoku_local_sanitize','--file=/private/sanitize.sql') 'sanitize'
    $null = Invoke-PrivateDocker @('exec',$containerName,'pg_dump','--format=custom','--no-owner','--no-acl','--no-comments','--no-security-labels',
        '--username=sengoku_local','--dbname=sengoku_local_sanitize','--file=/tmp/sanitized.dump') 'dump-sanitized'
    $null = Invoke-PrivateDocker @('exec',$containerName,'createdb','--username=sengoku_local','--template=template0','sengoku_local_verified') 'create-verification'
    $null = Invoke-PrivateDocker @('exec',$containerName,'pg_restore','--exit-on-error','--single-transaction',
        '--no-owner','--no-acl','--username=sengoku_local','--dbname=sengoku_local_verified','/tmp/sanitized.dump') 'restore-sanitized'
    $validation = (Invoke-PrivateDocker @('exec','--env','PGOPTIONS=-c default_transaction_read_only=on',$containerName,
        'psql','--no-psqlrc','--set=ON_ERROR_STOP=1','--single-transaction','--tuples-only','--no-align','--quiet',
        '--username=sengoku_local','--dbname=sengoku_local_verified','--file=/private/validate.sql') 'validate' -Capture).Output
    $required = @('credentials','sessions','destinations','pendingWork','syntheticAdmin')
    try { $validationDocument = [Text.Json.JsonDocument]::Parse($validation) }
    catch { throw 'The private validator did not return the required JSON object.' }
    try {
        if ($validationDocument.RootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
            throw 'The private validator must report exactly the five required categories.'
        }
        $properties = @($validationDocument.RootElement.EnumerateObject())
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($property in $properties) {
            if ($property.Name -cnotin $required -or !$names.Add($property.Name)) {
                throw 'The private validator must report exactly the five required categories.'
            }
        }
        if ($names.Count -ne $required.Count) { throw 'The private validator must report exactly the five required categories.' }
        foreach ($check in $required) {
            if ($validationDocument.RootElement.GetProperty($check).ValueKind -ne [Text.Json.JsonValueKind]::True) {
                throw "The private validator did not pass the '$check' category."
            }
        }
    } finally { $validationDocument.Dispose() }
    $snapshotPath = Join-Path $workRoot 'snapshot.dump'
    $null = Invoke-PrivateDocker @('cp',"${containerName}:/tmp/sanitized.dump",$snapshotPath) 'copy-sanitized'
    $evidencePath = Join-Path $workRoot 'sanitization.json'
    $evidence = [ordered]@{
        formatVersion=1; datasetKind=$DatasetKind; policyVersion=$PolicyVersion; sourceRevision=$SourceRevision
        snapshotSha256=(Get-FileHash -LiteralPath $snapshotPath -Algorithm SHA256).Hash.ToLowerInvariant()
        postgresMajor=18; validatedAt=[DateTimeOffset]::UtcNow.ToString('O')
        checks=[ordered]@{ restore='passed'; credentials='passed'; sessions='passed'; destinations='passed'; pendingWork='passed'; syntheticAdmin='passed' }
    }
    [IO.File]::WriteAllText($evidencePath, ($evidence | ConvertTo-Json -Depth 5))
    $result = & $exporter -SnapshotPath $snapshotPath -DatabaseRoot $assetRoot -SanitizationEvidencePath $evidencePath `
        -OutputDirectory $output -Version $Version -PolicyVersion $PolicyVersion -SourceRevision $SourceRevision -DatasetKind $DatasetKind -PrivateToolRoot $PrivateToolRoot
} finally {
    try { if ($localEndpointVerified) { Remove-OwnedDockerResources } }
    finally {
        # Only this invocation's generated credential is removed. Private diagnostics
        # stay ignored on the protected producer; never upload them as pipeline logs.
        $checkedPassword = Assert-LocalArtifactPath $passwordPath
        if ([IO.Path]::GetDirectoryName($checkedPassword) -cne $workRoot) { throw 'Producer credential cleanup path escaped its workspace.' }
        if (Test-Path -LiteralPath $checkedPassword -PathType Leaf) { Remove-Item -LiteralPath $checkedPassword -Force }
        if ($DiscardPrivateDiagnostics) {
            $checkedWork = Assert-LocalArtifactPath $workRoot
            $expectedParent = Assert-LocalArtifactPath (Join-Path $repo '.local-e2e/producer')
            if ([IO.Path]::GetDirectoryName($checkedWork) -cne $expectedParent -or [IO.Path]::GetFileName($checkedWork) -cne $owner) {
                throw 'Refusing to remove a producer workspace outside this invocation.'
            }
            if (@(Get-ChildItem -LiteralPath $checkedWork -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) {
                throw 'Refusing to recursively remove linked producer diagnostics.'
            }
            Remove-Item -LiteralPath $checkedWork -Recurse -Force
        }
    }
}
Write-Host 'Validated the sanitized snapshot and built the private package. No package was published.'
$result
