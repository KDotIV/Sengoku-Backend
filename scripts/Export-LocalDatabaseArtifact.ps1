#Requires -Version 7.4
<#
.SYNOPSIS
Packages an already sanitized and validated PostgreSQL dump for the private feed.
.DESCRIPTION
This script never connects to QA or production and does not sanitize a dump. The trusted
producer must perform the policy checks before generating sanitization evidence. Checksums
bind that evidence to the package; they do not independently prove sanitization.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $SnapshotPath,
    [Parameter(Mandatory)][string] $DatabaseRoot,
    [Parameter(Mandatory)][string] $SanitizationEvidencePath,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $PolicyVersion,
    [Parameter(Mandatory)][string] $SourceRevision,
    [Parameter(Mandatory)][ValidateSet('sanitized-qa','synthetic')][string] $DatasetKind,
    [string] $PrivateToolRoot,
    [switch] $Publish
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'LocalDatabaseArtifact.psm1') -Force
Assert-LocalArtifactVersion $Version
if ($SourceRevision -notmatch '^[a-fA-F0-9]{40}$') { throw 'SourceRevision must identify the full reviewed source commit.' }
if ($PolicyVersion -cnotmatch '^[a-z0-9][a-z0-9._-]{0,99}$') { throw 'PolicyVersion must identify the reviewed sanitization policy.' }
$snapshot = Assert-LocalArtifactPath $SnapshotPath
$evidence = Assert-LocalArtifactPath $SanitizationEvidencePath
$sqlRoot = Assert-LocalArtifactPath $DatabaseRoot
$destination = Assert-LocalArtifactPath $OutputDirectory
if (!(Test-Path -LiteralPath $snapshot -PathType Leaf) -or !(Test-Path -LiteralPath $evidence -PathType Leaf) -or
    !(Test-Path -LiteralPath $sqlRoot -PathType Container)) { throw 'A snapshot, validation evidence file and private SQL directory are required.' }
if (Test-Path -LiteralPath $destination) { throw 'The artifact output directory already exists. Choose a new version output directory.' }
$parent = Split-Path $destination
New-Item -ItemType Directory -Path $parent -Force | Out-Null
$staging = Resolve-LocalArtifactFile $parent ('.artifact-export-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    $sqlEntries = @(Get-ChildItem -LiteralPath $sqlRoot -Recurse -Force)
    if (@($sqlEntries | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count) { throw 'Private SQL assets must not contain symbolic links or reparse points.' }
    $inventory = [Collections.Generic.List[object]]::new()
    $copyItems = @(
        [pscustomobject]@{Source=$snapshot; Relative='snapshot.dump'},
        [pscustomobject]@{Source=$evidence; Relative='sanitization.json'}
    )
    foreach ($file in @($sqlEntries | Where-Object { !$_.PSIsContainer -and $_.Extension -ceq '.sql' })) {
        $relative = 'database/' + [IO.Path]::GetRelativePath($sqlRoot, $file.FullName).Replace('\','/')
        $copyItems += [pscustomobject]@{Source=$file.FullName; Relative=$relative}
    }
    if ($PrivateToolRoot) {
        $toolRoot=Assert-LocalArtifactPath $PrivateToolRoot
        foreach ($name in @('Export-PrivateDatabaseFixtures.ps1','Publish-LocalDatabaseSnapshot.ps1')) {
            $toolPath=Resolve-LocalArtifactFile $toolRoot $name
            if (!(Test-Path -LiteralPath $toolPath -PathType Leaf)) { throw "Missing reviewed private tool $name." }
            $copyItems += [pscustomobject]@{Source=$toolPath;Relative="tooling/$name"}
        }
    }
    foreach ($copy in $copyItems | Sort-Object Relative -CaseSensitive) {
        $target = Resolve-LocalArtifactFile $staging $copy.Relative
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        [IO.File]::Copy($copy.Source, $target, $false)
        $inventory.Add([ordered]@{path=$copy.Relative; sha256=(Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant(); size=(Get-Item -LiteralPath $target).Length})
    }
    $manifest = [ordered]@{
        formatVersion=1; packageVersion=$Version; sourceRevision=$SourceRevision; postgresMajor=18
        datasetKind=$DatasetKind; snapshotFile='snapshot.dump'
        sanitization=[ordered]@{policyVersion=$PolicyVersion; evidenceFile='sanitization.json'}
        files=$inventory.ToArray()
    }
    $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $staging 'manifest.json') -Encoding utf8NoBOM
    $null = Test-LocalDatabaseArtifact $staging -ExpectedVersion $Version
    $null = Assert-LocalArtifactPath $destination
    [IO.Directory]::Move($staging, $destination)
} finally {
    if (Test-Path -LiteralPath $staging) {
        $resolvedStage = Assert-LocalArtifactPath $staging
        $resolvedParent = Assert-LocalArtifactPath $parent
        if ([IO.Path]::GetDirectoryName($resolvedStage) -cne $resolvedParent -or
            [IO.Path]::GetFileName($resolvedStage) -notmatch '^\.artifact-export-[a-f0-9]{32}$') { throw 'Refusing to remove an unexpected export staging path.' }
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
$artifact = Test-LocalDatabaseArtifact $destination -ExpectedVersion $Version
if ($Publish) {
    Invoke-LocalArtifactTransfer -Operation Publish -Version $Version -Path $artifact.PackagePath
}
return $artifact
