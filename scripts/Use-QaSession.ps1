#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Verify','Clear')][string] $Action = 'Verify',
    [AllowNull()][string] $SessionPath
)
$ErrorActionPreference = 'Stop'
$module = Import-Module (Join-Path $PSScriptRoot 'QaSession.psm1') -PassThru
if ($Action -eq 'Clear') {
    $removed = & $module { param($path) Remove-QaSessionHandoff -SessionPath $path } $SessionPath
    [pscustomobject]@{ Cleared=[bool]$removed }
} else {
    Invoke-QaSessionCheck -SessionPath $SessionPath
}
