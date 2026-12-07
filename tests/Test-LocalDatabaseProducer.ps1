#Requires -Version 7.4
#Requires -PSEdition Core
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Import-Module (Join-Path $repo 'scripts/LocalDatabaseArtifact.psm1') -Force
$owner = [Guid]::NewGuid().ToString('N')
$work = Assert-LocalArtifactPath (Join-Path $repo ".local-e2e/producer-tests/$owner")
New-Item -ItemType Directory -Path $work | Out-Null
$image = 'postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328'
$container = "sengoku-producer-test-$owner"
$label = "io.sengoku.snapshot-test.owner=$owner"
$docker = @(Get-Command docker -CommandType Application -ErrorAction Stop)[0].Source
$marker = "RAW-SYNTHETIC-SECRET-$owner"
$script:sequence = 0

function Docker([string[]] $Arguments, [switch] $AllowFailure) {
    $script:sequence++
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $docker
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $outTask = $process.StandardOutput.ReadToEndAsync()
        $errTask = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(180000)) { $process.Kill($true); throw 'Synthetic producer test Docker command timed out.' }
        $stdout = $outTask.GetAwaiter().GetResult()
        $stderr = $errTask.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $work "$script:sequence.stdout.log"),$stdout)
        [IO.File]::WriteAllText((Join-Path $work "$script:sequence.stderr.log"),$stderr)
        if ($process.ExitCode -ne 0 -and !$AllowFailure) { throw 'Synthetic producer test Docker command failed; private logs remain under .local-e2e.' }
        [pscustomobject]@{ ExitCode=$process.ExitCode; Output=$stdout.Trim() }
    } finally { $process.Dispose() }
}

