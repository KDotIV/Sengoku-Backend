#requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$')][string] $Version,
    [Parameter(Mandatory)][string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path $PSScriptRoot -Parent
Push-Location $repositoryRoot
try {
    $expectedSdk = (Get-Content -LiteralPath 'global.json' -Raw | ConvertFrom-Json).sdk.version
    if ((dotnet --version).Trim() -ne $expectedSdk) { throw "Use pinned SDK $expectedSdk." }
    $OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
    if (Test-Path -LiteralPath $OutputDirectory) { throw 'Use a new output directory; do not mix release artifacts.' }
    New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
    $commit = (git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Source commit is required.' }
    $commitTimestamp = (git show -s --format=%ct $commit).Trim()
    if ($LASTEXITCODE -ne 0 -or $commitTimestamp -notmatch '^[0-9]+$') { throw 'Source commit timestamp is required.' }
    foreach ($id in @('Sengoku.Observability','SengokuProvider.Library','SengokuDispatcher.Library')) {
        dotnet pack "$id/$id.csproj" -c Release "-p:SengokuPackageVersion=$Version" "-p:RepositoryCommit=$commit" "-p:DeterministicTimestamp=$commitTimestamp" -p:ContinuousIntegrationBuild=true -o $OutputDirectory
        if ($LASTEXITCODE -ne 0) { throw "Packing $id failed." }
    }
    & ./tests/Test-LibraryPackages.ps1 -Version $Version -PackageSource $OutputDirectory -PackageDirectory $OutputDirectory -EvidenceDirectory (Join-Path $OutputDirectory 'evidence') -ExpectedPackageTimestamp ([long]$commitTimestamp)
    if ($LASTEXITCODE -ne 0) { throw 'Package consumer verification failed.' }
    Write-Output "Validated private packages: $OutputDirectory"
} finally { Pop-Location }
