#Requires -Version 7.4
[CmdletBinding()]
param(
    [switch] $IncludeLauncherChecks,
    [ValidateSet('Debug','Release')][string] $Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$testId = [Guid]::NewGuid().ToString('N')
$testRoot = Join-Path $repo ('.local-e2e/docker-smoke-' + $testId)
$stateRoot = Join-Path $testRoot 'state'
$failedStateRoot = Join-Path $testRoot 'failed-state'
$producer = 'sengoku-snapshot-test-' + $testId
$image = 'postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328'
$dockerExecutable = @(Get-Command docker -CommandType Application -ErrorAction Stop)[0].Source
$lifecycle = Join-Path $repo 'scripts/LocalDatabase.ps1'
$composeFile = Join-Path $repo 'dev/database.compose.yml'
$checks = 0
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null

function Invoke-Docker([string[]] $Arguments, [switch] $AllowFailure) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $dockerExecutable
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $output = $stdout.GetAwaiter().GetResult().Trim()
        $errorText = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0 -and !$AllowFailure) { throw "Docker smoke command failed: $errorText" }
        return [pscustomobject]@{ ExitCode=$process.ExitCode; Output=$output }
    } finally { $process.Dispose() }
}
function Assert([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw "Docker smoke assertion failed: $Message" }
    $script:checks++
}
function Assert-Rejected([scriptblock] $Operation, [string] $Pattern) {
    $message = $null
    try { $null = & $Operation } catch { $message = $_.Exception.Message }
    Assert ($message -and $message -match $Pattern) ('Expected rejection: ' + $Pattern)
}
function State([string] $Directory = $stateRoot) {
    Get-Content -LiteralPath (Join-Path $Directory 'state.json') -Raw | ConvertFrom-Json -AsHashtable
}
function Container([string] $Directory = $stateRoot) {
    $metadata = State $Directory
    $id = (Invoke-Docker @('ps','-a','--filter',('label=com.docker.compose.project=' + $metadata.project),'--format','{{.ID}}')).Output
    Assert ($id -and $id -notmatch "`n") 'Exactly one database container belongs to this state.'
    return $id
}
function Query([string] $Sql) {
    (Invoke-Docker @('exec',(Container),'psql','--no-psqlrc','--set','ON_ERROR_STOP=1','--tuples-only','--no-align','--username','sengoku_local','--dbname','sengoku_local','--command',$Sql)).Output
}
function Package([string] $Version, [string] $Dump, [string] $Name) {
    $evidencePath = Join-Path $testRoot ($Name + '-evidence.json')
    # This tiny synthetic database contains only the fixed probe and test-admin row below.
    # It is a lifecycle test package, not an application schema or QA sanitization claim.
    @{
        formatVersion=1; datasetKind='synthetic'; policyVersion='docker-smoke-v1'
        sourceRevision=('0' * 40); snapshotSha256=(Get-FileHash -LiteralPath $Dump -Algorithm SHA256).Hash.ToLowerInvariant()
        postgresMajor=18; validatedAt=[DateTimeOffset]::UtcNow.ToString('O')
        checks=@{ restore='passed'; credentials='passed'; sessions='passed'; destinations='passed'; pendingWork='passed'; syntheticAdmin='passed' }
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $evidencePath
    & (Join-Path $repo 'scripts/Export-LocalDatabaseArtifact.ps1') -SnapshotPath $Dump -DatabaseRoot (Join-Path $testRoot 'sql') `
        -SanitizationEvidencePath $evidencePath -OutputDirectory (Join-Path $testRoot $Name) -Version $Version `
        -PolicyVersion 'docker-smoke-v1' -SourceRevision ('0' * 40) -DatasetKind synthetic
}
function Remove-OwnedTestDatabase([string] $Directory) {
    if (!(Test-Path -LiteralPath (Join-Path $Directory 'state.json'))) { return }
    $metadata = State $Directory
    if ($metadata.project -notmatch '^sengoku-local-[a-f0-9]{16}$' -or $metadata.ownerId -notmatch '^[a-f0-9]{32}$') { throw 'Invalid test cleanup ownership state.' }
    foreach ($containerId in ((Invoke-Docker @('ps','-a','--filter',('label=com.docker.compose.project=' + $metadata.project),'--format','{{.ID}}')).Output -split "`n" | Where-Object { $_ })) {
        $owner = (Invoke-Docker @('inspect','--format','{{index .Config.Labels "io.sengoku.local-db.owner"}}',$containerId)).Output
        if ($owner -ne $metadata.ownerId) { throw 'Refusing test cleanup of another container.' }
    }
    foreach ($resource in @(@('volume',($metadata.project + '_data')), @('network',($metadata.project + '_local')))) {
        $inspection = Invoke-Docker @($resource[0],'inspect',$resource[1]) -AllowFailure
        if ($inspection.ExitCode -eq 0) {
            $item = @($inspection.Output | ConvertFrom-Json)[0]
            if ($item.Labels.'io.sengoku.local-db.owner' -ne $metadata.ownerId -or $item.Labels.'com.docker.compose.project' -ne $metadata.project) {
                throw 'Refusing test cleanup of another volume or network.'
            }
        }
    }
    $null = Invoke-Docker @('compose','--project-name',$metadata.project,'--env-file',(Join-Path $Directory 'compose.env'),'--file',$composeFile,'down','--volumes','--remove-orphans')
}

try {
    New-Item -ItemType Directory -Path (Join-Path $testRoot 'sql') | Out-Null
    $secretPath = Join-Path $testRoot 'producer-password.txt'
    [IO.File]::WriteAllText($secretPath,[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24)))
    $null = Invoke-Docker @('run','--detach','--name',$producer,'--network','none','--label',('io.sengoku.smoke.owner=' + $testId),
        '--env','POSTGRES_DB=sengoku_local','--env','POSTGRES_USER=sengoku_local','--env','POSTGRES_PASSWORD_FILE=/run/secrets/password',
        '--mount',('type=bind,source=' + $secretPath + ',target=/run/secrets/password,readonly'),$image)
    $ready = $false
    for ($attempt = 0; $attempt -lt 45; $attempt++) {
        $ready = (Invoke-Docker @('exec',$producer,'pg_isready','--host','127.0.0.1','--username','sengoku_local','--dbname','sengoku_local') -AllowFailure).ExitCode -eq 0
        if ($ready) { break }
        Start-Sleep -Seconds 1
    }
    Assert $ready 'Synthetic snapshot producer starts.'
    $null = Invoke-Docker @('exec',$producer,'psql','--no-psqlrc','--set','ON_ERROR_STOP=1','--username','sengoku_local','--dbname','sengoku_local','--command',
        "CREATE TABLE scaffold_probe(id integer PRIMARY KEY, value text NOT NULL); INSERT INTO scaffold_probe VALUES (1,'original'); CREATE TABLE synthetic_identity(name text PRIMARY KEY, role text NOT NULL); INSERT INTO synthetic_identity VALUES ('test-admin','Admin');")
    $null = Invoke-Docker @('exec',$producer,'pg_dump','--format=custom','--no-owner','--no-privileges','--username','sengoku_local','--dbname','sengoku_local','--file=/tmp/snapshot.dump')
    $dumpPath = Join-Path $testRoot 'snapshot.dump'
    $null = Invoke-Docker @('cp',($producer + ':/tmp/snapshot.dump'),$dumpPath)
    $null = Invoke-Docker @('exec',$producer,'createdb','--username','sengoku_local','verification')
    $null = Invoke-Docker @('exec',$producer,'pg_restore','--exit-on-error','--single-transaction','--no-owner','--no-privileges','--username','sengoku_local','--dbname','verification','/tmp/snapshot.dump')
    $verified = (Invoke-Docker @('exec',$producer,'psql','--username','sengoku_local','--dbname','verification','--tuples-only','--no-align','--command',"SELECT value FROM scaffold_probe WHERE id=1;")).Output
    Assert ($verified -eq 'original') 'The test producer dump restores before packaging.'
    $package1 = Package '0.0.1-smoke' $dumpPath 'package-one'
    $package2 = Package '0.0.2-smoke' $dumpPath 'package-two'
    $first = & $lifecycle -Action Up -ArtifactPath $package1.PackagePath -StateDirectory $stateRoot -SkipHydration
    Assert ($first.Running -and $first.Initialized -and $first.Port -gt 0) 'Up returns a ready database and random port.'
    Assert ((Query 'SELECT value FROM scaffold_probe WHERE id=1;') -eq 'original') 'Snapshot rows are restored.'
    $client = [Net.Sockets.TcpClient]::new()
    try { $client.Connect('127.0.0.1',$first.Port); Assert $client.Connected 'Database is reachable on loopback.' } finally { $client.Dispose() }
    $settings = Get-Content -LiteralPath $first.SettingsPath -Raw | ConvertFrom-Json
    Assert ($settings.LocalDatabaseSnapshot.ManifestSha256 -eq $package1.ManifestSha256 -and $settings.LocalDatabaseSnapshot.PackageVersion -eq '0.0.1-smoke') 'Generated settings carry verified provenance.'
    if ($IncludeLauncherChecks) {
        & (Join-Path $PSScriptRoot 'Test-LocalDatabaseLauncher.ps1') -DatabaseSettings $first.SettingsPath -Configuration $Configuration
        Assert ((Query 'SELECT value FROM scaffold_probe WHERE id=1;') -eq 'original') 'Launcher validation leaves snapshot rows unchanged.'
    }
    $network = @((Invoke-Docker @('network','inspect',((State).project + '_local'))).Output | ConvertFrom-Json)[0]
    Assert ($network.Driver -eq 'bridge' -and !$network.Internal) 'Database uses a dedicated host-accessible bridge.'
    $null = Query "UPDATE scaffold_probe SET value='local-edit' WHERE id=1;"
    $reused = & $lifecycle -Action Up -ArtifactPath $package1.PackagePath -StateDirectory $stateRoot -SkipHydration
    Assert ((Query 'SELECT value FROM scaffold_probe WHERE id=1;') -eq 'local-edit') 'Repeated Up preserves edits.'
    $null = & $lifecycle -Action Stop -StateDirectory $stateRoot
    Assert (!(& $lifecycle -Action Status -StateDirectory $stateRoot).Running) 'Stop leaves the container stopped.'
    $restarted = & $lifecycle -Action Up -ArtifactPath $package1.PackagePath -StateDirectory $stateRoot -SkipHydration
    Assert ((Query 'SELECT value FROM scaffold_probe WHERE id=1;') -eq 'local-edit') 'Stop and Up preserve the volume.'
    Assert-Rejected { & $lifecycle -Action Up -ArtifactPath $package2.PackagePath -StateDirectory $stateRoot -SkipHydration } 'pinned snapshot changed'
    Assert ((Query 'SELECT value FROM scaffold_probe WHERE id=1;') -eq 'local-edit') 'Version mismatch preserves local data.'
    $savedState = State
    try {
        $wrongOwner = State
        $wrongOwner.ownerId = [Guid]::NewGuid().ToString('N')
        $wrongOwner | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stateRoot 'state.json')
        Assert-Rejected { & $lifecycle -Action Reset -ArtifactPath $package1.PackagePath -StateDirectory $stateRoot -SkipHydration } 'unexpected owner'
    } finally { $savedState | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stateRoot 'state.json') }
    $reset = & $lifecycle -Action Reset -ArtifactPath $package1.PackagePath -StateDirectory $stateRoot -SkipHydration
    Assert ((Query 'SELECT value FROM scaffold_probe WHERE id=1;') -eq 'original') 'Explicit reset restores the same snapshot offline.'
    $switched = & $lifecycle -Action Reset -ArtifactPath $package2.PackagePath -StateDirectory $stateRoot -SkipHydration
    Assert ($switched.DatasetVersion -eq '0.0.2-smoke' -and (Query 'SELECT value FROM scaffold_probe WHERE id=1;') -eq 'original') 'Explicit reset can switch versions.'
    [IO.File]::AppendAllText($package2.SnapshotPath,'tamper')
    Assert-Rejected { & $lifecycle -Action Up -ArtifactPath $package2.PackagePath -StateDirectory $stateRoot -SkipHydration } 'checksum or size'
    Assert ((Query 'SELECT value FROM scaffold_probe WHERE id=1;') -eq 'original') 'Tampered artifact does not touch the running database.'
    # Deliberately corrupt a custom-format body after its magic header and bind fresh test
    # metadata, proving pg_restore failure cannot create a reusable ready state.
    $invalidDump = Join-Path $testRoot 'invalid.dump'
    [IO.File]::WriteAllBytes($invalidDump,[Text.Encoding]::ASCII.GetBytes('PGDMPinvalid'))
    $invalidPackage = Package '0.0.3-smoke' $invalidDump 'invalid-package'
    Assert-Rejected { & $lifecycle -Action Up -ArtifactPath $invalidPackage.PackagePath -StateDirectory $failedStateRoot -SkipHydration } 'Snapshot restore failed'
    Assert (!(State $failedStateRoot).initialized) 'A failed restore remains uninitialized.'
    Assert (!(& $lifecycle -Action Status -StateDirectory $failedStateRoot).Running) 'A failed restore is stopped.'
    Assert-Rejected { & $lifecycle -Action Up -ArtifactPath $invalidPackage.PackagePath -StateDirectory $failedStateRoot -SkipHydration } 'earlier restore did not complete'
    # Ownership must also be enforced when no container remains to provide a label.
    # These resources are deliberately mismatched with their synthetic state file.
    $orphanRoot=Join-Path $testRoot 'orphan-state'
    New-Item -ItemType Directory -Path $orphanRoot | Out-Null
    $identity=if($IsWindows){$orphanRoot.ToLowerInvariant()}else{$orphanRoot}
    $orphanHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($identity))).ToLowerInvariant()
    $orphanProject='sengoku-local-'+$orphanHash.Substring(0,16)
    $orphanOwner=[Guid]::NewGuid().ToString('N')
    @{formatVersion=1;project=$orphanProject;ownerId=[Guid]::NewGuid().ToString('N');initialized=$false} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $orphanRoot 'state.json')
    foreach($resource in @(@('volume',($orphanProject+'_data')),@('network',($orphanProject+'_local')))) {
        $null=Invoke-Docker @($resource[0],'create','--label',("com.docker.compose.project=$orphanProject"),'--label',("io.sengoku.local-db.owner=$orphanOwner"),$resource[1])
        try {
            Assert-Rejected { & $lifecycle -Action Reset -ArtifactPath $package1.PackagePath -StateDirectory $orphanRoot -SkipHydration } 'unexpected ownership'
            $owner=(Invoke-Docker @($resource[0],'inspect','--format','{{index .Labels "io.sengoku.local-db.owner"}}',$resource[1])).Output
            Assert ($owner -eq $orphanOwner) 'Reset preserves an orphan resource with a different owner.'
        } finally {
            $owner=(Invoke-Docker @($resource[0],'inspect','--format','{{index .Labels "io.sengoku.local-db.owner"}}',$resource[1])).Output
            if($owner -ne $orphanOwner){throw 'Refusing cleanup of an unrelated orphan test resource.'}
            $null=Invoke-Docker @($resource[0],'rm',$resource[1])
        }
    }
    Write-Host "Local database Docker smoke passed ($checks assertions)."
} finally {
    Remove-OwnedTestDatabase $failedStateRoot
    Remove-OwnedTestDatabase $stateRoot
    $producerInspection = Invoke-Docker @('inspect','--format','{{index .Config.Labels "io.sengoku.smoke.owner"}}',$producer) -AllowFailure
    if ($producerInspection.ExitCode -eq 0) {
        if ($producerInspection.Output -ne $testId) { throw 'Refusing cleanup of an unrelated snapshot producer.' }
        $null = Invoke-Docker @('rm','--force','--volumes',$producer)
    }
}
