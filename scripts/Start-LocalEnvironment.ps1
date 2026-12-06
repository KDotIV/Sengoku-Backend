param([ValidateSet('Auto','Native','Docker')][string] $DatabaseRuntime = 'Auto', [string] $PostgresBin, [string] $LiveStartggSettings)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/../tests/Run-LocalTests.ps1" -Serve -DatabaseRuntime $DatabaseRuntime -PostgresBin $PostgresBin -LiveStartggSettings $LiveStartggSettings
exit $LASTEXITCODE
