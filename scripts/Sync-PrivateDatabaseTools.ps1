#Requires -Version 7.4
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
Import-Module (Join-Path $PSScriptRoot 'LocalDatabaseArtifact.psm1') -Force
# Always use the checked-in exact manifest pin. No arbitrary artifact/tool path override.
$toolArtifact=& (Join-Path $PSScriptRoot 'Sync-LocalDatabaseArtifact.ps1') -SkipHydration
Import-LocalDatabaseTools -Artifact $toolArtifact -ScriptsRoot $PSScriptRoot
