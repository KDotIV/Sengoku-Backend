#Requires -Version 7.4
[CmdletBinding()]
param(
    [string] $ArtifactPath,
    [string] $LockPath = (Join-Path $PSScriptRoot '../dev/local-database.lock.json'),
    [string] $CacheRoot = (Join-Path $PSScriptRoot '../.local-e2e/artifacts'),
    [string] $DatabaseRoot = (Join-Path $PSScriptRoot '../database'),
    [switch] $SkipHydration
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'LocalDatabaseArtifact.psm1') -Force

if ($ArtifactPath) {
    $artifact = Test-LocalDatabaseArtifact -PackagePath $ArtifactPath
} else {
    $lockFile = Assert-LocalArtifactPath $LockPath
    try { $pin = Get-Content -LiteralPath $lockFile -Raw | ConvertFrom-Json -AsHashtable }
    catch { throw 'Cannot read the local database artifact lock file.' }
    foreach ($key in @('formatVersion','organization','project','feed','package','version','manifestSha256','postgresMajor')) {
        if ($pin -isnot [hashtable] -or !$pin.ContainsKey($key)) { throw 'The local database artifact lock is incomplete.' }
    }
    if ($pin.formatVersion -ne 1 -or $pin.postgresMajor -ne 18 -or
        $pin.organization -cne 'https://dev.azure.com/BattleLedger' -or $pin.project -cne 'Sengoku' -or
        $pin.feed -cne 'sengoku-private' -or $pin.package -cne 'sengoku-local-database') {
        throw 'The local database lock must target the reviewed private Sengoku feed and PostgreSQL 18.'
    }
    if (!$pin.version -or !$pin.manifestSha256) {
        throw 'The initial private database package has not been published and pinned. Publish a validated package once and pin its version and manifest SHA256, or use -ArtifactPath for a local validated package.'
    }
    Assert-LocalArtifactVersion $pin.version
    if ($pin.manifestSha256 -cnotmatch '^[a-f0-9]{64}$') { throw 'The local database lock needs a lowercase manifest SHA256 pin.' }
    $cacheBase = Assert-LocalArtifactPath $CacheRoot
    $packageCache = Resolve-LocalArtifactFile $cacheBase $pin.package
    $cachedPath = Resolve-LocalArtifactFile $packageCache $pin.version
    if (Test-Path -LiteralPath $cachedPath) {
        # An already cached version works offline, but is checked on every use.
        $artifact = Test-LocalDatabaseArtifact $cachedPath -ExpectedVersion $pin.version -ExpectedManifestSha256 $pin.manifestSha256
    } else {
        if (!(Get-Command az -ErrorAction SilentlyContinue)) { throw 'Install Azure CLI with the azure-devops extension and sign in to download the pinned private database package.' }
        New-Item -ItemType Directory -Path $packageCache -Force | Out-Null
        $staging = Resolve-LocalArtifactFile $packageCache ('.staging-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $staging | Out-Null
        try {
            Invoke-LocalArtifactTransfer -Operation Download -Version $pin.version -Path $staging
            $null = Test-LocalDatabaseArtifact $staging -ExpectedVersion $pin.version -ExpectedManifestSha256 $pin.manifestSha256
            $null = Assert-LocalArtifactPath $cachedPath
            try { [IO.Directory]::Move($staging, $cachedPath) }
            catch {
                # Another downloader can finish first. Accept only the same verified pin.
                if (!(Test-Path -LiteralPath $cachedPath -PathType Container)) { throw }
                $null = Test-LocalDatabaseArtifact $cachedPath -ExpectedVersion $pin.version -ExpectedManifestSha256 $pin.manifestSha256
            }
            $artifact = Test-LocalDatabaseArtifact $cachedPath -ExpectedVersion $pin.version -ExpectedManifestSha256 $pin.manifestSha256
        } finally {
            if (Test-Path -LiteralPath $staging) {
                $resolvedStage = Assert-LocalArtifactPath $staging
                $resolvedParent = Assert-LocalArtifactPath $packageCache
                if ([IO.Path]::GetDirectoryName($resolvedStage) -cne $resolvedParent -or
                    [IO.Path]::GetFileName($resolvedStage) -notmatch '^\.staging-[a-f0-9]{32}$') { throw 'Refusing to remove an unexpected artifact staging path.' }
                Remove-Item -LiteralPath $resolvedStage -Recurse -Force
            }
        }
    }
}
$assets = if ($SkipHydration) { [pscustomobject]@{ ImportedAssets=@(); LocalOverrides=@() } }
    else { Import-LocalDatabaseAssets -Artifact $artifact -DatabaseRoot $DatabaseRoot }
if ($assets.LocalOverrides.Count) {
    Write-Host ('Preserved local SQL overrides: ' + ($assets.LocalOverrides -join ', '))
}
return [pscustomobject]@{
    PackagePath=$artifact.PackagePath; Manifest=$artifact.Manifest; ManifestSha256=$artifact.ManifestSha256
    SnapshotPath=$artifact.SnapshotPath; ImportedAssets=$assets.ImportedAssets; LocalOverrides=$assets.LocalOverrides
}
