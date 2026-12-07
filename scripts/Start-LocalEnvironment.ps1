param(
    [ValidateSet('Snapshot','Fixtures')][string] $Mode = 'Snapshot',
    [ValidateSet('Auto','Native','Docker')][string] $DatabaseRuntime = 'Docker',
    [string] $PostgresBin,
    [string] $LiveStartggSettings,
    [string] $ArtifactPath,
    [string] $LockPath,
    [ValidateSet('Debug','Release')][string] $Configuration = 'Debug',
    [switch] $NoBuild
)
$ErrorActionPreference = 'Stop'
$arguments = @{
    Serve = $true; DatabaseRuntime = $DatabaseRuntime; PostgresBin = $PostgresBin
    LiveStartggSettings = $LiveStartggSettings; Configuration = $Configuration; NoBuild = $NoBuild
}
if ($Mode -eq 'Snapshot') {
    if ($DatabaseRuntime -eq 'Native' -or $PostgresBin) { throw 'Snapshot mode uses Docker. Use -Mode Fixtures for a disposable native database.' }
    $databaseArguments = @{ Action = 'Up' }
    if ($ArtifactPath) { $databaseArguments.ArtifactPath = $ArtifactPath }
    if ($LockPath) { $databaseArguments.LockPath = $LockPath }
    $database = & "$PSScriptRoot/LocalDatabase.ps1" @databaseArguments
    $arguments.DatabaseSettings = $database.SettingsPath
    $arguments.Snapshot = $true
} else {
    if ($ArtifactPath) { $arguments.ArtifactPath = $ArtifactPath }
    if ($LockPath) { $arguments.LockPath = $LockPath }
}
& "$PSScriptRoot/../tests/Run-LocalTests.ps1" @arguments
exit $LASTEXITCODE
