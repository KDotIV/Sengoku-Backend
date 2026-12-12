#requires -Version 7.4
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$')][string] $Version,
    [Parameter(Mandatory)][string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path $PSScriptRoot -Parent

function Assert-LibraryPackageSdk($Sdk, [string] $SelectedVersion) {
    $stableVersion = '\A[0-9]+\.[0-9]+\.[0-9]+\z'
    if ($Sdk.version -isnot [string] -or $Sdk.version -notmatch $stableVersion -or $SelectedVersion -notmatch $stableVersion) {
        throw 'Packaging requires a stable SDK version in global.json and from dotnet --version.'
    }
    if ($SelectedVersion -ceq $Sdk.version) { return }

    # Only latestPatch allows a different servicing level within the pinned feature band.
    $minimum = [version]$Sdk.version
    $selected = [version]$SelectedVersion
    if ($Sdk.rollForward -ne 'latestPatch' -or $selected -lt $minimum -or
        $selected.Major -ne $minimum.Major -or $selected.Minor -ne $minimum.Minor -or
        [Math]::Floor($selected.Build / 100) -ne [Math]::Floor($minimum.Build / 100)) {
        throw "Selected SDK $SelectedVersion does not satisfy the package SDK policy in global.json ($minimum, $($Sdk.rollForward))."
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }
Push-Location $repositoryRoot
try {
    $sdk = (Get-Content -LiteralPath 'global.json' -Raw | ConvertFrom-Json).sdk
    $resolvedSdk = dotnet --version
    if ($LASTEXITCODE -ne 0 -or $resolvedSdk -isnot [string]) { throw 'Could not resolve the package SDK from the repository root.' }
    Assert-LibraryPackageSdk $sdk $resolvedSdk.Trim()
    Write-Host "Packaging with .NET SDK $resolvedSdk."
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
