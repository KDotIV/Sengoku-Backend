#requires -Version 7.4
param(
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$')][string] $Version,
    [string] $PackageDirectory
)
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path $PSScriptRoot -Parent
$feed = 'https://pkgs.dev.azure.com/BattleLedger/Sengoku/_packaging/sengoku-private/nuget/v3/index.json'
$feedApi = 'https://feeds.dev.azure.com/BattleLedger/Sengoku/_apis/packaging/Feeds/sengoku-private'
$publisherIdentity = '55ddc94a-4d13-65a4-a7e0-bd1a019e1c8a'
$ids = @('Sengoku.Observability','SengokuProvider.Library','SengokuDispatcher.Library')
function Request-Json([string] $Uri, [hashtable] $Headers) {
    try { Invoke-RestMethod -Uri $Uri -Headers $Headers -TimeoutSec 45 -MaximumRedirection 0 }
    catch { throw "Feed request failed with HTTP $([int]$_.Exception.Response.StatusCode); response suppressed." }
}
function Get-PublisherToken {
    $token = az account get-access-token --scope 'https://app.vssps.visualstudio.com/.default' --query accessToken -o tsv
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($token)) { throw 'Azure DevOps token acquisition failed.' }
    Write-Host "::add-mask::$token"
    return $token
}
function Get-PackagePublicationPlan([object[]] $Manifest, [hashtable] $PublishedPackages) {
    $upload = @(); $verified = @()
    foreach ($entry in $Manifest) {
        if (!$PublishedPackages.ContainsKey($entry.id)) { $upload += $entry.id; continue }
        $existing = $PublishedPackages[$entry.id]
        if ($existing.deleted -or !$existing.sha256 -or $existing.sha256 -cne $entry.sha256) {
            throw "Existing immutable package differs or was deleted: $($entry.id). No package may be overwritten."
        }
        $verified += $entry.id
    }
    return @{uploadIds=$upload;verifiedExistingIds=$verified}
}

if ($MyInvocation.InvocationName -eq '.') { return }
if (!$Version -or !$PackageDirectory) { throw 'Version and package directory are required.' }
. (Join-Path $PSScriptRoot 'Resolve-LibraryRelease.ps1')
$release = Get-CurrentLibraryReleasePlan $Version $true
if (!$release.ready -or !$release.publish -or $release.version -cne $Version) { throw "Release gate denied publication: $($release.reason)" }
Push-Location $repositoryRoot
$environmentNames = @('ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS',
    'ARTIFACTS_CREDENTIALPROVIDER_SESSIONTOKENCACHE_ENABLED','ARTIFACTS_CREDENTIALPROVIDER_MSAL_FILECACHE_ENABLED')
