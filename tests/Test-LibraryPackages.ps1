#requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$')][string] $Version,
    [Parameter(Mandatory)][string] $PackageSource,
    [string] $PackageDirectory,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [Nullable[long]] $ExpectedPackageTimestamp
)
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path $PSScriptRoot -Parent
$ids = @('Sengoku.Observability','SengokuProvider.Library','SengokuDispatcher.Library')
$dependencies = @{ 'Sengoku.Observability'=@(); 'SengokuProvider.Library'=@('Sengoku.Observability'); 'SengokuDispatcher.Library'=@('SengokuProvider.Library') }
function Invoke-Dotnet([string[]] $Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed ($LASTEXITCODE)." }
}
$EvidenceDirectory = [IO.Path]::GetFullPath($EvidenceDirectory)
New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
$manifest = @()
if ($PackageDirectory) {
    $PackageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path
    $packages = @(Get-ChildItem -LiteralPath $PackageDirectory -Filter '*.nupkg' -File)
    if ($packages.Count -ne 3) { throw 'Exactly three release packages are required.' }
    foreach ($id in $ids) {
        $path = Join-Path $PackageDirectory "$id.$Version.nupkg"
        $zip = [IO.Compression.ZipFile]::OpenRead($path)
        try {
            $allowed = @('[Content_Types].xml','_rels/.rels',"$id.nuspec","lib/net10.0/$id.dll",'README.md')
            foreach ($entry in $zip.Entries) {
                if ($null -ne $ExpectedPackageTimestamp) {
                    $expectedTime = [DateTimeOffset]::FromUnixTimeSeconds($ExpectedPackageTimestamp - ($ExpectedPackageTimestamp % 2)).UtcDateTime
                    if ($entry.LastWriteTime.DateTime.Ticks -ne $expectedTime.Ticks) { throw "Nondeterministic ZIP timestamp in ${id}: $($entry.FullName)" }
                }
                if ($entry.FullName -notin $allowed -and $entry.FullName -notmatch '^package/services/metadata/core-properties/(?:[a-f0-9]+|nuget)\.psmdcp$') {
                    throw "Unexpected package content in ${id}: $($entry.FullName)"
                }
            }
            if (!$zip.GetEntry("lib/net10.0/$id.dll") -or !$zip.GetEntry('README.md')) { throw "Missing assembly or README in $id." }
            $reader = [IO.StreamReader]::new($zip.GetEntry("$id.nuspec").Open())
            try { [xml] $nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
            $metadata = $nuspec.package.metadata
            if ($metadata.id -ne $id -or $metadata.version -ne $Version -or $metadata.repository.url -ne 'https://github.com/KDotIV/Sengoku-Backend') {
                throw "Incorrect package metadata for $id."
            }
            if (@($metadata.frameworkReferences.group.frameworkReference.name) -notcontains 'Microsoft.AspNetCore.App') {
                throw "Required ASP.NET Core framework reference is missing from $id."
            }
            $allDependencies = @($metadata.dependencies.group.dependency | Where-Object { $_ })
            $internalDependencies = @($allDependencies | Where-Object id -Like 'Sengoku*')
            if ((@($internalDependencies.id | Sort-Object) -join ',') -ne (@($dependencies[$id] | Sort-Object) -join ',')) {
                throw "Incorrect internal dependency graph for $id."
            }
            foreach ($dependency in $internalDependencies) {
                if ($dependency.version -notin @($Version,"[$Version]","[$Version, )")) { throw "Incorrect internal version for $($dependency.id)." }
            }
            $manifest += [ordered]@{ id=$id; version=$Version; sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant();
                sourceCommit=$metadata.repository.commit; workingTreeDirty=(@(git -C $repositoryRoot status --porcelain).Count -gt 0); files=@($zip.Entries.FullName); dependencies=@($allDependencies | ForEach-Object { @{id=$_.id;version=$_.version} }) }
        } finally { $zip.Dispose() }
    }
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'package-manifest.json')
}
if ($PackageSource -notmatch '^https://') { $PackageSource = (Resolve-Path -LiteralPath $PackageSource).Path }
if ($PackageSource -match '^https://' -and $PackageSource -ne 'https://pkgs.dev.azure.com/BattleLedger/Sengoku/_packaging/sengoku-private/nuget/v3/index.json') {
    throw 'Only the configured private feed or an explicit local package source is allowed.'
}
$escapedSource = [Security.SecurityElement]::Escape($PackageSource)
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('sengoku-package-consumers-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot | Out-Null
$envNames = @('NUGET_PACKAGES','NUGET_HTTP_CACHE_PATH','NUGET_PLUGINS_CACHE_PATH',
    'ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS','VSS_NUGET_EXTERNAL_FEED_ENDPOINTS',
    'ARTIFACTS_CREDENTIALPROVIDER_SESSIONTOKENCACHE_ENABLED','ARTIFACTS_CREDENTIALPROVIDER_MSAL_FILECACHE_ENABLED')
$oldEnvironment = @{}
foreach ($name in $envNames) { $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    $env:ARTIFACTS_CREDENTIALPROVIDER_SESSIONTOKENCACHE_ENABLED = 'false'
    $env:ARTIFACTS_CREDENTIALPROVIDER_MSAL_FILECACHE_ENABLED = 'false'
    foreach ($consumer in @('Provider','Dispatcher')) {
        $fixture = Join-Path $tempRoot $consumer
        New-Item -ItemType Directory -Path $fixture | Out-Null
        foreach ($file in @('Program.cs',"$consumer.csproj")) {
            Copy-Item -LiteralPath (Join-Path $repositoryRoot "tests/PackageConsumers/$consumer/$file") -Destination $fixture
        }
        Copy-Item -LiteralPath (Join-Path $repositoryRoot 'global.json') -Destination $fixture
        @"
<configuration><packageSources><clear />
<add key="SengokuPrivate" value="$escapedSource" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
</packageSources><packageSourceMapping>
<packageSource key="SengokuPrivate"><package pattern="Sengoku*" /></packageSource>
<packageSource key="nuget.org"><package pattern="*" /></packageSource>
</packageSourceMapping></configuration>
"@ | Set-Content -LiteralPath (Join-Path $fixture 'NuGet.Config')
        $env:NUGET_PACKAGES = Join-Path $tempRoot "cache/$consumer/packages"
        $env:NUGET_HTTP_CACHE_PATH = Join-Path $tempRoot "cache/$consumer/http"
        $env:NUGET_PLUGINS_CACHE_PATH = Join-Path $tempRoot "cache/$consumer/plugins"
        $env:ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS = $oldEnvironment['ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS']
        $env:VSS_NUGET_EXTERNAL_FEED_ENDPOINTS = $oldEnvironment['VSS_NUGET_EXTERNAL_FEED_ENDPOINTS']
        Push-Location $fixture
        try {
            Invoke-Dotnet @('restore',"$consumer.csproj",'--configfile','NuGet.Config','--no-http-cache',"-p:SengokuPackageVersion=$Version")
            $assets = Get-Content -LiteralPath 'obj/project.assets.json' -Raw | ConvertFrom-Json -AsHashtable
            if (@($assets.libraries.Values | Where-Object type -EQ 'project').Count) { throw 'Consumer resolved a source project.' }
            $expected = if ($consumer -eq 'Provider') { $ids[0..1] } else { $ids }
            foreach ($id in $expected) { if (!$assets.libraries.ContainsKey("$id/$Version")) { throw "Consumer did not resolve $id at $Version." } }
            if (@($assets.libraries.Keys | Where-Object { $_ -like 'Sengoku*' }).Count -ne $expected.Count) { throw 'Unexpected internal dependency in consumer graph.' }
            Invoke-Dotnet @('restore',"$consumer.csproj",'--configfile','NuGet.Config','--locked-mode','--force','--no-http-cache',"-p:SengokuPackageVersion=$Version")
            Copy-Item -LiteralPath 'packages.lock.json' -Destination (Join-Path $EvidenceDirectory "$consumer.packages.lock.json")
            # Build and execute the deployed output with feed credentials removed.
            $env:ARTIFACTS_CREDENTIALPROVIDER_EXTERNAL_FEED_ENDPOINTS = $null
            $env:VSS_NUGET_EXTERNAL_FEED_ENDPOINTS = $null
            Invoke-Dotnet @('publish',"$consumer.csproj",'-c','Release','--no-restore','-o','published',"-p:SengokuPackageVersion=$Version")
            Push-Location (Join-Path $fixture 'published')
            try { Invoke-Dotnet @("$consumer.dll") } finally { Pop-Location }
        } finally { Pop-Location }
    }
    $manifestHash = if ($PackageDirectory) { (Get-FileHash -LiteralPath (Join-Path $EvidenceDirectory 'package-manifest.json') -Algorithm SHA256).Hash.ToLowerInvariant() } else { $null }
    @{packageManifestSha256=$manifestHash;version=$Version;source=$PackageSource;verifiedAtUtc=[DateTimeOffset]::UtcNow;consumers=@('Provider','Dispatcher');
        isolatedCaches=$true;projectReferences=$false;runtimeFeedCredentials=$false;hostedWorkers=0} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'consumer-verification.json')
    Write-Output 'PASS package contents, dependency graph, isolated restores, locked restores and deployed minimal hosts.'
} finally {
    foreach ($name in $envNames) { [Environment]::SetEnvironmentVariable($name,$oldEnvironment[$name]) }
    $resolvedTemp = [IO.Path]::GetFullPath($tempRoot)
    $allowedTemp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if (!$resolvedTemp.StartsWith($allowedTemp,[StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolvedTemp) -notlike 'sengoku-package-consumers-*') { throw 'Unexpected cleanup path.' }
    Remove-Item -LiteralPath $resolvedTemp -Recurse -Force
}
