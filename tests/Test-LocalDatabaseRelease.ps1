#Requires -Version 7.4
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot
. (Join-Path $repo 'scripts/Export-QaDatabaseSnapshot.ps1') -Version '1.2.3' -SourceRevision ('a'*40)
$work=Join-Path $repo ('.local-e2e/release-unit-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$script:checks=0
function Assert([bool] $Condition,[string] $Message) { if (!$Condition) { throw $Message }; $script:checks++ }
function Rejected([scriptblock] $Action,[string] $Message) {
    try { & $Action | Out-Null } catch { Assert ($_.Exception.Message -like "*$Message*") "Unexpected rejection: $($_.Exception.Message)"; return }
    throw "Expected rejection: $Message"
}
$marker='synthetic-secret-:with\escaping;value'
$goodConnection='Host=alexandia-qa.postgres.database.azure.com;Database=qa;Username=qa_reader;Password="'+$marker+'";SSL Mode=Require'
$settings=@([pscustomobject]@{name='ConnectionStrings__AlexandriaConnectionString';value=$goodConnection})
$legacy=@([pscustomobject]@{name='AlexandriaConnectionString';connectionString='Host=wrong.example;Database=prod;Username=unused;Password=unused'})
try {
    $mapped=Get-QaSnapshotConnection $settings $legacy
    Assert ($mapped.password -ceq $marker -and $mapped.host -ceq 'alexandia-qa.postgres.database.azure.com') 'Explicit QA settings must take precedence and preserve quoted passwords.'
    $fallback=@([pscustomobject]@{name='AlexandriaConnectionString';connectionString=$goodConnection})
    Assert ((Get-QaSnapshotConnection @() $fallback).database -ceq 'qa') 'Connection-string fallback must work when explicit settings are absent.'
    Rejected { Get-QaSnapshotConnection @() $legacy } 'restricted to the reviewed QA'
    Rejected { Get-QaSnapshotConnection @([pscustomobject]@{name='ConnectionStrings:AlexandriaConnectionString';value=$legacy[0].connectionString}) $fallback } 'restricted to the reviewed QA'
    Rejected { Get-QaSnapshotConnection ($settings+$settings) @() } 'unambiguous'
    Rejected { Get-QaSnapshotConnection @([pscustomobject]@{name=$settings[0].name;value=$goodConnection.Replace('Database=qa','Database=prod')}) @() } 'restricted to the reviewed QA'
    Rejected { Get-QaSnapshotConnection @([pscustomobject]@{name=$settings[0].name;value=$goodConnection+';Port=5433'}) @() } 'restricted to the reviewed QA'
    Rejected { Get-QaSnapshotConnection @([pscustomobject]@{name=$settings[0].name;value='not a connection'}) @() } 'value suppressed'
    $credentialDir=Join-Path $work 'credentials'
    Write-QaSnapshotCredentials $mapped $credentialDir
    $service=Get-Content (Join-Path $credentialDir 'qa.pg_service.conf') -Raw
    $passwordFile=Get-Content (Join-Path $credentialDir 'qa.pgpass') -Raw
    Assert ($service.Contains('default_transaction_read_only=on') -and $service.Contains('sslmode=verify-full')) 'Capture must enforce read-only transactions and verified TLS.'
    $roots=Get-Content (Join-Path $credentialDir 'qa-roots.pem') -Raw
    Assert ($roots.Contains('BEGIN CERTIFICATE') -and !$roots.Contains('PRIVATE KEY') -and $service.Contains('sslrootcert=/run/secrets/qa-roots.pem')) 'The container must receive only public certificates from the host trusted root store.'
    Assert ($passwordFile.Contains('synthetic-secret-\:with\\escaping;value')) 'libpq passwords must escape colon and backslash.'
    $testOwner=[Guid]::NewGuid().ToString('N')
    $captureArgs=Get-QaSnapshotCaptureArguments $credentialDir "sengoku-qa-capture-$testOwner" $testOwner
    Assert (!(($captureArgs -join ' ').Contains($marker)) -and !(($captureArgs -join ' ').Contains('qa_reader'))) 'Docker argv must not contain source credentials.'
    Assert ('--no-password' -in $captureArgs -and ($captureArgs -join ' ').Contains('umask 077')) 'Capture must be noninteractive and give libpq a private Linux credential copy.'
    Assert (($captureArgs -join ' ').Contains('pg_dump') -and !($captureArgs -join ' ').Contains('pg_restore')) 'Only the read-only dump tool may contact QA.'
    Assert ("sengoku-qa-capture-$testOwner" -in $captureArgs -and "io.sengoku.snapshot-capture.owner=$testOwner" -in $captureArgs) 'Capture containers require an invocation-specific name and ownership label.'
    Rejected { Get-QaSnapshotCaptureArguments $credentialDir 'unrelated-container' $testOwner } 'Invalid QA capture'
    foreach ($endpoint in @('unix:///var/run/docker.sock','npipe:////./pipe/dockerDesktopLinuxEngine','tcp://127.0.0.1:2375','tcp://[::1]:2375')) {
        Assert-QaSnapshotLocalDockerEndpoint $endpoint
        Assert $true 'A local Docker endpoint must be accepted.'
    }
    foreach ($endpoint in @('npipe:////remote-host/pipe/docker_engine','tcp://remote-host:2375','tcp://localhost.example:2375','unix://remote-host/socket','ssh://host')) {
        Rejected { Assert-QaSnapshotLocalDockerEndpoint $endpoint } 'requires a local Docker engine'
    }

    # Exercise real child-process environment scoping, suppression and timeouts without network access.
    $pwsh=(Get-Process -Id $PID).Path
    $oldEnvironment=$env:AZURE_DEVOPS_EXT_PAT
    $env:AZURE_DEVOPS_EXT_PAT='ambient-token-must-not-propagate'
    try {
        $child=Invoke-SnapshotProcess $pwsh @('-NoProfile','-NonInteractive','-Command','$env:AZURE_DEVOPS_EXT_PAT') -Environment @{AZURE_DEVOPS_EXT_PAT='short-lived-test-token'}
        Assert ($child.Trim() -ceq 'short-lived-test-token' -and $env:AZURE_DEVOPS_EXT_PAT -ceq 'ambient-token-must-not-propagate') 'Explicit child tokens must not modify the parent environment.'
        $empty=Invoke-SnapshotProcess $pwsh @('-NoProfile','-NonInteractive','-Command','$env:AZURE_DEVOPS_EXT_PAT')
        Assert ([string]::IsNullOrWhiteSpace($empty)) 'Ambient PAT credentials must not leak into unrelated child commands.'
        Rejected { Invoke-SnapshotProcess $pwsh @('-NoProfile','-NonInteractive','-Command','[Console]::Error.Write("private-sensitive-error"); exit 7') } 'private command output suppressed'
        Rejected { Invoke-SnapshotProcess $pwsh @('-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 10') -TimeoutSeconds 1 } 'timed out'
        Assert ($env:AZURE_DEVOPS_EXT_PAT -ceq 'ambient-token-must-not-propagate') 'Failure paths must leave parent credentials unchanged.'
        $scoped=Invoke-WithSnapshotFeedToken 'short-lived-test-token' { $env:AZURE_DEVOPS_EXT_PAT }
        Assert ($scoped -ceq 'short-lived-test-token' -and $env:AZURE_DEVOPS_EXT_PAT -ceq 'ambient-token-must-not-propagate') 'Pinned Sync must receive a scoped token and restore the original environment.'
        Rejected { Invoke-WithSnapshotFeedToken 'short-lived-test-token' { throw 'synthetic Sync failure' } } 'synthetic Sync failure'
        Assert ($env:AZURE_DEVOPS_EXT_PAT -ceq 'ambient-token-must-not-propagate') 'Failed pinned Sync must also restore its token environment.'
    } finally { $env:AZURE_DEVOPS_EXT_PAT=$oldEnvironment }

    # Feed absence is only a complete authenticated inventory with no matching version.
    $script:inventory=@{count=0;value=@()}
    function Invoke-SnapshotFeedRequest { param($Uri,$Token) if ($script:feedFailure) { throw 'feed unavailable' }; return $script:inventory }
    Assert (!(Test-SnapshotVersionExists '1.2.3' 'test-token')) 'An empty authenticated feed may create a new version.'
    $script:feedFailure=$true
    Rejected { Test-SnapshotVersionExists '1.2.3' 'test-token' } 'feed unavailable'
    $script:feedFailure=$false
    $script:inventory=@{count=2;value=@()}
    Rejected { Test-SnapshotVersionExists '1.2.3' 'test-token' } 'incomplete'
    $script:inventory=@{count=1;value=@(@{name='sengoku-local-database';versions=@(@{version='1.2.3';isDeleted=$true})})}
    Rejected { Test-SnapshotVersionExists '1.2.3' 'test-token' } 'deleted'
    $script:inventory.value[0].versions[0].isDeleted=$false
    Assert (Test-SnapshotVersionExists '1.2.3' 'test-token') 'A listed exact immutable version must be recognized.'

    # Gate checks must happen before publisher credentials or source access.
    $script:release=@{ready=$true;publish=$true;version='1.2.3';sourceCommit=('a'*40)}
    $script:commandCalls=@(); $script:dirty=''; $script:head='a'*40
    function Get-CurrentLibraryReleasePlan { param($RequestedVersion,$PublishRequested) return $script:release }
    function Invoke-SnapshotProcess { param($Command,$Arguments,$Environment=@{},$OutputPath,$TimeoutSeconds)
        $script:commandCalls+=,@{Command=$Command;Arguments=$Arguments;Environment=$Environment}
        if ($Command -eq 'git') { if ('rev-parse' -in $Arguments) { return $script:head }; return $script:dirty }
        throw 'Unexpected external command in gate test.'
    }
    $null=Assert-SnapshotRelease '1.2.3' ('a'*40)
    Assert ($commandCalls.Count -eq 2) 'Authorized releases must verify checkout source and cleanliness.'
    $script:release.ready=$false; $script:commandCalls=@()
    Rejected { Assert-SnapshotRelease '1.2.3' ('a'*40) } 'Both current deployment'
    Assert ($commandCalls.Count -eq 0) 'Failed deployment gates must reject before external commands.'
    $script:release.ready=$true; $script:dirty=' M changed.cs'
    Rejected { Assert-SnapshotRelease '1.2.3' ('a'*40) } 'clean and match'
    $script:dirty=''; $script:head='b'*40
    Rejected { Assert-SnapshotRelease '1.2.3' ('a'*40) } 'clean and match'
    $script:head='a'*40
    Rejected { Assert-SnapshotRelease '1.2.4' ('a'*40) } 'Both current deployment'

    # These are deliberately non-restorable package-metadata fixtures; Docker producer tests cover real dumps.
    $assets=Join-Path $work 'database'
    $assetNames=@('schema/local-baseline.sql','schema/local-seed.sql','schema/event-feed-calendar-current.sql','schema/event-feed-tables-before.sql','schema/event-feed-functions-before.sql',
        'migrations/001_bracket_processing.sql','migrations/002_bracket_matchup_keys.sql','migrations/003_bracket_runner_snapshots.sql','migrations/004_league_scoring.sql','migrations/005_CatalogIntegrity.sql',
        'migrations/006_PlayerIntakeOutbox.sql','migrations/007_RequestScheduler.sql',
        'migrations/20261006_user_startgg_profile.sql','migrations/20261009_user_authentication.sql','migrations/20261010_registration_bracket_e2e.sql','migrations/20261020_shared_event_feeds.sql','local/sanitize.sql','local/validate.sql')
    foreach ($name in $assetNames) { $path=Join-Path $assets $name; New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null; Set-Content $path '-- Synthetic release metadata test.' }
    Assert-SnapshotRequiredAssets $assets
    Remove-Item (Join-Path $assets 'migrations/004_league_scoring.sql')
    Rejected { Assert-SnapshotRequiredAssets $assets } '004_league_scoring.sql'
    Set-Content (Join-Path $assets 'migrations/004_league_scoring.sql') '-- Synthetic migration.'
    Remove-Item (Join-Path $assets 'migrations/005_CatalogIntegrity.sql')
    Rejected { Assert-SnapshotRequiredAssets $assets } '005_CatalogIntegrity.sql'
    Set-Content (Join-Path $assets 'migrations/005_CatalogIntegrity.sql') '-- Synthetic catalog migration.'
    Remove-Item -LiteralPath (Join-Path $assets 'migrations/007_RequestScheduler.sql')
    Rejected { Assert-SnapshotRequiredAssets $assets } '007_RequestScheduler.sql'
    Set-Content -LiteralPath (Join-Path $assets 'migrations/007_RequestScheduler.sql') -Value '-- Synthetic scheduler migration.'
    $dump=Join-Path $work 'source.dump'; [IO.File]::WriteAllText($dump,'PGDMPmetadata-test')
    $evidence=Join-Path $work 'evidence.json'
    @{formatVersion=1;datasetKind='sanitized-qa';policyVersion='qa-local-v1';sourceRevision=('a'*40);snapshotSha256=(Get-FileHash $dump).Hash.ToLowerInvariant();postgresMajor=18;validatedAt=[DateTimeOffset]::UtcNow.ToString('O');
        checks=@{restore='passed';credentials='passed';sessions='passed';destinations='passed';pendingWork='passed';syntheticAdmin='passed'}} | ConvertTo-Json | Set-Content $evidence
    $syntheticTools=Join-Path $work 'tools'; New-Item -ItemType Directory -Path $syntheticTools | Out-Null
    foreach ($name in @('Export-PrivateDatabaseFixtures.ps1','Publish-LocalDatabaseSnapshot.ps1')) { Set-Content -LiteralPath (Join-Path $syntheticTools $name) "throw 'Synthetic private tool must never be executed by release metadata tests.'" }
    $package=& (Join-Path $repo 'scripts/Export-LocalDatabaseArtifact.ps1') -SnapshotPath $dump -DatabaseRoot $assets -SanitizationEvidencePath $evidence -OutputDirectory (Join-Path $work 'source-package') -Version '1.2.3' -PolicyVersion 'qa-local-v1' -SourceRevision ('a'*40) -DatasetKind sanitized-qa -PrivateToolRoot $syntheticTools
    $script:packageSource=$package.PackagePath; $script:gateCalls=0; $script:publishCalls=0; $script:downloadCalls=0; $script:forceGateFailure=$false
    function Assert-SnapshotRelease { param($ReleaseVersion,$Revision) $script:gateCalls++; if ($script:forceGateFailure) { throw 'gate denied' }; return $script:release }
    function Get-SnapshotPublisherToken { return 'short-lived-test-token' }
    function Write-SnapshotReleaseEvidence { param($Artifact,$Directory,$Existing) $script:lastEvidence=@{Artifact=$Artifact;Existing=$Existing} }
    function Invoke-SnapshotProcess { param($Command,$Arguments,$Environment=@{},$OutputPath,$TimeoutSeconds)
        if ($Command -ne 'az' -or $Arguments[0] -ne 'artifacts') { throw 'Unexpected external command in publication test.' }
        Assert ($Environment.AZURE_DEVOPS_EXT_PAT -ceq 'short-lived-test-token') 'Universal CLI requires its explicit short-lived publisher token.'
        Assert (!(($Arguments -join ' ').Contains('short-lived-test-token'))) 'Token must never be in child command arguments.'
        if ($Arguments[2] -eq 'download') {
            $script:downloadCalls++; $target=$Arguments[[Array]::IndexOf($Arguments,'--path')+1]
            Get-ChildItem -LiteralPath $script:packageSource -Force | Copy-Item -Destination $target -Recurse
        } elseif ($Arguments[2] -eq 'publish') { $script:publishCalls++ } else { throw 'Unexpected universal operation.' }
    }
    $existingWork=Join-Path $work 'duplicate-release'
    $duplicate=Invoke-SnapshotRelease Prepare '1.2.3' ('a'*40) $existingWork
    Assert (!$duplicate.Required -and $publishCalls -eq 0 -and $downloadCalls -eq 1) 'Duplicate completion events must verify existing bytes and skip recapture/publication.'
    Assert (!(Test-Path (Join-Path $existingWork 'database'))) 'An existing release must skip asset bootstrap and therefore skip QA capture.'
    Rejected { Invoke-SnapshotRelease Prepare '1.2.3' ('b'*40) (Join-Path $work 'wrong-source') } 'different source revision'
    $script:forceGateFailure=$true
    $before=$downloadCalls
    Rejected { Invoke-SnapshotRelease Prepare '1.2.3' ('a'*40) (Join-Path $work 'gate-failure') } 'gate denied'
    Assert ($downloadCalls -eq $before) 'A failing release gate must prevent any feed download.'
    $script:forceGateFailure=$false
    $publishWork=Join-Path $work 'new-release'; New-Item -ItemType Directory $publishWork | Out-Null
    Copy-Item -LiteralPath $package.PackagePath -Destination (Join-Path $publishWork 'package') -Recurse
    $script:inventory=@{count=0;value=@()}; $before=$gateCalls
    $published=Invoke-SnapshotRelease Publish '1.2.3' ('a'*40) $publishWork
    Assert ($publishCalls -eq 1 -and $gateCalls -eq $before+2 -and !$lastEvidence.Existing) 'New publication must recheck the gate immediately before upload and verify its download.'
    $script:inventory=@{count=1;value=@(@{name='sengoku-local-database';versions=@(@{version='1.2.3';isDeleted=$false})})}
    $null=Invoke-SnapshotRelease Publish '1.2.3' ('a'*40) $publishWork
    Assert ($publishCalls -eq 1 -and $lastEvidence.Existing) 'Identical retry after upload must verify a no-op.'
    Add-Content (Join-Path $publishWork 'package/manifest.json') ' '
    Rejected { Invoke-SnapshotRelease Publish '1.2.3' ('a'*40) $publishWork } 'collision has different bytes'
    Assert ($publishCalls -eq 1) 'Immutable version collisions must never trigger an overwrite.'

    # Capture orchestration uses mock source/tool boundaries; no Azure or database connection is opened.
    $captureWork=Join-Path $work 'capture'; New-Item -ItemType Directory $captureWork | Out-Null
    Copy-Item -LiteralPath $assets -Destination (Join-Path $captureWork 'database') -Recurse
    $preparedPath=Join-Path $captureWork 'prepared.json'
    $prepared=@{version='1.2.3';sourceRevision=('a'*40);databaseRoot=(Join-Path $captureWork 'database')}
    $baselinePolicy='qa-schema-20261213-junes10-v8'
    $catalogPolicy='qa-schema-20261213-bracket-v9'
    $sourceReviewPolicy='qa-schema-20261213-junes11-v10'
    $registeredLivePolicy='qa-schema-20261213-junes13-v11'
    $exclusiveLivePolicy='qa-schema-20261213-junes14-v12'
    $bracketBroadcastPolicy='qa-schema-20261213-junes15-v13'
    $missedStartPolicy='qa-schema-20261218-junes16-v14'
    $lateRegistrationPolicy='qa-schema-20261219-junes17-v15'
    $pollingPolicy='qa-schema-20261219-junes19-v16'
    $categoryPolicy='qa-schema-20261219-junes20-v17'
    $operatorPolicy='qa-schema-20261220-junes23-v18'
    $reviewedPolicy='qa-schema-20261221-junes24-v19'
    $script:policyManifest=$package.Manifest
    function Get-QaSnapshotPolicyManifest { return $script:policyManifest }
    $script:captureCommands=@(); $script:producerFails=$false; $script:captureFailure=$null
    $script:captureRecord=$null; $script:captureRemovals=0; $script:wrongCaptureOwner=$false; $script:cleanupFails=$false
    $script:vaultResponse=ConvertTo-Json -InputObject $marker -Compress
    $readyJson=@{status='ready';revision=('a'*40)} | ConvertTo-Json -Compress
    $script:readyBody=$readyJson; $script:readyCodes=@(200); $script:readyCalls=0; $script:sleeps=0
    function Start-Sleep { param($Seconds) Assert ($Seconds -eq 5) 'Readiness retry delay must be bounded.'; $script:sleeps++ }
    function Invoke-WebRequest {
        [CmdletBinding()]
        param($Uri,$MaximumRedirection,[switch]$SkipHttpErrorCheck,$ConnectionTimeoutSeconds,$OperationTimeoutSeconds)
        Assert ($Uri -ceq 'https://sengoku-alexandria-qa.azurewebsites.net/health/ready' -and
            $MaximumRedirection -eq 0 -and $SkipHttpErrorCheck -and $ConnectionTimeoutSeconds -eq 15 -and
            $OperationTimeoutSeconds -eq 30) 'Only the fixed TLS Provider readiness probe is allowed, with bounded timeouts and no redirects.'
        $code=$script:readyCodes[[Math]::Min($script:readyCalls++, $script:readyCodes.Count-1)]
        if ($code -eq 0) { throw [Net.Http.HttpRequestException]::new('Synthetic transport failure') }
        return @{StatusCode=$code;Content=$script:readyBody}
    }
    function Invoke-QaSnapshotProducer { param($RawDump,$Assets,$ReleaseVersion,$PolicyVersion,$Revision,$Output)
        Assert (Test-Path $RawDump) 'Raw capture must exist only while the isolated sanitizer runs.'
        Assert ($PolicyVersion -ceq $reviewedPolicy) 'The producer must reuse the pinned policy version.'
        if ($script:producerFails) { throw 'synthetic sanitizer rejection' }
    }
    function Invoke-SnapshotProcess { param($Command,$Arguments,$Environment=@{},$OutputPath,$TimeoutSeconds)
        $script:captureCommands+=,@{Command=$Command;Arguments=$Arguments}
        if ($Command -eq 'docker' -and $Arguments[0] -eq 'context') { if ($Arguments[1] -eq 'show') { return 'default' }; return 'unix:///var/run/docker.sock' }
        if ($Command -eq 'az') {
            Assert (($Arguments -join ' ') -ceq 'keyvault secret show --vault-name bl-sengoku-backend-qa-kv --name sengoku-qa-snapshot-reader-password --query value --output json --only-show-errors') 'Read only the dedicated vault secret.'
            Assert ($TimeoutSeconds -eq 60) 'Bound the vault lookup.'
            if ($null -eq $script:vaultResponse) { throw "Synthetic denied access $marker" }
            return $script:vaultResponse
        }
        if ($Command -eq 'docker' -and $Arguments[0] -eq 'run') {
            $name=$Arguments[[Array]::IndexOf($Arguments,'--name')+1]
            $label=$Arguments[[Array]::IndexOf($Arguments,'--label')+1]
            $owner=$label.Substring('io.sengoku.snapshot-capture.owner='.Length)
            Assert ($name -ceq "sengoku-qa-capture-$owner") 'Each capture name must bind to its ownership label.'
            $script:captureRecord=@{Name=$name;Id=('c'*64);Owner=$(if ($script:wrongCaptureOwner) { 'd'*32 } else { $owner })}
            [IO.File]::WriteAllText($OutputPath,'PGDMPmockcapture')
            if ($script:captureFailure) { throw $script:captureFailure }
            $script:captureRecord=$null # Normal --rm completion removes the container.
            return
        }
        if ($Command -eq 'docker' -and $Arguments[0] -eq 'ps') {
            if (!$script:captureRecord) { return '' }
            Assert ("name=^/$($script:captureRecord.Name)$" -in $Arguments) 'Cleanup must query only the generated exact container name.'
            return $script:captureRecord.Id+'|'+$script:captureRecord.Owner
        }
        if ($Command -eq 'docker' -and $Arguments[0] -eq 'rm') {
            Assert ($Arguments[-1] -ceq $script:captureRecord.Id -and '--force' -in $Arguments -and '--volumes' -in $Arguments) 'Cleanup must remove the verified immutable container ID and its anonymous volumes.'
            if ($script:cleanupFails) { throw 'synthetic Docker cleanup unavailable' }
            $script:captureRemovals++; $script:captureRecord=$null
            return
        }
        throw 'Unexpected external command in capture test.'
    }
    foreach ($policy in @($null,'',42,'qa-schema-20261206-v1','qa-schema-20261207-catalog-v2',
            'qa-schema-20261212-player-outbox-v3','qa-schema-20261212-junes7-v4','qa-schema-20261212-scheduler-v5',
            'qa-schema-20261212-junes9-v6','qa-schema-20261212-junes9-v7','qa-schema-unreviewed-v8',
            'qa-schema-20261213-junes13-v12','qa-schema-20261213-junes14-v11','qa-schema-20261213-junes14-v13',
            'qa-schema-20261213-junes15-v12','qa-schema-20261213-junes15-v14','qa-schema-20261213-junes16-v13',
            'qa-schema-20261218-junes16-v13','qa-schema-20261218-junes16-v15','qa-schema-20261218-junes17-v14',
            'qa-schema-20261218-junes17-v15','qa-schema-20261219-junes17-v14','qa-schema-20261219-junes17-v16',
            'qa-schema-20261219-junes16-v15','qa-schema-20261219-junes18-v15',
            'qa-schema-20261218-junes19-v16','qa-schema-20261219-junes19-v15','qa-schema-20261219-junes19-v17',
            'qa-schema-20261219-junes18-v16','qa-schema-20261219-junes20-v16',
            'qa-schema-20261218-junes20-v17','qa-schema-20261219-junes20-v18','qa-schema-20261219-junes21-v17',
            'qa-schema-20261219-junes23-v18','qa-schema-20261220-junes23-v17','qa-schema-20261220-junes23-v19',
            'qa-schema-20261220-junes21-v18','qa-schema-20261220-junes22-v18','qa-schema-20261220-junes24-v18',
            'qa-schema-20261220-junes24-v19','qa-schema-20261221-junes24-v18','qa-schema-20261221-junes24-v20',
            'qa-schema-20261221-junes23-v19','qa-schema-20261221-junes25-v19',
            $baselinePolicy.Insert(2,[char]0x200B),$operatorPolicy.Insert(2,[char]0x200B),$reviewedPolicy.Insert(2,[char]0x200B),
            $baselinePolicy.ToUpperInvariant(),$sourceReviewPolicy.ToUpperInvariant(),
            $registeredLivePolicy.ToUpperInvariant(),@($registeredLivePolicy),
            $exclusiveLivePolicy.ToUpperInvariant(),@($exclusiveLivePolicy),
            $bracketBroadcastPolicy.ToUpperInvariant(),@($bracketBroadcastPolicy),
            $missedStartPolicy.ToUpperInvariant(),@($missedStartPolicy),
            $lateRegistrationPolicy.ToUpperInvariant(),@($lateRegistrationPolicy),
            $pollingPolicy.ToUpperInvariant(),@($pollingPolicy),
            $categoryPolicy.ToUpperInvariant(),@($categoryPolicy),
            $operatorPolicy.ToUpperInvariant(),@($operatorPolicy),
            $reviewedPolicy.ToUpperInvariant(),@($reviewedPolicy))) {
        if ($null -ne $policy) { $prepared.policyVersion=$policy }
        $prepared | ConvertTo-Json | Set-Content $preparedPath
        # A matching pin alone must never authorize an unreviewed policy.
        $script:policyManifest.sanitization.policyVersion=$policy
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'reviewed private policy covering Junes 010'
        Assert ($readyCalls -eq 0 -and $captureCommands.Count -eq 0) 'Unusable policies must stop before readiness, Key Vault and Docker.'
    }
    $prepared.policyVersion=$baselinePolicy
    $prepared | ConvertTo-Json | Set-Content $preparedPath
    $script:policyManifest.sanitization.policyVersion='qa-schema-20261212-junes9-v7'
    Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'does not match the reviewed database artifact'
    Assert ($readyCalls -eq 0 -and $captureCommands.Count -eq 0) 'A stale manifest must stop before readiness, Key Vault and Docker.'
    $script:policyManifest.sanitization.policyVersion=$baselinePolicy
    $allFiles=$script:policyManifest.files
    $script:policyManifest.files=@($allFiles | Where-Object path -CNE 'database/migrations/007_RequestScheduler.sql')
    Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } '007_RequestScheduler.sql'
    $script:policyManifest.files=$allFiles
    foreach ($name in 'local/sanitize.sql','local/validate.sql','migrations/007_RequestScheduler.sql') {
        $file=Join-Path $prepared.databaseRoot $name
        Add-Content -LiteralPath $file '-- simulated change after prepare'
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } "SQL does not match the pinned manifest for $name"
        Copy-Item -LiteralPath (Join-Path $assets $name) -Destination $file -Force
    }
    Assert-QaSnapshotPolicy (Get-Content $preparedPath -Raw | ConvertFrom-Json) $prepared.databaseRoot
    $catalogPath='migrations/008_JunesBracketCatalog.sql'
    $catalogFile=Join-Path $prepared.databaseRoot $catalogPath
    Set-Content -LiteralPath $catalogFile '-- Synthetic bracket catalog.'
    Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } '008 requires the reviewed bracket catalog policy'
    $catalogInventory=@($allFiles)+@(@{path="database/$catalogPath";sha256=(Get-FileHash -LiteralPath $catalogFile).Hash})
    foreach ($policy in $catalogPolicy,$sourceReviewPolicy,$registeredLivePolicy,$exclusiveLivePolicy,
            $bracketBroadcastPolicy,$missedStartPolicy,$lateRegistrationPolicy,$pollingPolicy,$categoryPolicy,
            $operatorPolicy,$reviewedPolicy) {
        # A prepared policy cannot get ahead of the pinned artifact, even with the same SQL inventory.
        $prepared.policyVersion=$policy
        $prepared | ConvertTo-Json | Set-Content $preparedPath
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'does not match the reviewed database artifact'
        $script:policyManifest.sanitization.policyVersion=$policy
        $script:policyManifest.files=$allFiles
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } '008_JunesBracketCatalog.sql'
        $script:policyManifest.files=$catalogInventory
        Add-Content -LiteralPath $catalogFile '-- Altered during preparation.'
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } '008_JunesBracketCatalog.sql'
        Remove-Item -LiteralPath $catalogFile
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } '008_JunesBracketCatalog.sql'
        Set-Content -LiteralPath $catalogFile '-- Synthetic bracket catalog.'
        Assert-QaSnapshotPolicy (Get-Content $preparedPath -Raw | ConvertFrom-Json) $prepared.databaseRoot
    }
    # Previously approved preparations must fail after the pin advances.
    foreach ($stalePolicy in $missedStartPolicy,$lateRegistrationPolicy,$pollingPolicy,$categoryPolicy,$operatorPolicy) {
        $prepared.policyVersion=$stalePolicy
        $prepared | ConvertTo-Json | Set-Content $preparedPath
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'does not match the reviewed database artifact'
    }
    $prepared.policyVersion=$reviewedPolicy
    $prepared | ConvertTo-Json | Set-Content $preparedPath
    foreach ($invalid in @(@($reviewedPolicy),$reviewedPolicy.Insert(2,[char]0x200B))) {
        $script:policyManifest.sanitization.policyVersion=$invalid
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'does not match the reviewed database artifact'
    }
    $script:policyManifest.sanitization.policyVersion=$reviewedPolicy
    foreach ($name in 'local/sanitize.sql','local/validate.sql') {
        $file=Join-Path $prepared.databaseRoot $name
        Add-Content -LiteralPath $file '-- Tampered after policy verification.'
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } "SQL does not match the pinned manifest for $name"
        Copy-Item -LiteralPath (Join-Path $assets $name) -Destination $file -Force
    }
    Assert ($readyCalls -eq 0 -and $captureCommands.Count -eq 0) 'A substituted policy must fail before hitting QA, the vault or Docker.'
    foreach ($code in @(204,302,403,503,0)) {
        $script:readyCodes=@($code); $script:readyCalls=0; $script:sleeps=0
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'QA readiness request failed'
        $expected=if ($code -in @(503,0)) { 3 } else { 1 }
        Assert ($readyCalls -eq $expected -and $sleeps -eq ($expected-1)) 'Only transient readiness failures can retry.'
    }
    $script:readyCodes=@(200)
    foreach ($body in @('not-json','{}',"[$readyJson]",$readyJson.Replace('ready','unready'),
            $readyJson.Replace('a'*40,'b'*40),$readyJson.Replace('"ready"','["ready"]'),$readyJson.Replace('"'+('a'*40)+'"','123'))) {
        $script:readyBody=$body; $script:readyCalls=0
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'did not confirm the exact snapshot revision'
        Assert ($readyCalls -eq 1) 'Invalid readiness responses and mismatched revisions must fail immediately.'
    }
    Assert (@($captureCommands|Where-Object { $_.Command -eq 'az' -or $_.Arguments[0] -eq 'run' }).Count -eq 0) 'No readiness failure may read the secret or start a dump.'
    $script:readyBody=$readyJson; $script:readyCodes=@(503,200); $script:readyCalls=0; $script:sleeps=0
    Assert-QaSnapshotLiveRevision ('a'*40)
    Assert ($readyCalls -eq 2 -and $sleeps -eq 1) 'A transient readiness failure may recover on the next attempt.'
    $reader=Get-QaSnapshotReader
    Assert ($reader.host -ceq 'alexandia-qa.postgres.database.azure.com' -and $reader.port -ceq '5432' -and
        $reader.database -ceq 'qa' -and $reader.username -ceq 'sengoku_qa_snapshot_reader' -and $reader.password -ceq $marker) 'Only a password may come from the vault.'
    foreach ($bad in @($null,'null','""','"   "','["secret"]','{"value":"other"}','"bad\nvalue"','"bad\rvalue"','"bad\u0000value"','not-json')) {
        $script:vaultResponse=$bad
        $start=$captureCommands.Count
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'Unable to load the QA snapshot reader password'
        $calls=@($captureCommands | Select-Object -Skip $start)
        Assert (@($calls|Where-Object Command -eq 'az').Count -eq 1 -and
            @($calls|Where-Object { $_.Command -eq 'docker' -and $_.Arguments[0] -eq 'run' }).Count -eq 0) 'Invalid secrets cannot start a dump or fall back to app settings.'
    }
    $script:vaultResponse=ConvertTo-Json -InputObject $marker -Compress
    Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork
    Assert (@(Get-ChildItem $captureWork -Filter 'qa-*.dump').Count -eq 0 -and @(Get-ChildItem $captureWork -Filter 'credentials-*').Count -eq 0) 'Successful capture must remove raw dumps and credential files.'
    $script:producerFails=$true
    Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'synthetic sanitizer rejection'
    Assert (@(Get-ChildItem $captureWork -Filter 'qa-*.dump').Count -eq 0 -and @(Get-ChildItem $captureWork -Filter 'credentials-*').Count -eq 0) 'Rejected sanitization must also remove raw dumps and credentials.'
    $script:producerFails=$false
    foreach ($failure in @('synthetic capture command failed','synthetic capture timed out')) {
        $script:captureFailure=$failure; $before=$captureRemovals
        Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } $failure
        Assert ($captureRemovals -eq $before+1 -and !$captureRecord) 'Failed or timed-out Docker clients must not leave a credential-bearing container.'
        Assert (@(Get-ChildItem $captureWork -Filter 'qa-*.dump').Count -eq 0 -and @(Get-ChildItem $captureWork -Filter 'credentials-*').Count -eq 0) 'Failed captures must remove host credentials and partial data.'
    }
    $script:wrongCaptureOwner=$true; $before=$captureRemovals
    Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'ownership changed'
    Assert ($captureRemovals -eq $before) 'Capture cleanup must not remove an unrelated replacement container.'
    Assert (@(Get-ChildItem $captureWork -Filter 'credentials-*').Count -eq 0) 'Ownership refusal must still remove source credentials.'
    $script:wrongCaptureOwner=$false; $script:cleanupFails=$true
    Rejected { Invoke-QaSnapshotCapture '1.2.3' ('a'*40) $captureWork } 'synthetic Docker cleanup unavailable'
    Assert (@(Get-ChildItem $captureWork -Filter 'qa-*.dump').Count -eq 0 -and @(Get-ChildItem $captureWork -Filter 'credentials-*').Count -eq 0) 'Unavailable Docker cleanup must still remove host source credentials and raw data.'
    $script:cleanupFails=$false; $script:captureFailure=$null; $script:captureRecord=$null
    Assert (!(($captureCommands | ConvertTo-Json -Depth 5).Contains($marker))) 'No capture command argument may expose a password.'
    $workflow=Get-Content (Join-Path $repo '.github/workflows/publish-libraries.yml') -Raw
    $snapshotJob=[regex]::Match($workflow,'(?ms)^  database-snapshot:\s*(.+?)(?=^  [\w-]+:|\z)').Groups[1].Value
    $logins=[regex]::Matches($snapshotJob,'(?ms)^      (?:- |  )uses: azure/login@.+?(?=^      - |\z)')
    Assert ($logins.Count -eq 3 -and $snapshotJob.Contains('id-token: write')) 'Prepare, capture and publish must use separate OIDC logins.'
    $publisherId='b33c99fb-812f-4eac-b0ee-20c6a146116e'
    Assert ($logins[0].Value.Contains("client-id: $publisherId") -and $logins[2].Value.Contains("client-id: $publisherId")) 'Only the publisher can prepare and publish private assets.'
    Assert ($logins[1].Value.Contains('client-id: 46265396-92a7-4521-83fe-17a02c8b9a90') -and
        $logins[1].Value.Contains('tenant-id: 22d4bb2e-1538-4fc1-a991-586254084c2e') -and
        $logins[1].Value.Contains('allow-no-subscriptions: true') -and
        $snapshotJob -notmatch 'subscription-id:|secrets\.AZURE_CLIENT_ID|client-secret:') 'QA capture must use the dedicated, passwordless snapshot identity.'
    $captureIndex=$snapshotJob.IndexOf('./scripts/Export-QaDatabaseSnapshot.ps1')
    Assert ($snapshotJob.IndexOf('-Phase Prepare') -gt $logins[0].Index -and
        $snapshotJob.IndexOf('-Phase Prepare') -lt $logins[1].Index -and
        $captureIndex -gt $logins[1].Index -and $captureIndex -lt $logins[2].Index -and
        $snapshotJob.IndexOf('-Phase Publish') -gt $logins[2].Index) 'Snapshot access must stay between publisher preparation and publisher restoration.'
    Assert ($workflow.Contains('needs: [gate, publish]') -and $workflow.Contains("vars.LOCAL_DATABASE_SNAPSHOTS_ENABLED == 'true'")) 'Snapshot CI must follow successful publication and the explicit bootstrap switch.'
    Assert ($workflow.Contains('path: artifacts/database-evidence/database-release.json')) 'Public evidence retention must contain only the specific hash/source report.'
    Write-Host "PASS $script:checks local database release checks (mocked cloud/database boundaries)."
} finally {
    $checked=[IO.Path]::GetFullPath($work); $parent=[IO.Path]::GetFullPath((Join-Path $repo '.local-e2e'))
    if ([IO.Path]::GetDirectoryName($checked) -cne $parent -or [IO.Path]::GetFileName($checked) -notmatch '^release-unit-[a-f0-9]{32}$') { throw 'Refusing unexpected release test cleanup.' }
    Remove-Item -LiteralPath $checked -Recurse -Force
}