function Assert([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

function Build([string] $Case, [string] $Sanitizer, [string] $Validator, [string] $ExpectedError = '') {
    $output = Join-Path $work $Case
    $lines = [Collections.Generic.List[object]]::new()
    $failure = $null
    try {
        & (Join-Path $repo 'scripts/Build-LocalDatabaseArtifact.ps1') -QaDumpPath (Join-Path $work 'source.dump') `
            -SanitizationSqlPath $Sanitizer -ValidationSqlPath $Validator -DatabaseRoot (Join-Path $work 'database') `
            -Version '0.0.1-synthetic' -PolicyVersion 'synthetic-test-v1' -SourceRevision ('1' * 40) `
            -DatasetKind synthetic -OutputDirectory $output -PrivateToolRoot (Join-Path $work 'tools') -DiscardPrivateDiagnostics 6>&1 | ForEach-Object { $lines.Add($_) }
    } catch { $failure = $_.Exception.Message }
    $visible = ($lines | Out-String) + $failure
    Assert (!$visible.Contains($marker)) 'Producer leaked raw fixture values to its output.'
    if ($ExpectedError) {
        Assert ($null -ne $failure -and $failure.Contains($ExpectedError)) "Expected rejection did not occur: $Case. Received: $failure"
        Assert (!(Test-Path -LiteralPath $output)) 'Rejected snapshot created a publishable output directory.'
        return
    }
    Assert ($null -eq $failure) "Synthetic producer case failed: $Case. $failure"
    $artifacts = @($lines | Where-Object { $null -ne $_.PSObject.Properties['PackagePath'] })
    Assert ($artifacts.Count -eq 1) 'Producer did not return exactly one artifact.'
    return $artifacts[0]
}

$beforeContainers = (Docker @('ps','-a','--filter','label=io.sengoku.snapshot-producer.owner','--format','{{.Names}}')).Output
$beforeNetworks = (Docker @('network','ls','--filter','label=io.sengoku.snapshot-producer.owner','--format','{{.Name}}')).Output
try {
    $schema = @'
CREATE TABLE accounts (id integer PRIMARY KEY, email text NOT NULL, password text NOT NULL, is_admin boolean NOT NULL);
CREATE TABLE sessions (token text NOT NULL);
CREATE TABLE destinations (ciphertext text NOT NULL);
CREATE TABLE pending_work (payload text NOT NULL);
CREATE TABLE catalog (id integer PRIMARY KEY, name text NOT NULL);
INSERT INTO accounts VALUES (42, 'raw-private@example.invalid', '__MARKER__', false);
INSERT INTO sessions VALUES ('__MARKER__');
INSERT INTO destinations VALUES ('__MARKER__');
INSERT INTO pending_work VALUES ('__MARKER__');
INSERT INTO catalog VALUES (1, 'Preserved test catalog');
'@.Replace('__MARKER__',$marker)
    $sanitize = @'
TRUNCATE accounts, sessions, destinations, pending_work;
INSERT INTO accounts VALUES (1, 'admin@localhost.invalid', 'synthetic-password-only', true);
'@
    $validate = @'
SELECT json_build_object(
 'credentials', (SELECT count(*) = 1 AND bool_and(email = 'admin@localhost.invalid' AND password = 'synthetic-password-only') FROM accounts),
 'sessions', NOT EXISTS(SELECT FROM sessions),
 'destinations', NOT EXISTS(SELECT FROM destinations),
 'pendingWork', NOT EXISTS(SELECT FROM pending_work),
 'syntheticAdmin', (SELECT count(*) = 1 FROM accounts WHERE id = 1 AND is_admin AND email = 'admin@localhost.invalid')
);
'@
    [IO.File]::WriteAllText((Join-Path $work 'source.sql'),$schema)
    [IO.File]::WriteAllText((Join-Path $work 'sanitize.sql'),$sanitize)
    [IO.File]::WriteAllText((Join-Path $work 'validate.sql'),$validate)
    [IO.File]::WriteAllText((Join-Path $work 'fail.sql'),("DO `$`$ BEGIN RAISE EXCEPTION '$marker'; END `$`$;"))
    [IO.File]::WriteAllText((Join-Path $work 'noop.sql'),'SELECT 1;')
    [IO.File]::WriteAllText((Join-Path $work 'incomplete-validation.sql'),"SELECT '{`"credentials`":true}'::json;")
    [IO.File]::WriteAllText((Join-Path $work 'duplicate-validation.sql'),"SELECT '{`"credentials`":false,`"credentials`":true,`"sessions`":true,`"destinations`":true,`"pendingWork`":true,`"syntheticAdmin`":true}';")
    New-Item -ItemType Directory -Path (Join-Path $work 'database/schema') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $work 'database/schema/synthetic.sql'),'SELECT 1; -- synthetic asset, not the private application schema')
    New-Item -ItemType Directory -Path (Join-Path $work 'tools') | Out-Null
    foreach ($name in @('Export-PrivateDatabaseFixtures.ps1','Publish-LocalDatabaseSnapshot.ps1')) {
        [IO.File]::WriteAllText((Join-Path $work "tools/$name"),"throw 'Synthetic packaged tools must not execute during production.'")
    }
    $null = Docker @('create','--name',$container,'--network','none','--label',$label,
        '--env','POSTGRES_HOST_AUTH_METHOD=trust','--env','POSTGRES_USER=sengoku_local','--env','POSTGRES_DB=sengoku_local_source',$image)
    $null = Docker @('start',$container)
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        $probe = Docker @('exec',$container,'pg_isready','--host=127.0.0.1','--username=sengoku_local','--dbname=sengoku_local_source') -AllowFailure
        if ($probe.ExitCode -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    Assert $ready 'Synthetic source database did not become ready.'
    $null = Docker @('cp',(Join-Path $work 'source.sql'),"${container}:/tmp/source.sql")
    $null = Docker @('exec',$container,'psql','--no-psqlrc','--set=ON_ERROR_STOP=1','--username=sengoku_local','--dbname=sengoku_local_source','--file=/tmp/source.sql')
    $null = Docker @('exec',$container,'pg_dump','--format=custom','--no-owner','--no-acl','--username=sengoku_local','--dbname=sengoku_local_source','--file=/tmp/source.dump')
    $null = Docker @('cp',"${container}:/tmp/source.dump",(Join-Path $work 'source.dump'))

    $artifact = Build 'passed' (Join-Path $work 'sanitize.sql') (Join-Path $work 'validate.sql')
    $verified = Test-LocalDatabaseArtifact $artifact.PackagePath -ExpectedVersion '0.0.1-synthetic'
    Assert ($verified.Manifest.datasetKind -ceq 'synthetic') 'Synthetic artifact was incorrectly labelled as QA-derived.'
    Assert (@($verified.Manifest.files | Where-Object { $_.path.StartsWith('tooling/') }).Count -eq 2) 'Recurring snapshot production must retain both explicitly supplied private tools.'
    $null = Docker @('cp',$artifact.SnapshotPath,"${container}:/tmp/final.dump")
    $null = Docker @('exec',$container,'createdb','--username=sengoku_local','--template=template0','sengoku_local_final')
    $null = Docker @('exec',$container,'pg_restore','--exit-on-error','--no-owner','--no-acl','--username=sengoku_local','--dbname=sengoku_local_final','/tmp/final.dump')
    $sql = "SELECT (SELECT count(*) = 1 FROM catalog WHERE name = 'Preserved test catalog') AND (SELECT count(*) = 1 FROM accounts WHERE is_admin AND password = 'synthetic-password-only') AND NOT EXISTS(SELECT FROM sessions) AND NOT EXISTS(SELECT FROM destinations) AND NOT EXISTS(SELECT FROM pending_work);"
    $checked = (Docker @('exec',$container,'psql','--no-psqlrc','--tuples-only','--no-align','--username=sengoku_local','--dbname=sengoku_local_final',"--command=$sql")).Output
    Assert ($checked -ceq 't') 'Sanitized artifact did not preserve catalog data and replace sensitive records.'
    $plainDump = (Docker @('exec',$container,'pg_dump','--no-owner','--no-acl','--username=sengoku_local','--dbname=sengoku_local_final')).Output
    Assert (!$plainDump.Contains($marker) -and !$plainDump.Contains('raw-private@example.invalid')) 'Raw synthetic data survived into the final artifact.'

    Build 'failed-policy' (Join-Path $work 'fail.sql') (Join-Path $work 'validate.sql') "stage 'sanitize' failed"
    Build 'failed-validation' (Join-Path $work 'noop.sql') (Join-Path $work 'validate.sql') "did not pass the 'credentials' category"
    Build 'incomplete-validation' (Join-Path $work 'sanitize.sql') (Join-Path $work 'incomplete-validation.sql') 'exactly the five required categories'
    Build 'duplicate-validation' (Join-Path $work 'sanitize.sql') (Join-Path $work 'duplicate-validation.sql') 'exactly the five required categories'
    $savedDockerHost = $env:DOCKER_HOST
    $savedDockerContext = $env:DOCKER_CONTEXT
    try {
        $env:DOCKER_CONTEXT = $null
        $env:DOCKER_HOST = 'tcp://remote.invalid:2375'
        Build 'remote-engine' (Join-Path $work 'sanitize.sql') (Join-Path $work 'validate.sql') 'requires a local Docker endpoint'
    } finally {
        $env:DOCKER_HOST = $savedDockerHost
        $env:DOCKER_CONTEXT = $savedDockerContext
    }
    Assert ((Docker @('ps','-a','--filter','label=io.sengoku.snapshot-producer.owner','--format','{{.Names}}')).Output -ceq $beforeContainers) 'Producer left a scratch container behind.'
    Assert ((Docker @('network','ls','--filter','label=io.sengoku.snapshot-producer.owner','--format','{{.Name}}')).Output -ceq $beforeNetworks) 'Producer left an isolated network behind.'
    Write-Host 'Passed snapshot production, restored-data checks, policy failure, false/incomplete/duplicate validation, remote-engine rejection, output privacy and Docker cleanup checks.'
} finally {
    $inspection = Docker @('inspect','--format','{{index .Config.Labels "io.sengoku.snapshot-test.owner"}}',$container) -AllowFailure
    if ($inspection.ExitCode -eq 0) {
        Assert ($inspection.Output -ceq $owner) 'Synthetic source container owner changed; refusing cleanup.'
        $null = Docker @('rm','--force','--volumes',$container)
    }
    # Preserve ignored synthetic fixtures/logs for diagnostics; do not delete any
    # supplied files, shared Docker resources, or another invocation's workspace.
}
