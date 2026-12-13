#Requires -Version 7.4
<# One-time bridge for historical private SQL. This is not a database snapshot or proof of QA migration acceptance. #>
[CmdletBinding()]
param(
    [ValidateSet('Publish','Download')][string] $Action,
    [string] $Version,
    [string] $ManifestSha256,
    [string] $DatabaseRoot = (Join-Path $PSScriptRoot '../database'),
    [string] $WorkDirectory = '.local-e2e/database-bootstrap'
)
$ErrorActionPreference='Stop'
$bootstrapPrivateTools=& (Join-Path $PSScriptRoot 'Sync-PrivateDatabaseTools.ps1')
. $bootstrapPrivateTools.PublisherPath -Version $Version -WorkDirectory $WorkDirectory
$script:bootstrapRequired=@('database/schema/local-baseline.sql','database/schema/local-seed.sql','database/schema/event-feed-calendar-current.sql',
    'database/schema/event-feed-tables-before.sql','database/schema/event-feed-functions-before.sql','database/migrations/001_bracket_processing.sql',
    'database/migrations/002_bracket_matchup_keys.sql','database/migrations/003_bracket_runner_snapshots.sql',
    'database/migrations/20261006_user_startgg_profile.sql','database/migrations/20261009_user_authentication.sql',
    'database/migrations/20261010_registration_bracket_e2e.sql','database/migrations/20261020_shared_event_feeds.sql')
$script:bootstrapAllowed=$script:bootstrapRequired+@('database/migrations/004_league_scoring.sql','database/migrations/005_CatalogIntegrity.sql',
    'database/migrations/006_PlayerIntakeOutbox.sql','database/migrations/007_RequestScheduler.sql','database/migrations/008_JunesBracketCatalog.sql',
    'database/local/sanitize.sql','database/local/validate.sql')

function Assert-PrivateBootstrapContext($Context,[string] $ReleaseVersion) {
    Assert-LocalArtifactVersion $ReleaseVersion
    if ($Context.actions -cne 'true' -or $Context.repository -cne 'KDotIV/Sengoku-Backend' -or
        $Context.ref -cne 'refs/heads/master' -or $Context.eventName -cne 'workflow_dispatch' -or
        $Context.sha -cnotmatch '^[a-f0-9]{40}$' -or $Context.event.repository.id -ne 762787287 -or
        $Context.event.repository.full_name -cne 'KDotIV/Sengoku-Backend' -or
        [string]$Context.event.inputs.bootstrap_database_assets -cnotin @('true','True') -or
        $Context.event.inputs.version -cne $ReleaseVersion) {
        throw 'Private SQL bootstrap publication requires the explicit manual bootstrap input from this repository master workflow.'
    }
    return $Context.sha
}

function Expand-PrivateBootstrapSecret([string] $Encoded) {
    if (!$Encoded -or $Encoded.Length -gt 65536) { throw 'The existing private fixture secret is missing or exceeds its expected size.' }
    $buffer=$null; $decompressor=$null; $reader=$null
    try {
        $buffer=[IO.MemoryStream]::new([Convert]::FromBase64String($Encoded))
        $decompressor=[IO.Compression.BrotliStream]::new($buffer,[IO.Compression.CompressionMode]::Decompress)
        $reader=[IO.StreamReader]::new($decompressor,[Text.UTF8Encoding]::new($false,$true))
        $text=[Text.StringBuilder]::new(); $chars=[char[]]::new(4096)
        while (($count=$reader.Read($chars,0,$chars.Length)) -gt 0) {
            if ($text.Length+$count -gt 16777216) { throw 'oversized' }
            $null=$text.Append($chars,0,$count)
        }
        $contents=$text.ToString() | ConvertFrom-Json -AsHashtable -Depth 5
    } catch { throw 'The existing private fixture secret is not a supported bounded SQL manifest; content suppressed.' }
    finally { if ($reader) { $reader.Dispose() }; if ($decompressor) { $decompressor.Dispose() }; if ($buffer) { $buffer.Dispose() } }
    if ($contents -isnot [hashtable] -or !$contents.Count -or $contents.Count -gt $script:bootstrapAllowed.Count) { throw 'The bootstrap SQL manifest has an invalid file inventory.' }
    foreach ($entry in $contents.GetEnumerator()) {
        if ($entry.Key -cnotin $script:bootstrapAllowed -or $entry.Value -isnot [string] -or [string]::IsNullOrWhiteSpace($entry.Value)) {
            throw 'The bootstrap SQL manifest contains an unexpected path or invalid SQL file content.'
        }
    }
    foreach ($required in $script:bootstrapRequired) {
        if (!$contents.ContainsKey($required)) { throw "The private fixture secret is missing a required historical SQL asset: $required." }
    }
    return $contents
}

