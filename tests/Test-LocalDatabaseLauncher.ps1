#Requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string] $Configuration = 'Release',
    [string] $DatabaseSettings
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$testRoot = Join-Path $repo ('.local-e2e/launcher-smoke-' + [Guid]::NewGuid().ToString('N'))
$mockScripts = Join-Path $testRoot 'scripts'
$mockTests = Join-Path $testRoot 'tests'
New-Item -ItemType Directory -Path $mockScripts,$mockTests -Force | Out-Null
$pwsh = [Environment]::ProcessPath
$dotnet = @(Get-Command dotnet -CommandType Application -ErrorAction Stop)[0].Source
$harness = Join-Path $repo "tests/LocalEnvironment/bin/$Configuration/net10.0/LocalEnvironment.dll"
if (!(Test-Path -LiteralPath $harness)) { throw 'Build LocalEnvironment before running launcher checks.' }
$checks = 0
function Invoke-Child([string] $Executable, [string[]] $Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $Executable
    $start.WorkingDirectory = $repo
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw 'Launcher check exceeded its time limit; a preflight must not start hosts.'
        }
        return [pscustomobject]@{ ExitCode=$process.ExitCode; Output=($stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()) }
    } finally { $process.Dispose() }
}
function Assert([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw "Launcher check failed: $Message" }
    $script:checks++
}
function Rejected($Result, [string] $Pattern) {
    Assert ($Result.ExitCode -ne 0 -and $Result.Output -match $Pattern) "Expected rejection: $Pattern"
}
function Save-Settings([string] $Name, $Value) {
    $path = Join-Path $testRoot ($Name + '.json')
    $Value | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path
    return $path
}

# Test real launcher dispatch in a subprocess, replacing only its external boundaries.
Copy-Item -LiteralPath (Join-Path $repo 'scripts/Start-LocalEnvironment.ps1') -Destination $mockScripts
@'
param($Action,$ArtifactPath,$LockPath)
@{Action=$Action; ArtifactPath=$ArtifactPath; LockPath=$LockPath} | ConvertTo-Json | Set-Content -LiteralPath "$PSScriptRoot/../database-call.json"
[pscustomobject]@{SettingsPath="$PSScriptRoot/../snapshot-settings.json"}
'@ | Set-Content -LiteralPath (Join-Path $mockScripts 'LocalDatabase.ps1')
@'
param($DatabaseRuntime,$PostgresBin,$LiveStartggSettings,$Configuration,[switch]$NoBuild,[switch]$Serve,[switch]$Snapshot,$DatabaseSettings,$ArtifactPath,$LockPath)
@{Snapshot=[bool]$Snapshot; Serve=[bool]$Serve; Settings=$DatabaseSettings; ArtifactPath=$ArtifactPath; LockPath=$LockPath; Configuration=$Configuration} | ConvertTo-Json | Set-Content -LiteralPath "$PSScriptRoot/../harness-call.json"
exit 0
'@ | Set-Content -LiteralPath (Join-Path $mockTests 'Run-LocalTests.ps1')
$launcher = Join-Path $mockScripts 'Start-LocalEnvironment.ps1'
$result = Invoke-Child $pwsh @('-NoProfile','-File',$launcher,'-ArtifactPath','synthetic-artifact','-LockPath','pin.json','-NoBuild')
Assert ($result.ExitCode -eq 0) 'Default launcher dispatch completes.'
$databaseCall = Get-Content -LiteralPath (Join-Path $testRoot 'database-call.json') -Raw | ConvertFrom-Json
$harnessCall = Get-Content -LiteralPath (Join-Path $testRoot 'harness-call.json') -Raw | ConvertFrom-Json
Assert ($databaseCall.Action -eq 'Up' -and $databaseCall.ArtifactPath -eq 'synthetic-artifact' -and $databaseCall.LockPath -eq 'pin.json') 'Default launcher selects the snapshot lifecycle and forwards the artifact pin.'
Assert ($harnessCall.Snapshot -and $harnessCall.Serve -and $harnessCall.Settings.EndsWith('snapshot-settings.json')) 'Default launcher supplies snapshot settings with serve and snapshot flags.'
Remove-Item -LiteralPath (Join-Path $testRoot 'database-call.json')
$result = Invoke-Child $pwsh @('-NoProfile','-File',$launcher,'-Mode','Fixtures','-ArtifactPath','fixture-artifact','-NoBuild')
Assert ($result.ExitCode -eq 0 -and !(Test-Path -LiteralPath (Join-Path $testRoot 'database-call.json'))) 'Fixture mode does not initialize a persistent database.'
$harnessCall = Get-Content -LiteralPath (Join-Path $testRoot 'harness-call.json') -Raw | ConvertFrom-Json
Assert (!$harnessCall.Snapshot -and $harnessCall.Serve -and $harnessCall.ArtifactPath -eq 'fixture-artifact') 'Fixture mode forwards only the deterministic artifact request.'
Rejected (Invoke-Child $pwsh @('-NoProfile','-File',$launcher,'-DatabaseRuntime','Native')) 'Snapshot mode uses Docker'

