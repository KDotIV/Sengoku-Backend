#Requires -Version 7.4
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot
$syncScript = Join-Path $repoRoot 'scripts/Sync-LocalDatabaseArtifact.ps1'
$exportScript = Join-Path $repoRoot 'scripts/Export-LocalDatabaseArtifact.ps1'
Import-Module (Join-Path $repoRoot 'scripts/LocalDatabaseArtifact.psm1') -Force
$testRoot = Join-Path $repoRoot ('.local-e2e/artifact-unit-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
$script:assertions = 0
function Assert-That([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
    $script:assertions++
}
function Assert-Rejected([scriptblock] $Action, [string] $ExpectedMessage) {
    try { & $Action | Out-Null } catch {
        if ($_.Exception.Message -notlike "*$ExpectedMessage*") { throw "Wrong rejection: $($_.Exception.Message)" }
        $script:assertions++
        return
    }
    throw "Expected rejection: $ExpectedMessage"
}
function Write-Json($Value, [string] $Path) { $Value | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $Path -Encoding utf8NoBOM }
function Copy-Package([string] $Name) {
    $target = Join-Path $testRoot $Name
    Copy-Item -LiteralPath $script:validPackage.PackagePath -Destination $target -Recurse
    return $target
}
function Change-Manifest([string] $Path, [scriptblock] $Change) {
    $manifestFile = Join-Path $Path 'manifest.json'
    $manifest = Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json -AsHashtable
    & $Change $manifest
    Write-Json $manifest $manifestFile
}
$previousAz = Get-Item Function:global:az -ErrorAction SilentlyContinue
$previousToken=$env:AZURE_DEVOPS_EXT_PAT
$previousPatVariable=$env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR
$previousGitHubActions=$env:GITHUB_ACTIONS
$overrideNames=@('AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_URL','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_VERSION')
$previousOverrides=@{}
foreach ($name in $overrideNames) { $previousOverrides[$name]=[Environment]::GetEnvironmentVariable($name) }
try {
    $source = Join-Path $testRoot 'source'
    $sql = Join-Path $source 'database'
    New-Item -ItemType Directory -Path (Join-Path $sql 'schema'),(Join-Path $sql 'migrations') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $sql 'schema/local-baseline.sql') -Value '-- Synthetic metadata contract test only.'
    Set-Content -LiteralPath (Join-Path $sql 'migrations/004_league_scoring.sql') -Value '-- Packaged synthetic migration.'
    $dump = Join-Path $source 'input.dump'
    # The real Docker smoke test verifies pg_restore. This fixture exercises package integrity only.
    [IO.File]::WriteAllBytes($dump,[Text.Encoding]::ASCII.GetBytes('PGDMP-synthetic-metadata-test'))
    $evidencePath = Join-Path $source 'evidence.json'
    $evidence = [ordered]@{
        formatVersion=1; datasetKind='synthetic'; policyVersion='synthetic-test-v1'
        sourceRevision=('a' * 40); snapshotSha256=(Get-FileHash $dump -Algorithm SHA256).Hash.ToLowerInvariant()
        postgresMajor=18; validatedAt=[DateTime]::UtcNow.ToString('o')
        checks=[ordered]@{restore='passed';credentials='passed';sessions='passed';destinations='passed';pendingWork='passed';syntheticAdmin='passed'}
    }
    Write-Json $evidence $evidencePath
    $exportArgs = @{
        SnapshotPath=$dump; DatabaseRoot=$sql; SanitizationEvidencePath=$evidencePath
        OutputDirectory=(Join-Path $testRoot 'valid'); Version='1.2.3'; PolicyVersion='synthetic-test-v1'
        SourceRevision=('a' * 40); DatasetKind='synthetic'
    }
    $script:validPackage = & $exportScript @exportArgs
    Assert-Rejected { Assert-LocalArtifactVersion '1.0.0-RC.1' } 'exact lowercase'
    Assert-That ($validPackage.Manifest.packageVersion -ceq '1.2.3') 'Export must preserve the exact version.'
    Assert-That ($validPackage.Manifest.files.Count -eq 4) 'Export must inventory the dump, evidence and SQL assets.'
    $null = Test-LocalDatabaseArtifact $validPackage.PackagePath -ExpectedVersion '1.2.3' -ExpectedManifestSha256 $validPackage.ManifestSha256
    Assert-Rejected { Test-LocalDatabaseArtifact $validPackage.PackagePath -ExpectedVersion '1.2.4' } 'version does not match'
    Assert-Rejected { Test-LocalDatabaseArtifact $validPackage.PackagePath -ExpectedManifestSha256 ('0' * 64) } 'manifest does not match'
    Assert-Rejected { & $exportScript @exportArgs } 'already exists'
    $invalidPolicy=Copy-Package 'trailing-line-break'
    Change-Manifest $invalidPolicy { param($m) $m.sanitization.policyVersion+="`n" }
    Assert-Rejected { Test-LocalDatabaseArtifact $invalidPolicy } 'sanitization policy and evidence are required'

    # Every catalog policy needs a nonempty 008, even when the dump predates that migration.
    $catalogArgs=$exportArgs.Clone()
    $catalogArgs.SanitizationEvidencePath=Join-Path $source 'catalog-evidence.json'
    $catalogEvidence=Get-Content $evidencePath -Raw | ConvertFrom-Json
    foreach ($catalogPolicy in @('qa-schema-20261213-bracket-v9','qa-schema-20261213-junes11-v10',
            'qa-schema-20261213-junes13-v11','qa-schema-20261213-junes14-v12','qa-schema-20261213-junes15-v13',
            'qa-schema-20261218-junes16-v14','qa-schema-20261219-junes17-v15','qa-schema-20261219-junes19-v16',
            'qa-schema-20261219-junes20-v17','qa-schema-20261220-junes23-v18','qa-schema-20261221-junes24-v19')) {
        $catalogArgs.DatabaseRoot=Join-Path $source $catalogPolicy
        Copy-Item -LiteralPath $sql -Destination $catalogArgs.DatabaseRoot -Recurse
        $catalogArgs.OutputDirectory=Join-Path $testRoot $catalogPolicy
        $catalogArgs.PolicyVersion=$catalogPolicy
        $catalogEvidence.policyVersion=$catalogPolicy
        Write-Json $catalogEvidence $catalogArgs.SanitizationEvidencePath
        Assert-Rejected { & $exportScript @catalogArgs } '008_JunesBracketCatalog.sql'

        $catalogFile=Join-Path $catalogArgs.DatabaseRoot 'migrations/008_JunesBracketCatalog.sql'
        [IO.File]::WriteAllText($catalogFile,'')
        Assert-Rejected { & $exportScript @catalogArgs } '008_JunesBracketCatalog.sql'
        Set-Content -LiteralPath $catalogFile '-- Synthetic bracket catalog.'
        foreach ($invalid in @($catalogPolicy.ToUpperInvariant(),@($catalogPolicy),$catalogPolicy.Insert(2,[char]0x200B))) {
            $catalogEvidence.policyVersion=$invalid
            Write-Json $catalogEvidence $catalogArgs.SanitizationEvidencePath
            Assert-Rejected { & $exportScript @catalogArgs } 'evidence does not match'
        }
        $catalogEvidence.policyVersion=$catalogPolicy
        Write-Json $catalogEvidence $catalogArgs.SanitizationEvidencePath
        $catalogPackage=& $exportScript @catalogArgs
        Assert-That ($catalogPackage.Manifest.sanitization.policyVersion -ceq $catalogPolicy) "Policy $catalogPolicy must round-trip with migration 008."
        Change-Manifest $catalogPackage.PackagePath { param($m) $m.sanitization.policyVersion=@($m.sanitization.policyVersion) }
        Assert-Rejected { Test-LocalDatabaseArtifact $catalogPackage.PackagePath } 'sanitization policy and evidence are required'
    }

    # Executable tools are opt-in, named explicitly and byte-verified, never editable SQL overrides.
    $toolSource=Join-Path $source 'tools'
    New-Item -ItemType Directory -Path $toolSource | Out-Null
    foreach ($name in @('Export-PrivateDatabaseFixtures.ps1','Publish-LocalDatabaseSnapshot.ps1')) {
        Set-Content -LiteralPath (Join-Path $toolSource $name) "throw 'Tool hydration must not execute scripts.'"
    }
    $toolArgs=$exportArgs.Clone(); $toolArgs.OutputDirectory=Join-Path $testRoot 'with-tools'; $toolArgs.PrivateToolRoot=$toolSource
    $withTools=& $exportScript @toolArgs
    Assert-That ($withTools.Manifest.files.Count -eq 6) 'Explicit private tooling must be inventoried with exact hashes.'
    $hydratedTools=Join-Path $testRoot 'hydrated-tools'
    $toolResult=Import-LocalDatabaseTools $withTools $hydratedTools
    Assert-That ((Get-FileHash $toolResult.PublisherPath).Hash -ceq (Get-FileHash (Join-Path $toolSource 'Publish-LocalDatabaseSnapshot.ps1')).Hash) 'Tool hydration must preserve reviewed bytes without execution.'
    $null=Import-LocalDatabaseTools $withTools $hydratedTools
    Assert-Rejected { Import-LocalDatabaseTools $validPackage (Join-Path $testRoot 'missing-tools') } 'lacks private tool'
    Add-Content -LiteralPath $toolResult.PublisherPath 'local edit'
    Remove-Item -LiteralPath $toolResult.ExporterPath
    Assert-Rejected { Import-LocalDatabaseTools $withTools $hydratedTools } 'differs from the verified pin'
    Assert-That (!(Test-Path -LiteralPath $toolResult.ExporterPath)) 'Conflicting executable overrides must reject the whole preflight before copying any tool.'
    $badTools=Join-Path $testRoot 'tampered-tools'; Copy-Item -LiteralPath $withTools.PackagePath -Destination $badTools -Recurse
    Add-Content -LiteralPath (Join-Path $badTools 'tooling/Publish-LocalDatabaseSnapshot.ps1') 'tamper'
    Assert-Rejected { Test-LocalDatabaseArtifact $badTools } 'checksum or size'
    $unknownTools=Join-Path $testRoot 'unknown-tools'; Copy-Item -LiteralPath $withTools.PackagePath -Destination $unknownTools -Recurse
    Change-Manifest $unknownTools { param($m) ($m.files | Where-Object path -CEQ 'tooling/Publish-LocalDatabaseSnapshot.ps1').path='tooling/arbitrary.ps1' }
    Assert-Rejected { Test-LocalDatabaseArtifact $unknownTools } 'unexpected or duplicate'
    $cleanCheckout=Join-Path $testRoot 'clean-tool-checkout'
    $cleanScripts=Join-Path $cleanCheckout 'scripts'
    $cleanCache=Join-Path $cleanCheckout '.local-e2e/artifacts/sengoku-local-database'
    New-Item -ItemType Directory -Path $cleanScripts,$cleanCache,(Join-Path $cleanCheckout 'dev') -Force | Out-Null
    foreach ($name in @('LocalDatabaseArtifact.psm1','Sync-LocalDatabaseArtifact.ps1','Sync-PrivateDatabaseTools.ps1','Invoke-PrivateDatabaseTool.ps1')) {
        Copy-Item -LiteralPath (Join-Path $repoRoot "scripts/$name") -Destination (Join-Path $cleanScripts $name)
    }
    Copy-Item -LiteralPath $withTools.PackagePath -Destination (Join-Path $cleanCache '1.2.3') -Recurse
    Write-Json @{formatVersion=1;organization='https://dev.azure.com/BattleLedger';project='Sengoku';feed='sengoku-private';package='sengoku-local-database';version='1.2.3';manifestSha256=$withTools.ManifestSha256;postgresMajor=18} (Join-Path $cleanCheckout 'dev/local-database.lock.json')
    # The synthetic tool throws only when explicitly invoked; resolving/hydrating it must not execute it.
    Assert-Rejected { & (Join-Path $cleanScripts 'Invoke-PrivateDatabaseTool.ps1') -Tool ExportFixtures } 'Tool hydration must not execute scripts.'
    Assert-That (Test-Path -LiteralPath (Join-Path $cleanScripts 'Publish-LocalDatabaseSnapshot.ps1')) 'A clean checkout must hydrate its private tools from the verified cache without cloud access.'
    Add-Content -LiteralPath (Join-Path $cleanScripts 'Export-PrivateDatabaseFixtures.ps1') 'changed'
    Assert-Rejected { & (Join-Path $cleanScripts 'Invoke-PrivateDatabaseTool.ps1') -Tool ExportFixtures } 'differs from the verified pin'

    $damaged = Copy-Package 'tampered'
    Add-Content -LiteralPath (Join-Path $damaged 'snapshot.dump') -Value 'tamper'
    Assert-Rejected { Test-LocalDatabaseArtifact $damaged } 'checksum or size'
    $missing = Copy-Package 'missing'
    Remove-Item -LiteralPath (Join-Path $missing 'snapshot.dump')
    Assert-Rejected { Test-LocalDatabaseArtifact $missing } 'file is missing'
    $extra = Copy-Package 'extra'
    Set-Content -LiteralPath (Join-Path $extra 'credential.txt') -Value 'synthetic unexpected content'
    Assert-Rejected { Test-LocalDatabaseArtifact $extra } 'outside its checked inventory'
    $duplicate = Copy-Package 'duplicate'
    Change-Manifest $duplicate { param($m) $m.files += $m.files[0].Clone() }
    Assert-Rejected { Test-LocalDatabaseArtifact $duplicate } 'duplicate file'
    foreach ($path in @('database/../escape.sql','database/C:/escape.sql','database/./escape.sql','database//escape.sql','database\escape.sql')) {
        $unsafe = Copy-Package ('unsafe-' + [Guid]::NewGuid().ToString('N'))
        Change-Manifest $unsafe { param($m) $m.files[0].path=$path }
        Assert-Rejected { Test-LocalDatabaseArtifact $unsafe } 'Artifact'
    }
    $incomplete = Copy-Package 'incomplete-evidence'
    $badEvidence = $evidence | ConvertTo-Json -Depth 5 | ConvertFrom-Json -AsHashtable
    $badEvidence.checks.Remove('credentials')
    Write-Json $badEvidence (Join-Path $incomplete 'sanitization.json')
    Change-Manifest $incomplete {
        param($m)
        $entry = $m.files | Where-Object path -CEQ 'sanitization.json'
        $entry.sha256=(Get-FileHash (Join-Path $incomplete 'sanitization.json') -Algorithm SHA256).Hash.ToLowerInvariant()
        $entry.size=(Get-Item (Join-Path $incomplete 'sanitization.json')).Length
    }
    Assert-Rejected { Test-LocalDatabaseArtifact $incomplete } 'required successful checks'
    $wrongBinding = Copy-Package 'wrong-evidence-binding'
    Change-Manifest $wrongBinding { param($m) $m.sourceRevision=('b' * 40) }
    Assert-Rejected { Test-LocalDatabaseArtifact $wrongBinding } 'does not match this artifact'
    $unsupported = Copy-Package 'unsupported'
    Change-Manifest $unsupported { param($m) $m.postgresMajor=17 }
    Assert-Rejected { Test-LocalDatabaseArtifact $unsupported } 'Unsupported'
    $invalidDump = Copy-Package 'invalid-dump'
    [IO.File]::WriteAllBytes((Join-Path $invalidDump 'snapshot.dump'),[Text.Encoding]::ASCII.GetBytes('not a database dump'))
    Change-Manifest $invalidDump {
        param($m)
        $entry = $m.files | Where-Object path -CEQ 'snapshot.dump'
        $entry.sha256=(Get-FileHash (Join-Path $invalidDump 'snapshot.dump') -Algorithm SHA256).Hash.ToLowerInvariant()
        $entry.size=(Get-Item (Join-Path $invalidDump 'snapshot.dump')).Length
    }
    Assert-Rejected { Test-LocalDatabaseArtifact $invalidDump } 'custom-format dump'
    $badExportArgs = $exportArgs.Clone()
    $badExportArgs.OutputDirectory=Join-Path $testRoot 'invalid-export'
    $badExportArgs.SourceRevision=('c' * 40)
    Assert-Rejected { & $exportScript @badExportArgs } 'does not match this artifact'
    Assert-That (!(Test-Path $badExportArgs.OutputDirectory)) 'Invalid packages must never become final output.'
    Assert-That (@(Get-ChildItem -LiteralPath $testRoot -Force -Filter '.artifact-export-*').Count -eq 0) 'Failed export staging must be removed.'
    $evidence.validatedAt=[DateTimeOffset]::UtcNow.ToString('O')
    Write-Json $evidence $evidencePath
    $offsetExportArgs = $exportArgs.Clone()
    $offsetExportArgs.OutputDirectory=Join-Path $testRoot 'utc-offset-export'
    $offsetExport = & $exportScript @offsetExportArgs
    Assert-That ($offsetExport.Manifest.packageVersion -ceq '1.2.3') 'UTC evidence written with +00:00 must survive JSON parsing.'
    $evidence.validatedAt=[DateTimeOffset]::UtcNow.ToOffset([TimeSpan]::FromHours(-5)).ToString('O')
    Write-Json $evidence $evidencePath
    $offsetExportArgs.OutputDirectory=Join-Path $testRoot 'nonutc-offset-export'
    Assert-Rejected { & $exportScript @offsetExportArgs } 'UTC validation instant'
    $evidence.validatedAt=[DateTime]::UtcNow.ToString('o')
    Write-Json $evidence $evidencePath

    $global:localArtifactMock = @{ Calls=0; TokenCalls=0; Mode='good'; Source=$validPackage.PackagePath; Invocations=@(); SeenToken=$null }
    function global:az {
        $arguments = @($args)
        if ($arguments[0] -eq 'account') {
            $global:localArtifactMock.TokenCalls++
            if ($global:localArtifactMock.Mode -eq 'token-fail') { $global:LASTEXITCODE=1; return }
            $global:LASTEXITCODE=0
            return 'synthetic-fresh-entra-token'
        }
        $global:localArtifactMock.Calls++
        $global:localArtifactMock.SeenToken=$env:AZURE_DEVOPS_EXT_PAT
        if ($env:AZURE_DEVOPS_EXT_PAT -cne 'synthetic-fresh-entra-token' -or $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR) { throw 'Transfer did not use its fresh scoped token.' }
        foreach ($name in @('AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_URL','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_VERSION')) {
            if (Test-Path -LiteralPath "Env:$name") { throw 'Normal transfer inherited a tool override, including a present empty value.' }
        }
        $global:localArtifactMock.Invocations += ,$arguments
        if ($global:localArtifactMock.Mode -eq 'native-environment') {
            # A real child process distinguishes an absent environment key from an empty one.
            $childResult=& (Join-Path $PSHOME 'pwsh') -NoProfile -Command '$names=@("AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH","AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_URL","AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_VERSION"); foreach($name in $names) { if([Environment]::GetEnvironmentVariables().Contains($name)) { exit 19 } }; [Console]::Write("absent"); exit 0'
            if ($LASTEXITCODE -ne 0 -or $childResult -cne 'absent') { throw 'Native CLI child inherited a tool override.' }
            $global:localArtifactMock.NativeEnvironmentVerified=$true
        }
        if ($global:localArtifactMock.Mode -eq 'fail') { $global:LASTEXITCODE=1; return }
        if ($arguments[2] -eq 'download') {
            $target = $arguments[[Array]::IndexOf($arguments,'--path') + 1]
            Get-ChildItem -LiteralPath $global:localArtifactMock.Source -Force | Copy-Item -Destination $target -Recurse
            if ($global:localArtifactMock.Mode -eq 'tamper') { Add-Content -LiteralPath (Join-Path $target 'snapshot.dump') -Value 'invalid' }
        }
        $global:LASTEXITCODE=0
    }
    $localSql = Join-Path $testRoot 'local-database'
    New-Item -ItemType Directory -Path (Join-Path $localSql 'migrations') -Force | Out-Null
    $overlayPath = Join-Path $localSql 'migrations/004_league_scoring.sql'
    Set-Content -LiteralPath $overlayPath -Value '-- Preserve this local work.'
    $overlayHash=(Get-FileHash $overlayPath).Hash
    $local = & $syncScript -ArtifactPath $validPackage.PackagePath -DatabaseRoot $localSql
    Assert-That ($local.ImportedAssets.Count -eq 1) 'Missing assets must hydrate automatically.'
    Assert-That ($local.LocalOverrides.Count -eq 1 -and $local.LocalOverrides[0] -ceq 'migrations/004_league_scoring.sql') 'Divergent local SQL must be reported.'
    Assert-That ((Get-FileHash $overlayPath).Hash -ceq $overlayHash) 'Local SQL edits must survive hydration.'
    Assert-That ($global:localArtifactMock.Calls -eq 0) 'Local overrides must not use the remote feed.'
    $localAgain = & $syncScript -ArtifactPath $validPackage.PackagePath -DatabaseRoot $localSql
    Assert-That ($localAgain.ImportedAssets.Count -eq 0) 'Hydration must be idempotent.'

    $lockPath = Join-Path $testRoot 'lock.json'
    $env:AZURE_DEVOPS_EXT_PAT='prior-unrelated-token'
    $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR='prior-pat-variable'
    $env:GITHUB_ACTIONS='false'
    $pin = [ordered]@{
        formatVersion=1; organization='https://dev.azure.com/BattleLedger'; project='Sengoku'
        feed='sengoku-private'; package='sengoku-local-database'; version='1.2.3'
        manifestSha256=$validPackage.ManifestSha256; postgresMajor=18
    }
    Write-Json $pin $lockPath
    $cacheRoot = Join-Path $testRoot 'cache'
    $download = & $syncScript -LockPath $lockPath -CacheRoot $cacheRoot -SkipHydration
    Assert-That ($global:localArtifactMock.Calls -eq 1) 'A missing pinned version must download once.'
    Assert-That ($global:localArtifactMock.TokenCalls -eq 1 -and $global:localArtifactMock.SeenToken -ceq 'synthetic-fresh-entra-token') 'A remote transfer must acquire and use a fresh current-login Entra token.'
    Assert-That ($env:AZURE_DEVOPS_EXT_PAT -ceq 'prior-unrelated-token' -and $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR -ceq 'prior-pat-variable') 'Successful transfer must restore the previous environment.'
    Assert-That ($download.ManifestSha256 -ceq $validPackage.ManifestSha256) 'Only the pinned manifest may enter the cache.'
    $global:localArtifactMock.Mode='fail'
    $cached = & $syncScript -LockPath $lockPath -CacheRoot $cacheRoot -SkipHydration
    Assert-That ($global:localArtifactMock.Calls -eq 1) 'A verified cache hit must work offline without invoking az.'
    Assert-That ($global:localArtifactMock.TokenCalls -eq 1) 'An offline cache hit must not acquire credentials.'
    Assert-That ($cached.PackagePath -ceq $download.PackagePath) 'Offline reuse must select the same exact cache entry.'
    Add-Content -LiteralPath (Join-Path $download.PackagePath 'snapshot.dump') -Value 'corrupt cache'
    Assert-Rejected { & $syncScript -LockPath $lockPath -CacheRoot $cacheRoot -SkipHydration } 'checksum or size'
    Assert-That ($global:localArtifactMock.Calls -eq 1) 'Corrupt cache must fail rather than silently replacing a version.'
    $failedCache = Join-Path $testRoot 'failed-cache'
    Assert-Rejected { & $syncScript -LockPath $lockPath -CacheRoot $failedCache -SkipHydration } 'download failed'
    Assert-That ($env:AZURE_DEVOPS_EXT_PAT -ceq 'prior-unrelated-token' -and $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR -ceq 'prior-pat-variable') 'Failed transfer must restore prior credential environment.'
    Assert-That (@(Get-ChildItem (Join-Path $failedCache 'sengoku-local-database') -Force).Count -eq 0) 'Failed downloads must not leave an active cache or staging directory.'
    $global:localArtifactMock.Mode='tamper'
    Assert-Rejected { & $syncScript -LockPath $lockPath -CacheRoot $failedCache -SkipHydration } 'checksum or size'
    Assert-That (@(Get-ChildItem (Join-Path $failedCache 'sengoku-local-database') -Force).Count -eq 0) 'Invalid downloads must not enter the cache.'
    $global:localArtifactMock.Mode='good'
    $null = & $syncScript -LockPath $lockPath -CacheRoot $failedCache -SkipHydration
    Assert-That (Test-Path (Join-Path $failedCache 'sengoku-local-database/1.2.3/manifest.json')) 'A subsequent valid download must recover cleanly.'
    $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH='ambient-untrusted-tool'
    Set-Item Env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_URL -Value ''
    Remove-Item Env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_VERSION -ErrorAction SilentlyContinue
    $expectedOverrides=@{}
    foreach ($name in $overrideNames) { $expectedOverrides[$name]=[Environment]::GetEnvironmentVariable($name) }
    $global:localArtifactMock.Mode='native-environment'
    $null=& $syncScript -LockPath $lockPath -CacheRoot (Join-Path $testRoot 'native child path with spaces') -SkipHydration
    Assert-That $global:localArtifactMock.NativeEnvironmentVerified 'The actual child process must observe every override key as absent.'
    foreach ($name in $overrideNames) {
        Assert-That ([Environment]::GetEnvironmentVariable($name) -ceq $expectedOverrides[$name]) 'Transfer must restore both empty values and absence exactly.'
    }
    $nativeCall=$global:localArtifactMock.Invocations[-1]
    Assert-That ($nativeCall[0] -ceq 'artifacts' -and $nativeCall[1] -ceq 'universal' -and $nativeCall[2] -ceq 'download' -and $nativeCall[[Array]::IndexOf($nativeCall,'--path') + 1].Contains('native child path with spaces')) 'Native transfer must preserve operation and spaced path argument boundaries.'
    $global:localArtifactMock.Mode='fail'
    Assert-Rejected { Invoke-LocalArtifactTransfer Download '1.2.3' $validPackage.PackagePath } 'download failed'
    foreach ($name in $overrideNames) {
        Assert-That ([Environment]::GetEnvironmentVariable($name) -ceq $expectedOverrides[$name]) 'Failed transfer must restore both empty values and absence exactly.'
    }
    $global:localArtifactMock.Mode='token-fail'
    $beforeCalls=$global:localArtifactMock.Calls
    Assert-Rejected { Invoke-LocalArtifactTransfer Download '1.2.3' $validPackage.PackagePath } 'fresh Azure DevOps Entra token'
    Assert-That ($global:localArtifactMock.Calls -eq $beforeCalls -and $env:AZURE_DEVOPS_EXT_PAT -ceq 'prior-unrelated-token') 'Token failure must prevent transfer and preserve previous credentials.'
    $global:localArtifactMock.Mode='good'
    $pin.version='*'
    Write-Json $pin $lockPath
    Assert-Rejected { & $syncScript -LockPath $lockPath -SkipHydration } 'exact lowercase'
    $pin.version='1.2.3'; $pin.manifestSha256=$null
    Write-Json $pin $lockPath
    Assert-Rejected { & $syncScript -LockPath $lockPath -SkipHydration } 'not been published and pinned'
    $pin.manifestSha256=$validPackage.ManifestSha256; $pin.feed='public'
    Write-Json $pin $lockPath
    Assert-Rejected { & $syncScript -LockPath $lockPath -SkipHydration } 'reviewed private'

    # Test junction rejection on Windows without requiring symbolic-link privileges.
    if ($IsWindows) {
        $junctionPackage = Copy-Package 'junction-package'
        New-Item -ItemType Junction -Path (Join-Path $junctionPackage 'linked') -Target $source | Out-Null
        Assert-Rejected { Test-LocalDatabaseArtifact $junctionPackage } 'reparse point'
        Remove-Item -LiteralPath (Join-Path $junctionPackage 'linked') -Force
    }
    $exportArgs.OutputDirectory=Join-Path $testRoot 'publish-test'
    $publishOutput = & $exportScript @exportArgs -Publish 6>&1 | Out-String
    Assert-That (!$publishOutput.Contains('synthetic-fresh-entra-token')) 'Local publication must not print its fresh token.'
    $publishCall = $global:localArtifactMock.Invocations[-1]
    Assert-That ($publishCall[2] -ceq 'publish') 'Only an explicit Publish switch may publish.'
    Assert-That ($publishCall[[Array]::IndexOf($publishCall,'--feed') + 1] -ceq 'sengoku-private') 'Publishing must remain within the fixed private feed.'
    Write-Host "Local database artifact contract checks passed ($script:assertions assertions; no live feed access)."
} finally {
    if ($previousAz) { Set-Item Function:global:az $previousAz.ScriptBlock } else { Remove-Item Function:global:az -ErrorAction SilentlyContinue }
    Remove-Variable localArtifactMock -Scope Global -ErrorAction SilentlyContinue
    $env:AZURE_DEVOPS_EXT_PAT=$previousToken
    $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR=$previousPatVariable
    $env:GITHUB_ACTIONS=$previousGitHubActions
    foreach ($name in $previousOverrides.Keys) {
        if ($null -eq $previousOverrides[$name]) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
        else { Set-Item -LiteralPath "Env:$name" -Value $previousOverrides[$name] }
    }
    $resolvedRoot = [IO.Path]::GetFullPath($testRoot)
    $expectedParent = [IO.Path]::GetFullPath((Join-Path $repoRoot '.local-e2e'))
    if ([IO.Path]::GetDirectoryName($resolvedRoot) -cne $expectedParent -or
        [IO.Path]::GetFileName($resolvedRoot) -notmatch '^artifact-unit-[a-f0-9]{32}$') { throw 'Refusing to clean an unexpected test directory.' }
    Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
}