function New-PrivateBootstrapPackage([hashtable] $Contents,[string] $PackagePath,[string] $ReleaseVersion,[string] $Revision) {
    Assert-LocalArtifactVersion $ReleaseVersion
    if ($Revision -cnotmatch '^[a-f0-9]{40}$') { throw 'Bootstrap provenance needs an exact trusted workflow revision.' }
    $root=Assert-LocalArtifactPath $PackagePath
    if (Test-Path -LiteralPath $root) { throw 'Bootstrap package output must be a new directory.' }
    foreach ($path in $Contents.Keys) { if ($path -cnotin $script:bootstrapAllowed) { throw 'Unexpected bootstrap asset path.' } }
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    $files=@()
    foreach ($path in $Contents.Keys | Sort-Object -CaseSensitive) {
        $target=Resolve-LocalArtifactFile $root $path
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        [IO.File]::WriteAllText($target,$Contents[$path],[Text.UTF8Encoding]::new($false))
        $files+=[ordered]@{path=$path;sha256=(Get-FileHash -LiteralPath $target).Hash.ToLowerInvariant();size=(Get-Item -LiteralPath $target).Length}
    }
    [ordered]@{formatVersion=1;package='sengoku-database-bootstrap';packageVersion=$ReleaseVersion;artifactKind='legacy-sql-assets';
        sourceRevision=$Revision;sourceKind='existing-actions-fixture-secret';files=$files} |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $root 'manifest.json') -Encoding utf8NoBOM
    return Test-PrivateBootstrapPackage $root -ExpectedVersion $ReleaseVersion
}

