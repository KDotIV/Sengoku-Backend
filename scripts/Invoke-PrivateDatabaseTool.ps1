#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('PublishSnapshot','ExportFixtures')][string] $Tool,
    [ValidateSet('Prepare','Publish')][string] $Phase,
    [string] $Version,
    [string] $SourceRevision,
    [string] $WorkDirectory='.local-e2e/database-release',
    [string] $OutputDirectory='.local-e2e/private-fixtures'
)
$ErrorActionPreference='Stop'
if ($Tool -eq 'PublishSnapshot' -and (!$Phase -or !$Version -or !$SourceRevision)) { throw 'Snapshot publication requires Phase, Version and SourceRevision.' }
$privateTools=& (Join-Path $PSScriptRoot 'Sync-PrivateDatabaseTools.ps1')
if ($Tool -eq 'PublishSnapshot') {
    & $privateTools.PublisherPath -Phase $Phase -Version $Version -SourceRevision $SourceRevision -WorkDirectory $WorkDirectory
} else {
    & $privateTools.ExporterPath -OutputDirectory $OutputDirectory
}