# Exercise the real fixture preflight with just one historical asset missing. If hydration
# is accidentally skipped, the nonloopback sentinel is rejected before any database/tool.
Copy-Item -LiteralPath (Join-Path $repo 'tests/Run-LocalTests.ps1') -Destination (Join-Path $mockTests 'Run-LocalTests.ps1') -Force
@'
param($ArtifactPath,$LockPath)
Set-Content -LiteralPath "$PSScriptRoot/../hydration-requested.txt" -Value 'requested'
throw 'Synthetic historical fixture hydration requested.'
'@ | Set-Content -LiteralPath (Join-Path $mockScripts 'Sync-LocalDatabaseArtifact.ps1')
foreach ($asset in @('schema/local-baseline.sql','schema/local-seed.sql','schema/event-feed-calendar-current.sql','schema/event-feed-tables-before.sql',
    'migrations/001_bracket_processing.sql','migrations/002_bracket_matchup_keys.sql','migrations/003_bracket_runner_snapshots.sql','migrations/004_league_scoring.sql',
    'migrations/005_CatalogIntegrity.sql','migrations/006_PlayerIntakeOutbox.sql',
    'migrations/007_RequestScheduler.sql',
    'migrations/20261006_user_startgg_profile.sql','migrations/20261009_user_authentication.sql','migrations/20261010_registration_bracket_e2e.sql','migrations/20261020_shared_event_feeds.sql')) {
    $path=Join-Path $testRoot ('database/'+$asset)
    New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null
    Set-Content -LiteralPath $path -Value '-- Synthetic fixture preflight sentinel only.'
}
$historicalSettings=Save-Settings 'historical-hydration' @{ConnectionStrings=@{AlexandriaConnectionString='Host=never-connect.invalid;Database=sengoku_local'}}
Rejected (Invoke-Child $pwsh @('-NoProfile','-File',(Join-Path $mockTests 'Run-LocalTests.ps1'),'-Serve','-NoBuild','-DatabaseSettings',$historicalSettings)) 'Synthetic historical fixture hydration requested'
Assert (Test-Path -LiteralPath (Join-Path $testRoot 'hydration-requested.txt')) 'Missing historical function definitions trigger Sync even when the current baseline and migrations are present.'
Set-Content -LiteralPath (Join-Path $testRoot 'database/schema/event-feed-functions-before.sql') -Value '-- Synthetic fixture preflight sentinel only.'
foreach ($migration in '006_PlayerIntakeOutbox.sql','007_RequestScheduler.sql') {
    $path=Join-Path $testRoot ('database/migrations/'+$migration)
    Remove-Item -LiteralPath $path
    Rejected (Invoke-Child $pwsh @('-NoProfile','-File',(Join-Path $mockTests 'Run-LocalTests.ps1'),'-Serve','-NoBuild','-DatabaseSettings',$historicalSettings)) 'Synthetic historical fixture hydration requested'
    Set-Content -LiteralPath $path -Value '-- Synthetic fixture preflight sentinel only.'
}

