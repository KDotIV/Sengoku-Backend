#Requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Prepare','Publish')][string] $Phase,
    [string] $Version,
    [string] $SourceRevision,
    [string] $WorkDirectory = '.local-e2e/database-release'
)
$ErrorActionPreference = 'Stop'
$snapshotRepo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Import-Module (Join-Path $PSScriptRoot 'LocalDatabaseArtifact.psm1') -Force
. (Join-Path $PSScriptRoot 'Resolve-LibraryRelease.ps1')

function Invoke-SnapshotProcess {
    param([string] $Command, [string[]] $Arguments, [hashtable] $Environment = @{}, [string] $OutputPath, [int] $TimeoutSeconds = 900)
    $executable = @(Get-Command $Command -CommandType Application -ErrorAction Stop)[0].Source
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName=$executable; $start.UseShellExecute=$false; $start.CreateNoWindow=$true
    $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
    # Package CLI authentication must use the current OIDC login, not an ambient PAT.
    foreach ($name in @('AZURE_DEVOPS_EXT_PAT','AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_URL','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_VERSION')) { $null=$start.Environment.Remove($name) }
    if ($IsWindows -and [IO.Path]::GetExtension($executable) -in @('.cmd','.bat')) {
        # Invoke Windows CLI shims through PowerShell argument splatting, never cmd string interpolation.
        $payload=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes((@{exe=$executable;argv=$Arguments} | ConvertTo-Json -Compress)))
        $code='$p=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('''+$payload+'''))|ConvertFrom-Json; $a=@($p.argv); & $p.exe @a; exit $LASTEXITCODE'
        $start.FileName=(Get-Process -Id $PID).Path
        foreach ($argument in @('-NoProfile','-NonInteractive','-EncodedCommand',[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code)))) { $start.ArgumentList.Add($argument) }
    } else { foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) } }
    foreach ($entry in $Environment.GetEnumerator()) { $start.Environment[$entry.Key]=[string]$entry.Value }
    $process=$null; $stream=$null
    try {
        if ($OutputPath) { $stream=[IO.File]::Open($OutputPath,[IO.FileMode]::CreateNew) }
        $process=[Diagnostics.Process]::Start($start)
        $stdout=if ($stream) { $process.StandardOutput.BaseStream.CopyToAsync($stream) } else { $process.StandardOutput.ReadToEndAsync() }
        $stderr=$process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit($TimeoutSeconds * 1000)) { $process.Kill($true); $process.WaitForExit(); throw 'Snapshot release command timed out; private command output suppressed.' }
        $result=$stdout.GetAwaiter().GetResult(); $privateError=$stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            if ($Command -eq 'az' -and $Arguments.Count -ge 3 -and $Arguments[0] -ceq 'artifacts' -and $Arguments[1] -ceq 'universal') {
                throw (New-ArtifactToolTransferException $Arguments[2] $privateError)
            }
            throw 'Snapshot release command failed; private command output suppressed.'
        }
        if (!$OutputPath) { return $result }
    } finally { if ($process) { $process.Dispose() }; if ($stream) { $stream.Dispose() } }
}

function Assert-SnapshotRelease([string] $ReleaseVersion, [string] $Revision) {
    Assert-LocalArtifactVersion $ReleaseVersion
    if ($Revision -cnotmatch '^[a-f0-9]{40}$') { throw 'An exact snapshot source revision is required.' }
    $release=Get-CurrentLibraryReleasePlan $ReleaseVersion $true
    if (!$release.ready -or !$release.publish -or $release.version -cne $ReleaseVersion -or $release.sourceCommit -cne $Revision) {
        throw 'Both current deployment attempts and readiness checks must authorize this exact snapshot source and version.'
    }
    $head=(Invoke-SnapshotProcess git @('-C',$snapshotRepo,'rev-parse','HEAD')).Trim()
    $dirty=Invoke-SnapshotProcess git @('-C',$snapshotRepo,'status','--porcelain')
    if ($head -cne $Revision -or ![string]::IsNullOrWhiteSpace($dirty)) { throw 'Snapshot release checkout must be clean and match the deployed source.' }
    return $release
}

function Get-SnapshotWorkRoot([string] $Path) {
    $full=Assert-LocalArtifactPath ([IO.Path]::GetFullPath($Path,$snapshotRepo))
    $allowed=[IO.Path]::GetFullPath((Join-Path $snapshotRepo '.local-e2e'))+[IO.Path]::DirectorySeparatorChar
    $comparison=if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if (!$full.StartsWith($allowed,$comparison)) { throw 'Snapshot release files must stay within this checkout ignored workspace.' }
    return $full
}

function Invoke-SnapshotFeedRequest([string] $Uri, [string] $Token) {
    if (!$Uri.StartsWith('https://feeds.dev.azure.com/BattleLedger/Sengoku/_apis/packaging/Feeds/sengoku-private/',[StringComparison]::Ordinal) -and
        $Uri -cne 'https://dev.azure.com/BattleLedger/_apis/connectionData') { throw 'Unexpected snapshot feed endpoint.' }
    try { return Invoke-RestMethod -Uri $Uri -Headers @{Authorization='Bearer '+$Token} -TimeoutSec 45 -MaximumRedirection 0 }
    catch { throw 'Snapshot feed request failed; authentication, missing feed, network and service failures are not an absent package.' }
}

function Get-SnapshotPublisherToken {
    $token=(Invoke-SnapshotProcess az @('account','get-access-token','--resource','499b84ac-1321-427f-aa17-267ca6975798','--query','accessToken','--output','tsv')).Trim()
    if (!$token) { throw 'Snapshot publisher token acquisition failed.' }
    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::add-mask::$token" }
    $identity=Invoke-SnapshotFeedRequest 'https://dev.azure.com/BattleLedger/_apis/connectionData' $token
    if ($identity.authenticatedUser.id -cne '55ddc94a-4d13-65a4-a7e0-bd1a019e1c8a') { throw 'Snapshot publication requires the designated existing package Publisher identity.' }
    return $token
}

function Invoke-WithSnapshotFeedToken([string] $Token, [scriptblock] $Action) {
    $oldToken=$env:AZURE_DEVOPS_EXT_PAT
    try { $env:AZURE_DEVOPS_EXT_PAT=$Token; return & $Action }
    finally { $env:AZURE_DEVOPS_EXT_PAT=$oldToken }
}

function Test-SnapshotVersionExists([string] $ReleaseVersion, [string] $Token) {
    Assert-LocalArtifactVersion $ReleaseVersion
    $uri='https://feeds.dev.azure.com/BattleLedger/Sengoku/_apis/packaging/Feeds/sengoku-private/packages?protocolType=upack&packageNameQuery=sengoku-local-database&includeAllVersions=true&includeDeleted=true&$top=1000&api-version=7.1'
    $inventory=Invoke-SnapshotFeedRequest $uri $Token
    if ($null -eq $inventory.count -or $inventory.count -ge 1000 -or @($inventory.value).Count -ne $inventory.count) { throw 'Snapshot package inventory is incomplete.' }
    $packages=@($inventory.value | Where-Object name -CEQ 'sengoku-local-database')
    if ($packages.Count -gt 1) { throw 'Snapshot package inventory is ambiguous.' }
    $versions=@($packages | ForEach-Object versions | Where-Object version -CEQ $ReleaseVersion)
    if ($versions.Count -gt 1) { throw 'Snapshot version inventory is ambiguous.' }
    if ($versions.Count -eq 1 -and $versions[0].isDeleted) { throw 'This immutable snapshot version was deleted and cannot be reused.' }
    return $versions.Count -eq 1
}

function Receive-SnapshotVersion([string] $ReleaseVersion, [string] $Target, [string] $Revision, [string] $Token) {
    if (Test-Path -LiteralPath $Target) { throw 'Use a fresh snapshot download directory.' }
    New-Item -ItemType Directory -Path $Target -Force | Out-Null
    $arguments=@('artifacts','universal','download','--organization','https://dev.azure.com/BattleLedger','--project','Sengoku','--scope','project','--feed','sengoku-private','--name','sengoku-local-database','--version',$ReleaseVersion,'--path',$Target,'--only-show-errors','--output','none')
    Invoke-ArtifactToolFallback $arguments $Token { param($TransferArguments,$TransferEnvironment) $null=Invoke-SnapshotProcess az $TransferArguments -Environment $TransferEnvironment }
    $artifact=Test-LocalDatabaseArtifact $Target -ExpectedVersion $ReleaseVersion
    if ($artifact.Manifest.sourceRevision -cne $Revision -or $artifact.Manifest.datasetKind -cne 'sanitized-qa') { throw 'Existing immutable snapshot has a different source revision or dataset kind.' }
    Assert-SnapshotRequiredAssets (Join-Path $artifact.PackagePath 'database')
    return $artifact
}

function Assert-SnapshotRequiredAssets([string] $DatabaseRoot) {
    foreach ($relative in @('schema/local-baseline.sql','schema/local-seed.sql','schema/event-feed-calendar-current.sql',
        'schema/event-feed-tables-before.sql','schema/event-feed-functions-before.sql','migrations/001_bracket_processing.sql',
        'migrations/002_bracket_matchup_keys.sql','migrations/003_bracket_runner_snapshots.sql','migrations/004_league_scoring.sql',
        'migrations/20261006_user_startgg_profile.sql','migrations/20261009_user_authentication.sql',
        'migrations/20261010_registration_bracket_e2e.sql','migrations/20261020_shared_event_feeds.sql','local/sanitize.sql','local/validate.sql')) {
        $path=Resolve-LocalArtifactFile $DatabaseRoot $relative
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
            throw "The release requires the complete private fixture and sanitization SQL inventory; missing or empty: $relative. Bootstrap it once, then reuse the pinned private artifact."
        }
    }
}

function Write-SnapshotReleaseEvidence($Artifact, [string] $Directory, [bool] $Existing) {
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    [ordered]@{formatVersion=1;package='sengoku-local-database';version=$Artifact.Manifest.packageVersion;sourceRevision=$Artifact.Manifest.sourceRevision;
        manifestSha256=$Artifact.ManifestSha256;snapshotSha256=($Artifact.Manifest.files | Where-Object path -CEQ 'snapshot.dump').sha256;
        verifiedExisting=$Existing;verifiedAt=[DateTimeOffset]::UtcNow.ToString('O')} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Directory 'database-release.json') -Encoding utf8NoBOM
}

function Invoke-SnapshotRelease([string] $ReleasePhase, [string] $ReleaseVersion, [string] $Revision, [string] $Directory) {
    $null=Assert-SnapshotRelease $ReleaseVersion $Revision
    $work=Get-SnapshotWorkRoot $Directory
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    if (!$IsWindows) { [IO.File]::SetUnixFileMode($work,[IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) }
    $token=$null
    try {
        $token=Get-SnapshotPublisherToken
        if (Test-SnapshotVersionExists $ReleaseVersion $token) {
            $existing=Receive-SnapshotVersion $ReleaseVersion (Join-Path $work ('existing-'+[Guid]::NewGuid().ToString('N'))) $Revision $token
            if ($ReleasePhase -eq 'Publish') {
                $local=Test-LocalDatabaseArtifact (Join-Path $work 'package') -ExpectedVersion $ReleaseVersion
                if ($local.ManifestSha256 -cne $existing.ManifestSha256) { throw 'An immutable snapshot collision has different bytes; no version was overwritten.' }
            }
            Write-SnapshotReleaseEvidence $existing (Join-Path $snapshotRepo 'artifacts/database-evidence') $true
            return [pscustomobject]@{Required=$false;Artifact=$existing}
        }
        if ($ReleasePhase -eq 'Prepare') {
            $pin=Get-Content (Join-Path $snapshotRepo 'dev/local-database.lock.json') -Raw | ConvertFrom-Json
            $assetRoot=Join-Path $work 'database'
            if (Test-Path -LiteralPath $assetRoot) { throw 'Use a clean release workspace for a new snapshot.' }
            if ($pin.version) {
                # The extension's PAT-named input also carries short-lived Entra tokens.
                # No credential is written to az devops login or a credential cache.
                $previous=Invoke-WithSnapshotFeedToken $token { & (Join-Path $PSScriptRoot 'Sync-LocalDatabaseArtifact.ps1') -SkipHydration }
                if ($previous.Manifest.datasetKind -cne 'sanitized-qa') { throw 'Snapshot release policy must come from the pinned sanitized QA artifact.' }
                Copy-Item -LiteralPath (Join-Path $previous.PackagePath 'database') -Destination $assetRoot -Recurse
                $policy=$previous.Manifest.sanitization.policyVersion
            } else {
                if (!$env:PRIVATE_DATABASE_FIXTURES_B64) { throw 'Bootstrap requires the existing private SQL fixture secret including reviewed database/local/sanitize.sql and validate.sql. Subsequent releases reuse the pinned artifact.' }
                & (Join-Path $PSScriptRoot 'Import-PrivateDatabaseFixtures.ps1') -FromEnvironment -DatabaseRoot $assetRoot | Out-Null
                $policy='qa-schema-20261206-v1'
            }
            foreach ($name in @('sanitize.sql','validate.sql')) {
                if (!(Test-Path -LiteralPath (Join-Path $assetRoot "local/$name") -PathType Leaf)) {
                    throw 'A reviewed private database/local/sanitize.sql and validate.sql policy is required before enabling snapshots. Existing fixture SQL alone is not a sanitization policy.'
                }
            }
            Assert-SnapshotRequiredAssets $assetRoot
            @{version=$ReleaseVersion;sourceRevision=$Revision;policyVersion=$policy;databaseRoot=$assetRoot} | ConvertTo-Json |
                Set-Content -LiteralPath (Join-Path $work 'prepared.json') -Encoding utf8NoBOM
            return [pscustomobject]@{Required=$true;Artifact=$null}
        }
        $artifact=Test-LocalDatabaseArtifact (Join-Path $work 'package') -ExpectedVersion $ReleaseVersion
        if ($artifact.Manifest.sourceRevision -cne $Revision -or $artifact.Manifest.datasetKind -cne 'sanitized-qa') { throw 'Only this deployed revision sanitized QA package can be published.' }
        Assert-SnapshotRequiredAssets (Join-Path $artifact.PackagePath 'database')
        $null=Assert-SnapshotRelease $ReleaseVersion $Revision
        $arguments=@('artifacts','universal','publish','--organization','https://dev.azure.com/BattleLedger','--project','Sengoku','--scope','project','--feed','sengoku-private','--name','sengoku-local-database','--version',$ReleaseVersion,'--path',$artifact.PackagePath,'--description','Validated QA snapshot for isolated local development','--only-show-errors','--output','none')
        Invoke-ArtifactToolFallback $arguments $token { param($TransferArguments,$TransferEnvironment) $null=Invoke-SnapshotProcess az $TransferArguments -Environment $TransferEnvironment }
        $downloaded=Receive-SnapshotVersion $ReleaseVersion (Join-Path $work ('verified-'+[Guid]::NewGuid().ToString('N'))) $Revision $token
        if ($downloaded.ManifestSha256 -cne $artifact.ManifestSha256) { throw 'Published snapshot download does not match the validated package.' }
        Write-SnapshotReleaseEvidence $downloaded (Join-Path $snapshotRepo 'artifacts/database-evidence') $false
        return [pscustomobject]@{Required=$false;Artifact=$downloaded}
    } finally { $token=$null }
}

if ($MyInvocation.InvocationName -eq '.') { return }
if (!$Phase -or !$Version -or !$SourceRevision) { throw 'Phase, Version and SourceRevision are required.' }
$result=Invoke-SnapshotRelease $Phase $Version $SourceRevision $WorkDirectory
if ($env:GITHUB_OUTPUT -and $Phase -eq 'Prepare') { "snapshot_required=$($result.Required.ToString().ToLowerInvariant())" | Add-Content -LiteralPath $env:GITHUB_OUTPUT }
Write-Host $(if ($result.Required) { 'Private snapshot assets are ready for QA capture.' } else { 'Private snapshot version and downloaded bytes verified.' })