$oldEnvironment = @{}
foreach ($name in $environmentNames) { $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    if (@(git status --porcelain).Count) { throw 'Release checkout must be clean.' }
    $commit = (git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $commit -cne $release.sourceCommit) { throw 'Release source does not match the verified deployment commit.' }
    $PackageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path
    $manifestPath = Join-Path $PackageDirectory 'evidence/package-manifest.json'
    $manifest = @(Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json)
    $consumer = Get-Content -LiteralPath (Join-Path $PackageDirectory 'evidence/consumer-verification.json') -Raw | ConvertFrom-Json
    if ($consumer.version -ne $Version -or !$consumer.isolatedCaches -or $manifest.Count -ne 3 -or
        $consumer.packageManifestSha256 -ne (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()) { throw 'Verified release evidence is required.' }
    foreach ($id in $ids) {
        $entry = @($manifest | Where-Object id -EQ $id)
        $path = Join-Path $PackageDirectory "$id.$Version.nupkg"
        if ($entry.Count -ne 1 -or $entry[0].version -ne $Version -or $entry[0].sourceCommit -ne $commit -or $entry[0].workingTreeDirty -or
            $entry[0].sha256 -ne (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()) {
            throw "Package checksum, version or source mismatch: $id."
        }
    }
    $release | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $PackageDirectory 'evidence/deployment-verification.json')
    $token = Get-PublisherToken
    $headers = @{ Authorization = 'Bearer ' + $token }
    $identity = Request-Json 'https://dev.azure.com/BattleLedger/_apis/connectionData' $headers
    if ($identity.authenticatedUser.id -ne $publisherIdentity) { throw 'The authenticated identity is not the designated package publisher.' }
    $index = Request-Json $feed $headers
    $flat = ($index.resources | Where-Object { $_.'@type' -eq 'PackageBaseAddress/3.0.0' } | Select-Object -First 1).'@id'
    if (!$flat -or ([Uri]$flat).Scheme -ne 'https' -or ([Uri]$flat).Host -ne 'pkgs.dev.azure.com') { throw 'Unexpected package download endpoint.' }
    # Validate all existing bytes before uploading anything. This safely resumes a partial upload
    # and turns duplicate completion events into verified no-ops, without --skip-duplicate.
    $publishedPackages = @{}
    $isRelease = if ($Version.Contains('-')) { 'false' } else { 'true' }
    foreach ($id in $ids) {
        $existing = Request-Json ($feedApi + "/packages?packageNameQuery=$id&includeAllVersions=true&includeDeleted=true&isRelease=$isRelease&`$top=1000&api-version=7.1") $headers
        if ($null -eq $existing.count -or $existing.count -ge 1000 -or @($existing.value).Count -ne $existing.count) { throw 'Incomplete package inventory; collision checks must fail closed.' }
        $versions = @($existing.value | Where-Object name -EQ $id | ForEach-Object versions | Where-Object version -EQ $Version)
        if ($versions.Count -gt 1) { throw 'Ambiguous immutable package version.' }
        if ($versions.Count -eq 1) {
            if ($versions[0].isDeleted) { throw "Immutable version was deleted and cannot be reused: $id $Version." }
            $lower = $id.ToLowerInvariant(); $normalizedVersion = $Version.ToLowerInvariant()
            $url = $flat.TrimEnd('/') + "/$lower/$normalizedVersion/$lower.$normalizedVersion.nupkg"
            $download = Join-Path $PackageDirectory "$id.existing.nupkg"
            try {
                try { Invoke-WebRequest -Uri $url -Headers $headers -OutFile $download -TimeoutSec 60 -MaximumRedirection 5 }
                catch { throw "Existing package verification failed: $id; response suppressed." }
                $publishedPackages[$id] = @{deleted=$false;sha256=(Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash.ToLowerInvariant()}
            } finally { if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force } }
        }
    }
    $publication = Get-PackagePublicationPlan $manifest $publishedPackages
    $env:ARTIFACTS_CREDENTIALPROVIDER_SESSIONTOKENCACHE_ENABLED = 'false'
    $env:ARTIFACTS_CREDENTIALPROVIDER_MSAL_FILECACHE_ENABLED = 'false'
    $env:ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS = @{endpointCredentials=@(@{endpoint=$feed;username='sengoku-packages-publisher';password=$token})} | ConvertTo-Json -Compress -Depth 4
    foreach ($id in $ids | Where-Object { $_ -in $publication.uploadIds }) {
        # Server-side collisions still fail: never suppress a conflicting upload.
        dotnet nuget push (Join-Path $PackageDirectory "$id.$Version.nupkg") --source $feed --api-key AzureArtifacts --timeout 120
        if ($LASTEXITCODE -ne 0) { throw "Publishing $id failed. Rerun to verify existing bytes and complete the partial release; never overwrite a collision." }
    }
    $token = Get-PublisherToken
    $headers = @{ Authorization = 'Bearer ' + $token }
    $env:ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS = @{endpointCredentials=@(@{endpoint=$feed;username='sengoku-packages-publisher';password=$token})} | ConvertTo-Json -Compress -Depth 4
    & ./tests/Test-LibraryPackages.ps1 -Version $Version -PackageSource $feed -EvidenceDirectory (Join-Path $PackageDirectory 'evidence/private-feed')
    if ($LASTEXITCODE -ne 0) { throw 'Post-publish clean restore failed.' }
    $anonymousResults = @()
    foreach ($id in $ids) {
        $lower = $id.ToLowerInvariant()
        $url = $flat.TrimEnd('/') + "/$lower/$Version/$lower.$Version.nupkg"
        $anonymous = Invoke-WebRequest -Uri $url -SkipHttpErrorCheck -MaximumRedirection 0 -TimeoutSec 45
        if ([int]$anonymous.StatusCode -notin @(401,403)) { throw 'Anonymous package download was not denied.' }
        $anonymousResults += @{package=$id;status=[int]$anonymous.StatusCode}
    }
    @{version=$Version;sourceCommit=$commit;publisherIdentityId=$publisherIdentity;workflowRun=$env:GITHUB_RUN_ID;
        verifiedAtUtc=[DateTimeOffset]::UtcNow;publisherCleanRestore='passed';anonymousDownloads=$anonymousResults;
        uploadedPackages=@($publication.uploadIds);verifiedExistingPackages=@($publication.verifiedExistingIds);deployments=$release.deployments;
        readerCleanRestore='pending separate Junes validation';promotion='pending reader and negative-access acceptance'} |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $PackageDirectory 'evidence/publish-verification.json')
    Write-Output "Verified release: $($publication.uploadIds.Count) uploaded, $($publication.verifiedExistingIds.Count) identical existing packages. Clean restore and anonymous denial passed; consumer upgrades and promotion remain separate."
} finally {
    foreach ($name in $environmentNames) { [Environment]::SetEnvironmentVariable($name,$oldEnvironment[$name]) }
    $headers=$null; $token=$null
    Pop-Location
}