$plain = @{ ConnectionStrings=@{ AlexandriaConnectionString='Host=127.0.0.1;Port=1;Database=sengoku_local;Username=unused;Password=unused;Timeout=1' } }
$plainPath = Save-Settings 'plain' $plain
$marked = @{ ConnectionStrings=$plain.ConnectionStrings; LocalDatabaseSnapshot=@{
    FormatVersion=1; PackageVersion='0.0.1-test'; ManifestSha256=('a' * 64); DatasetKind='synthetic'
    SourceRevision=('0' * 40); RestoreToken=[Guid]::NewGuid().ToString('N')
} }
$markedPath = Save-Settings 'marked' $marked
$runTests = Join-Path $repo 'tests/Run-LocalTests.ps1'
Rejected (Invoke-Child $pwsh @('-NoProfile','-File',$runTests,'-Snapshot','-NoBuild')) 'Snapshot mode requires'
Rejected (Invoke-Child $pwsh @('-NoProfile','-File',$runTests,'-Serve','-Snapshot','-DatabaseSettings',$plainPath,'-NoBuild')) 'Snapshot provenance is missing'
Rejected (Invoke-Child $pwsh @('-NoProfile','-File',$runTests,'-DatabaseSettings',$markedPath,'-NoBuild')) 'Persistent snapshot settings cannot be used'
Rejected (Invoke-Child $dotnet @($harness,$plainPath,'--snapshot','--validate-database')) 'Snapshot mode is serve-only'
Rejected (Invoke-Child $dotnet @($harness,$plainPath,'--serve','--snapshot','--validate-database')) 'Snapshot settings require'
Rejected (Invoke-Child $dotnet @($harness,$markedPath,'--validate-database')) 'Snapshot settings require'
$marked.LocalDatabaseSnapshot.RestoreToken = 'invalid'
$invalidPath = Save-Settings 'invalid' $marked
Rejected (Invoke-Child $dotnet @($harness,$invalidPath,'--serve','--snapshot','--validate-database')) 'Snapshot provenance is invalid'
$marked.LocalDatabaseSnapshot.RestoreToken = [Guid]::NewGuid().ToString('N')
$marked.LocalDatabaseSnapshot.FormatVersion = '1'
$invalidFormatPath = Save-Settings 'invalid-format' $marked
Rejected (Invoke-Child $dotnet @($harness,$invalidFormatPath,'--serve','--snapshot','--validate-database')) 'Snapshot provenance is invalid'
$remotePath = Save-Settings 'remote' @{ConnectionStrings=@{AlexandriaConnectionString='Host=qa.invalid;Database=sengoku_local;Username=unused;Password=unused;Timeout=1'}}
Rejected (Invoke-Child $dotnet @($harness,$remotePath,'--validate-database')) 'requires a loopback database'

if ($DatabaseSettings) {
    $supplied = Get-Content -LiteralPath $DatabaseSettings -Raw | ConvertFrom-Json -AsHashtable
    if (!$supplied.LocalDatabaseSnapshot) { throw 'The optional integration settings must describe an initialized snapshot.' }
    $result = Invoke-Child $dotnet @($harness,$DatabaseSettings,'--serve','--snapshot','--validate-database')
    Assert ($result.ExitCode -eq 0 -and $result.Output -match 'no setup or hosts were started') 'Valid database provenance passes without fixtures, seed writes or host startup.'
    $unmarkedPath = Save-Settings 'stripped-marker' @{ConnectionStrings=$supplied.ConnectionStrings}
    Rejected (Invoke-Child $dotnet @($harness,$unmarkedPath,'--validate-database')) 'persistent snapshot cannot be reseeded'
    foreach ($field in @('PackageVersion','ManifestSha256','DatasetKind','SourceRevision','RestoreToken')) {
        $changed = Get-Content -LiteralPath $DatabaseSettings -Raw | ConvertFrom-Json -AsHashtable
        $changed.LocalDatabaseSnapshot[$field] = if ($field -eq 'RestoreToken') { [Guid]::NewGuid().ToString('N') } else { 'mismatch' }
        $changedPath = Save-Settings ('changed-' + $field) $changed
        Rejected (Invoke-Child $dotnet @($harness,$changedPath,'--serve','--snapshot','--validate-database')) 'do not match the restored database'
    }
}
Write-Host "Local database launcher checks passed ($checks assertions)."