function Test-PrivateBootstrapPackage([string] $PackagePath,[string] $ExpectedVersion,[string] $ExpectedManifestSha256) {
    $root=Assert-LocalArtifactPath $PackagePath
    if (!(Test-Path -LiteralPath $root -PathType Container)) { throw 'Bootstrap package directory is missing.' }
    $entries=@(Get-ChildItem -LiteralPath $root -Recurse -Force)
    if (@($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Bootstrap packages cannot contain links or reparse points.' }
    $manifestPath=Resolve-LocalArtifactFile $root 'manifest.json'
    if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw 'Bootstrap package manifest is missing.' }
    $hash=(Get-FileHash -LiteralPath $manifestPath).Hash.ToLowerInvariant()
    if ($ExpectedManifestSha256 -and ($ExpectedManifestSha256 -cnotmatch '^[a-f0-9]{64}$' -or $hash -cne $ExpectedManifestSha256)) { throw 'Bootstrap manifest does not match the reviewed hash.' }
    try { $manifest=Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable -Depth 8 }
    catch { throw 'Bootstrap package manifest is not valid JSON.' }
    if ($manifest -isnot [hashtable] -or $manifest.formatVersion -ne 1 -or $manifest.package -cne 'sengoku-database-bootstrap' -or
        $manifest.artifactKind -cne 'legacy-sql-assets' -or $manifest.sourceKind -cne 'existing-actions-fixture-secret' -or
        $manifest.sourceRevision -cnotmatch '^[a-f0-9]{40}$') { throw 'Unsupported bootstrap artifact kind or provenance.' }
    Assert-LocalArtifactVersion $manifest.packageVersion
    if ($ExpectedVersion -and $manifest.packageVersion -cne $ExpectedVersion) { throw 'Bootstrap version does not match the requested version.' }
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in @($manifest.files)) {
        if ($file -isnot [hashtable] -or $file.path -cnotin $script:bootstrapAllowed -or !$seen.Add($file.path) -or
            $file.sha256 -cnotmatch '^[a-f0-9]{64}$' -or $file.size -isnot [ValueType] -or [decimal]$file.size -le 0 -or [decimal]$file.size -ne [long]$file.size) {
            throw 'Bootstrap inventory contains an invalid or duplicate file.'
        }
        $path=Resolve-LocalArtifactFile $root $file.path
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -ne $file.size -or
            (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() -cne $file.sha256) { throw 'Bootstrap SQL file checksum or size validation failed.' }
    }
    foreach ($required in $script:bootstrapRequired) { if (!$seen.Contains($required)) { throw 'Bootstrap artifact is missing a required historical SQL asset.' } }
    foreach ($file in @($entries | Where-Object { !$_.PSIsContainer })) {
        $relative=[IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
        if ($relative -cne 'manifest.json' -and !$seen.Contains($relative)) { throw 'Bootstrap package contains an unlisted file.' }
    }
    return [pscustomobject]@{PackagePath=$root;Manifest=$manifest;ManifestSha256=$hash}
}

function Test-PrivateBootstrapVersion([string] $ReleaseVersion,[string] $Token) {
    $uri='https://feeds.dev.azure.com/BattleLedger/Sengoku/_apis/packaging/Feeds/sengoku-private/packages?protocolType=upack&packageNameQuery=sengoku-database-bootstrap&includeAllVersions=true&includeDeleted=true&$top=1000&api-version=7.1'
    $inventory=Invoke-SnapshotFeedRequest $uri $Token
    if ($null -eq $inventory.count -or $inventory.count -ge 1000 -or @($inventory.value).Count -ne $inventory.count) { throw 'Bootstrap package inventory is incomplete.' }
    $packages=@($inventory.value | Where-Object name -CEQ 'sengoku-database-bootstrap')
    $versions=@($packages | ForEach-Object versions | Where-Object version -CEQ $ReleaseVersion)
    if ($packages.Count -gt 1 -or $versions.Count -gt 1) { throw 'Bootstrap package inventory is ambiguous.' }
    if ($versions.Count -and $versions[0].isDeleted) { throw 'The immutable bootstrap version was deleted and cannot be reused.' }
    return $versions.Count -eq 1
}

function Invoke-PrivateBootstrapTransfer([string] $Operation,[string] $ReleaseVersion,[string] $Path,[string] $Token) {
    if ($Operation -cnotin @('download','publish')) { throw 'Unsupported bootstrap transfer.' }
    Assert-LocalArtifactVersion $ReleaseVersion
    $checked=Assert-LocalArtifactPath $Path
    $arguments=@('artifacts','universal',$Operation,'--organization','https://dev.azure.com/BattleLedger',
        '--project','Sengoku','--scope','project','--feed','sengoku-private','--name','sengoku-database-bootstrap','--version',$ReleaseVersion,
        '--path',$checked,'--only-show-errors','--output','none')
    Invoke-ArtifactToolFallback $arguments $Token { param($TransferArguments,$TransferEnvironment) $null=Invoke-SnapshotProcess az $TransferArguments -Environment $TransferEnvironment }
}

function Write-PrivateBootstrapEvidence($Artifact,[bool] $Existing,[string] $Directory) {
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    [ordered]@{formatVersion=1;package='sengoku-database-bootstrap';artifactKind='legacy-sql-assets';version=$Artifact.Manifest.packageVersion;
        sourceRevision=$Artifact.Manifest.sourceRevision;manifestSha256=$Artifact.ManifestSha256;verifiedExisting=$Existing} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Directory 'bootstrap-release.json') -Encoding utf8NoBOM
}

function Publish-PrivateBootstrap($Context,[string] $ReleaseVersion,[string] $Directory) {
    # Reject untrusted contexts before reading the private fixture secret or obtaining credentials.
    $revision=Assert-PrivateBootstrapContext $Context $ReleaseVersion
    $head=(Invoke-SnapshotProcess git @('-C',$snapshotRepo,'rev-parse','HEAD')).Trim()
    $dirty=Invoke-SnapshotProcess git @('-C',$snapshotRepo,'status','--porcelain')
    if ($head -cne $revision -or ![string]::IsNullOrWhiteSpace($dirty)) { throw 'Bootstrap publication requires a clean checkout of the exact trusted workflow revision.' }
    $contents=Expand-PrivateBootstrapSecret $env:PRIVATE_DATABASE_FIXTURES_B64
    $work=Get-SnapshotWorkRoot $Directory
    $attempt=Resolve-LocalArtifactFile $work ('publish-'+[Guid]::NewGuid().ToString('N'))
    $artifact=New-PrivateBootstrapPackage $contents (Join-Path $attempt 'package') $ReleaseVersion $revision
    $contents=$null; $token=$null
    try {
        $token=Get-SnapshotPublisherToken
        $existing=Test-PrivateBootstrapVersion $ReleaseVersion $token
        if (!$existing) { Invoke-PrivateBootstrapTransfer publish $ReleaseVersion $artifact.PackagePath $token }
        $verifiedPath=Join-Path $attempt 'verified'; New-Item -ItemType Directory -Path $verifiedPath | Out-Null
        Invoke-PrivateBootstrapTransfer download $ReleaseVersion $verifiedPath $token
        $verified=Test-PrivateBootstrapPackage $verifiedPath -ExpectedVersion $ReleaseVersion -ExpectedManifestSha256 $artifact.ManifestSha256
        Write-PrivateBootstrapEvidence $verified $existing (Join-Path $snapshotRepo 'artifacts/database-bootstrap-evidence')
        return $verified
    } finally { $token=$null; $contents=$null }
}

function Download-PrivateBootstrap([string] $ReleaseVersion,[string] $ExpectedHash,[string] $Directory,[string] $AssetTarget) {
    Assert-LocalArtifactVersion $ReleaseVersion
    if ($ExpectedHash -cnotmatch '^[a-f0-9]{64}$') { throw 'Download requires the exact manifest SHA256 from the reviewed bootstrap release evidence.' }
    $work=Get-SnapshotWorkRoot $Directory
    $cache=Resolve-LocalArtifactFile $work "downloads/$ReleaseVersion/$ExpectedHash"
    if (!(Test-Path -LiteralPath $cache)) {
        $stage=Resolve-LocalArtifactFile $work ('.download-'+[Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage -Force | Out-Null
        $token=$null
        try {
            $token=(Invoke-SnapshotProcess az @('account','get-access-token','--resource','499b84ac-1321-427f-aa17-267ca6975798','--query','accessToken','--output','tsv')).Trim()
            if (!$token) { throw 'A fresh current-login Entra token is required to download private bootstrap assets.' }
            if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::add-mask::$token" }
            Invoke-PrivateBootstrapTransfer download $ReleaseVersion $stage $token
            $null=Test-PrivateBootstrapPackage $stage -ExpectedVersion $ReleaseVersion -ExpectedManifestSha256 $ExpectedHash
            New-Item -ItemType Directory -Path (Split-Path $cache) -Force | Out-Null
            try { [IO.Directory]::Move($stage,$cache) }
            catch { if (!(Test-Path -LiteralPath $cache -PathType Container)) { throw }; $null=Test-PrivateBootstrapPackage $cache -ExpectedVersion $ReleaseVersion -ExpectedManifestSha256 $ExpectedHash }
        } finally {
            $token=$null
            if (Test-Path -LiteralPath $stage) {
                $checked=Assert-LocalArtifactPath $stage
                if ([IO.Path]::GetDirectoryName($checked) -cne $work -or [IO.Path]::GetFileName($checked) -notmatch '^\.download-[a-f0-9]{32}$') { throw 'Refusing unexpected bootstrap download cleanup.' }
                Remove-Item -LiteralPath $checked -Recurse -Force
            }
        }
    }
    $artifact=Test-PrivateBootstrapPackage $cache -ExpectedVersion $ReleaseVersion -ExpectedManifestSha256 $ExpectedHash
    $assets=Import-LocalDatabaseAssets -Artifact $artifact -DatabaseRoot $AssetTarget
    return [pscustomobject]@{PackagePath=$artifact.PackagePath;Manifest=$artifact.Manifest;ManifestSha256=$artifact.ManifestSha256;ImportedAssets=$assets.ImportedAssets;LocalOverrides=$assets.LocalOverrides}
}

if ($MyInvocation.InvocationName -eq '.') { return }
if (!$Action -or !$Version) { throw 'Action and exact Version are required.' }
if ($Action -eq 'Publish') {
    $context=@{actions=$env:GITHUB_ACTIONS;repository=$env:GITHUB_REPOSITORY;ref=$env:GITHUB_REF;eventName=$env:GITHUB_EVENT_NAME;sha=$env:GITHUB_SHA;
        event=(Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json)}
    $result=Publish-PrivateBootstrap $context $Version $WorkDirectory
    Write-Host 'Verified the private historical SQL bootstrap package. This package is not a QA database snapshot.'
    Write-Host "Version: $Version; manifest SHA256: $($result.ManifestSha256)"
} else {
    $result=Download-PrivateBootstrap $Version $ManifestSha256 $WorkDirectory $DatabaseRoot
    Write-Host "Verified historical private SQL assets: $($result.ImportedAssets.Count) imported; $($result.LocalOverrides.Count) local overrides preserved."
    $result
}
