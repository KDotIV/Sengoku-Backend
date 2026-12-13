#Requires -Version 7.4
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot
. (Join-Path $repo 'scripts/Bootstrap-PrivateDatabaseAssets.ps1')
$testRoot=Join-Path $repo ('.local-e2e/bootstrap-unit-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
$script:checks=0
$previousSecret=$env:PRIVATE_DATABASE_FIXTURES_B64
$previousActions=$env:GITHUB_ACTIONS
function Assert([bool] $Condition,[string] $Message) { if (!$Condition) { throw $Message }; $script:checks++ }
function Rejected([scriptblock] $Action,[string] $Message) {
    try { & $Action | Out-Null } catch { Assert ($_.Exception.Message -like "*$Message*") "Unexpected rejection: $($_.Exception.Message)"; return }
    throw "Expected rejection: $Message"
}
function Compress-TestManifest($Value) {
    $bytes=[Text.Encoding]::UTF8.GetBytes(($Value | ConvertTo-Json -Compress -Depth 5))
    $buffer=[IO.MemoryStream]::new()
    try {
        $writer=[IO.Compression.BrotliStream]::new($buffer,[IO.Compression.CompressionLevel]::SmallestSize,$true)
        try { $writer.Write($bytes,0,$bytes.Length) } finally { $writer.Dispose() }
        return [Convert]::ToBase64String($buffer.ToArray())
    } finally { $buffer.Dispose() }
}
function Clone-Context($Value) { return $Value | ConvertTo-Json -Depth 8 | ConvertFrom-Json -AsHashtable }
try {
    $version='0.0.0-bootstrap.test'
    $revision='a'*40
    $context=@{actions='true';repository='KDotIV/Sengoku-Backend';ref='refs/heads/master';eventName='workflow_dispatch';sha=$revision;
        event=@{repository=@{id=762787287;full_name='KDotIV/Sengoku-Backend'};inputs=@{bootstrap_database_assets='true';version=$version}}}
    Assert ((Assert-PrivateBootstrapContext $context $version) -ceq $revision) 'Only the exact reviewed workflow revision may describe bootstrap provenance.'
    $script:externalCalls=0
    function Invoke-SnapshotProcess { param($Command,$Arguments,$Environment=@{},$OutputPath,$TimeoutSeconds) $script:externalCalls++; throw 'Unexpected external call before context authorization.' }
    $env:PRIVATE_DATABASE_FIXTURES_B64='intentionally invalid secret, must not be read'
    foreach ($change in @(@{key='actions';value='false'},@{key='repository';value='other/repo'},@{key='ref';value='refs/heads/feature'},@{key='eventName';value='workflow_run'},@{key='sha';value='bad'})) {
        $invalid=Clone-Context $context; $invalid[$change.key]=$change.value
        Rejected { Publish-PrivateBootstrap $invalid $version $testRoot } 'explicit manual bootstrap'
    }
    $invalid=Clone-Context $context; $invalid.event.repository.id=1
    Rejected { Publish-PrivateBootstrap $invalid $version $testRoot } 'explicit manual bootstrap'
    $invalid=Clone-Context $context; $invalid.event.inputs.bootstrap_database_assets='false'
    Rejected { Publish-PrivateBootstrap $invalid $version $testRoot } 'explicit manual bootstrap'
    $invalid=Clone-Context $context; $invalid.event.inputs.version='0.0.0-different'
    Rejected { Publish-PrivateBootstrap $invalid $version $testRoot } 'explicit manual bootstrap'
    Assert ($externalCalls -eq 0) 'Untrusted contexts must be denied before any credential, QA, feed or checkout command.'
    Rejected { Assert-LocalArtifactVersion '1.0.0-RC.1' } 'exact lowercase'
    if (!$IsWindows) { Rejected { Get-SnapshotWorkRoot '.LOCAL-E2E/outside-ignore' } 'ignored workspace' }

    # Synthetic SQL text only; the repository Actions secret is never read by this suite.
    $contents=@{}
    foreach ($path in $script:bootstrapRequired) { $contents[$path]='-- PRIVATE-SYNTHETIC-BOOTSTRAP-CONTENT' + "`nSELECT 1;`n" }
    $encoded=Compress-TestManifest $contents
    $decoded=Expand-PrivateBootstrapSecret $encoded
    Assert ($decoded.Count -eq 12) 'The historical bundle must work without newer migration004 or sanitizer policy files.'
    # Run the real legacy importer from a copied checkout so default-path isolation is
    # exercised without touching this developer checkout's ignored database files.
    $mockRepo=Join-Path $testRoot 'import-checkout'
    New-Item -ItemType Directory -Path (Join-Path $mockRepo 'scripts'),(Join-Path $mockRepo 'database/schema') -Force | Out-Null
    foreach ($name in @('Import-PrivateDatabaseFixtures.ps1','LocalDatabaseArtifact.psm1')) {
        Copy-Item -LiteralPath (Join-Path $repo "scripts/$name") -Destination (Join-Path $mockRepo "scripts/$name")
    }
    $mockImporter=Join-Path $mockRepo 'scripts/Import-PrivateDatabaseFixtures.ps1'
    $sentinel=Join-Path $mockRepo 'database/schema/local-baseline.sql'
    Set-Content -LiteralPath $sentinel '-- Existing default database must stay unchanged.'
    $sentinelHash=(Get-FileHash -LiteralPath $sentinel).Hash
    $isolated=Join-Path $mockRepo '.local-e2e/release/database'
    $env:PRIVATE_DATABASE_FIXTURES_B64=$encoded
    & $mockImporter -FromEnvironment -DatabaseRoot $isolated | Out-Null
    Assert ((Get-FileHash -LiteralPath $sentinel).Hash -ceq $sentinelHash) 'An explicit import destination must preserve the default database sentinel.'
    Assert ((Get-Content -LiteralPath (Join-Path $isolated 'schema/local-baseline.sql') -Raw).Contains('PRIVATE-SYNTHETIC')) 'The requested staging database directory must receive imported assets.'
    Assert (!(Test-Path (Join-Path $mockRepo 'database/schema/local-seed.sql'))) 'Importing into staging must not hydrate missing files in the default database.'
    $badDestination=Join-Path $mockRepo '.local-e2e/rejected-database'
    $unsafeManifest=[ordered]@{'database/schema/valid-first.sql'='-- This valid entry must not be written.';'database/../escape.sql'='-- invalid traversal'}
    $env:PRIVATE_DATABASE_FIXTURES_B64=Compress-TestManifest $unsafeManifest
    Rejected { & $mockImporter -FromEnvironment -DatabaseRoot $badDestination } 'invalid relative path'
    Assert (!(Test-Path -LiteralPath $badDestination)) 'All manifest paths must be validated before even a preceding valid SQL entry is written.'
    Assert (!(Test-Path (Join-Path (Split-Path $badDestination) 'escape.sql'))) 'Traversal must not create any file outside the import directory.'
    # ZIP input must have the same validate-before-write behavior as the secret manifest.
    $badZip=Join-Path $testRoot 'invalid-fixtures.zip'
    $zipStream=[IO.File]::Open($badZip,[IO.FileMode]::CreateNew)
    $archive=[IO.Compression.ZipArchive]::new($zipStream,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($path in $unsafeManifest.Keys) {
            $entry=$archive.CreateEntry($path); $writer=[IO.StreamWriter]::new($entry.Open())
            try { $writer.Write($unsafeManifest[$path]) } finally { $writer.Dispose() }
        }
    } finally { $archive.Dispose(); $zipStream.Dispose() }
    Rejected { & $mockImporter -ZipPath $badZip -DatabaseRoot $badDestination } 'invalid relative path'
    Assert (!(Test-Path -LiteralPath $badDestination)) 'ZIP traversal must reject the complete archive before writing a valid preceding entry.'
    $outside=Join-Path $mockRepo 'outside'; $linkedRoot=Join-Path $mockRepo '.local-e2e/linked-database'
    New-Item -ItemType Directory -Path $outside,(Join-Path $linkedRoot 'schema') -Force | Out-Null
    $link=Join-Path $linkedRoot 'linked'
    $linkType=if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    New-Item -ItemType $linkType -Path $link -Target $outside | Out-Null
    try {
        $env:PRIVATE_DATABASE_FIXTURES_B64=Compress-TestManifest ([ordered]@{'database/schema/valid-first.sql'='-- no partial write';'database/linked/escaped.sql'='-- do not traverse link'})
        Rejected { & $mockImporter -FromEnvironment -DatabaseRoot $linkedRoot } 'reparse points'
        Assert (!(Test-Path (Join-Path $linkedRoot 'schema/valid-first.sql')) -and !(Test-Path (Join-Path $outside 'escaped.sql'))) 'A linked descendant must reject the complete import without partial or external writes.'
        $env:PRIVATE_DATABASE_FIXTURES_B64=$encoded
        Rejected { & $mockImporter -FromEnvironment -DatabaseRoot $link } 'reparse points'
        Assert ((Get-FileHash -LiteralPath $sentinel).Hash -ceq $sentinelHash) 'Every rejected import must leave the existing default database unchanged.'
    } finally { Remove-Item -LiteralPath $link -Force }
    foreach ($badPath in @('database/../outside.sql','database\schema\local-baseline.sql','/database/schema/local-baseline.sql','database/SCHEMA/local-baseline.sql','database/schema/extra.sql')) {
        $bad=$contents.Clone(); $bad.Remove('database/schema/local-baseline.sql'); $bad[$badPath]='-- invalid'
        Rejected { Expand-PrivateBootstrapSecret (Compress-TestManifest $bad) } 'unexpected path'
    }
    $bad=$contents.Clone(); $bad.Remove('database/migrations/003_bracket_runner_snapshots.sql')
    Rejected { Expand-PrivateBootstrapSecret (Compress-TestManifest $bad) } 'required historical SQL asset'
    $bad=$contents.Clone(); $bad['database/schema/local-seed.sql']=@('not','a','string')
    Rejected { Expand-PrivateBootstrapSecret (Compress-TestManifest $bad) } 'invalid SQL file'
    Rejected { Expand-PrivateBootstrapSecret 'not-base64' } 'content suppressed'
    Rejected { Expand-PrivateBootstrapSecret ('a'*65537) } 'expected size'
    $contents['database/migrations/004_league_scoring.sql']='-- Optional packaged migration, preserve local changes.'
    $contents['database/local/sanitize.sql']='-- Optional existing policy.'
    $contents['database/local/validate.sql']='-- Optional existing validator.'
    $decoded=Expand-PrivateBootstrapSecret (Compress-TestManifest $contents)
    Assert ($decoded.Count -eq 15) 'The legacy inventory with migration 004 and both policy files remains supported.'
    $catalogBundle=$contents.Clone(); $catalogBundle['database/migrations/005_CatalogIntegrity.sql']='-- Optional catalog migration from the private exporter.'
    Assert ((Expand-PrivateBootstrapSecret (Compress-TestManifest $catalogBundle)).Count -eq 16) 'Updated private exports must accept migration 005 while retaining historical bundle compatibility.'
    $catalogBundle['database/migrations/006_PlayerIntakeOutbox.sql']='-- Optional player intake outbox migration from the private exporter.'
    $outboxBundle=Expand-PrivateBootstrapSecret (Compress-TestManifest $catalogBundle)
    $outboxPackage=New-PrivateBootstrapPackage $outboxBundle (Join-Path $testRoot 'outbox') $version $revision
    Assert ($outboxPackage.Manifest.files.Count -eq 17 -and $outboxPackage.Manifest.files.path -ccontains 'database/migrations/006_PlayerIntakeOutbox.sql') 'The private bootstrap inventory preserves the outbox migration.'
    $catalogBundle['database/migrations/007_RequestScheduler.sql']='-- Optional shared scheduler migration.'
    $schedulerBundle=Expand-PrivateBootstrapSecret (Compress-TestManifest $catalogBundle)
    $schedulerPackage=New-PrivateBootstrapPackage $schedulerBundle (Join-Path $testRoot 'scheduler') $version $revision
    Assert ($schedulerPackage.Manifest.files.Count -eq 18 -and $schedulerPackage.Manifest.files.path -ccontains 'database/migrations/007_RequestScheduler.sql') 'Preserve the scheduler migration without breaking older exports.'
    $brackets = $catalogBundle.Clone()
    $brackets['database/migrations/008_JunesBracketCatalog.sql']='-- Optional read-only Junes bracket projection.'
    $bracketBundle=Expand-PrivateBootstrapSecret (Compress-TestManifest $brackets)
    $bracketPackage=New-PrivateBootstrapPackage $bracketBundle (Join-Path $testRoot 'brackets') $version $revision
    Assert ($bracketPackage.Manifest.files.Count -eq 19 -and $bracketPackage.Manifest.files.path -ccontains 'database/migrations/008_JunesBracketCatalog.sql') 'Preserve the optional bracket catalog contract.'
    $unknown=$catalogBundle.Clone()
    $unknown.Remove('database/migrations/006_PlayerIntakeOutbox.sql')
    $unknown['database/migrations/006_Unknown.sql']='-- Unreviewed migration.'
    Rejected { Expand-PrivateBootstrapSecret (Compress-TestManifest $unknown) } 'unexpected path'
    $first=New-PrivateBootstrapPackage $decoded (Join-Path $testRoot 'first') $version $revision
    $second=New-PrivateBootstrapPackage $decoded (Join-Path $testRoot 'second') $version $revision
    Assert ($first.ManifestSha256 -ceq $second.ManifestSha256) 'Repeated bootstrap generation must yield identical manifest bytes.'
    Assert ($first.Manifest.artifactKind -ceq 'legacy-sql-assets' -and !$first.Manifest.ContainsKey('snapshotFile')) 'Historical SQL must never masquerade as a sanitized database snapshot.'
    Rejected { Test-PrivateBootstrapPackage $first.PackagePath -ExpectedVersion '0.0.0-other' } 'version does not match'
    Rejected { Test-PrivateBootstrapPackage $first.PackagePath -ExpectedManifestSha256 ('0'*64) } 'reviewed hash'
    Add-Content -LiteralPath (Join-Path $second.PackagePath 'database/schema/local-seed.sql') 'changed'
    Rejected { Test-PrivateBootstrapPackage $second.PackagePath } 'checksum or size'
    Set-Content -LiteralPath (Join-Path $first.PackagePath 'private-extra.txt') 'unexpected'
    Rejected { Test-PrivateBootstrapPackage $first.PackagePath } 'unlisted file'
    Remove-Item -LiteralPath (Join-Path $first.PackagePath 'private-extra.txt')
    if ($IsWindows) {
        New-Item -ItemType Junction -Path (Join-Path $first.PackagePath 'link') -Target $second.PackagePath | Out-Null
        Rejected { Test-PrivateBootstrapPackage $first.PackagePath } 'reparse points'
        Remove-Item -LiteralPath (Join-Path $first.PackagePath 'link') -Force
    }
    Write-PrivateBootstrapEvidence $first $false (Join-Path $testRoot 'public-evidence')
    $evidence=Get-Content (Join-Path $testRoot 'public-evidence/bootstrap-release.json') -Raw
    Assert (!$evidence.Contains('PRIVATE-SYNTHETIC') -and !$evidence.Contains('local-baseline.sql') -and $evidence.Contains($first.ManifestSha256)) 'Public evidence must contain version/provenance/hashes, never private SQL or file inventories.'

    $script:remote=$first.PackagePath; $script:publishCount=0; $script:downloadCount=0; $script:tokenCount=0
    $script:inventory=@{count=0;value=@()}; $script:networkFailure=$false; $script:dirty=''; $script:currentRevision=$revision
    function Invoke-SnapshotFeedRequest { param($Uri,$Token)
        Assert ($Uri.Contains('packageNameQuery=sengoku-database-bootstrap')) 'Bootstrap inventory must target only its separate fixed private package.'
        if ($script:networkFailure) { throw 'synthetic denied feed request' }; return $script:inventory
    }
    function Get-SnapshotPublisherToken { $script:tokenCount++; return 'fresh-synthetic-token' }
    function Write-PrivateBootstrapEvidence { param($Artifact,$Existing,$Directory) $script:lastEvidence=@{artifact=$Artifact;existing=$Existing} }
    function Invoke-SnapshotProcess { param($Command,$Arguments,$Environment=@{},$OutputPath,$TimeoutSeconds)
        if ($Command -eq 'git') { if ('rev-parse' -in $Arguments) { return $script:currentRevision }; return $script:dirty }
        if ($Command -eq 'az' -and $Arguments[0] -eq 'account') { $script:tokenCount++; return 'fresh-synthetic-token' }
        Assert ($Command -eq 'az' -and $Arguments[0] -eq 'artifacts' -and 'sengoku-database-bootstrap' -in $Arguments -and 'sengoku-private' -in $Arguments) 'Bootstrap must never issue QA, appsettings or database commands.'
        Assert ($Environment.AZURE_DEVOPS_EXT_PAT -ceq 'fresh-synthetic-token' -and !(($Arguments -join ' ').Contains('fresh-synthetic-token'))) 'Bootstrap transfers must use a scoped fresh token outside argv.'
        $path=$Arguments[[Array]::IndexOf($Arguments,'--path')+1]
        if ($Arguments[2] -eq 'publish') { $script:publishCount++; $script:remote=$path }
        elseif ($Arguments[2] -eq 'download') { $script:downloadCount++; Get-ChildItem -LiteralPath $script:remote -Force | Copy-Item -Destination $path -Recurse }
        else { throw 'Unexpected bootstrap operation.' }
    }
    $env:GITHUB_ACTIONS='false'
    $env:PRIVATE_DATABASE_FIXTURES_B64=Compress-TestManifest $contents
    $published=Publish-PrivateBootstrap $context $version (Join-Path $testRoot 'publisher')
    Assert ($publishCount -eq 1 -and $downloadCount -eq 1 -and !$lastEvidence.existing) 'Bootstrap must verify a fresh download after first publication.'
    $script:inventory=@{count=1;value=@(@{name='sengoku-database-bootstrap';versions=@(@{version=$version;isDeleted=$false})})}
    $null=Publish-PrivateBootstrap $context $version (Join-Path $testRoot 'publisher')
    Assert ($publishCount -eq 1 -and $lastEvidence.existing) 'Identical retries must verify existing bytes without publishing again.'
    $changed=$contents.Clone(); $changed['database/schema/local-seed.sql']='-- Changed secret content.'
    $env:PRIVATE_DATABASE_FIXTURES_B64=Compress-TestManifest $changed
    Rejected { Publish-PrivateBootstrap $context $version (Join-Path $testRoot 'publisher') } 'reviewed hash'
    Assert ($publishCount -eq 1) 'An immutable version collision must never overwrite existing SQL.'
    $script:inventory.value[0].versions[0].isDeleted=$true
    Rejected { Publish-PrivateBootstrap $context $version (Join-Path $testRoot 'publisher') } 'deleted'
    $script:inventory.value[0].versions[0].isDeleted=$false; $script:networkFailure=$true
    Rejected { Publish-PrivateBootstrap $context $version (Join-Path $testRoot 'publisher') } 'denied feed'
    $script:networkFailure=$false; $script:dirty=' M script.ps1'; $before=$tokenCount
    Rejected { Publish-PrivateBootstrap $context $version (Join-Path $testRoot 'publisher') } 'clean checkout'
    Assert ($tokenCount -eq $before) 'Dirty source must fail before credential acquisition.'
    $script:dirty=''; $script:currentRevision='b'*40
    Rejected { Publish-PrivateBootstrap $context $version (Join-Path $testRoot 'publisher') } 'exact trusted workflow revision'
    $script:currentRevision=$revision
    $target=Join-Path $testRoot 'hydrated'
    New-Item -ItemType Directory -Path (Join-Path $target 'migrations') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $target 'migrations/004_league_scoring.sql') '-- Preserve current scoring work.'
    $overlayHash=(Get-FileHash (Join-Path $target 'migrations/004_league_scoring.sql')).Hash
    $hydrated=Download-PrivateBootstrap $version $published.ManifestSha256 (Join-Path $testRoot 'consumer') $target
    Assert ($hydrated.ImportedAssets.Count -eq 14 -and $hydrated.LocalOverrides.Count -eq 1) 'Missing assets must hydrate while divergent local migration004 is reported.'
    Assert ((Get-FileHash (Join-Path $target 'migrations/004_league_scoring.sql')).Hash -ceq $overlayHash) 'Bootstrap must preserve local migration bytes.'
    $before=$tokenCount; $downloads=$downloadCount
    $null=Download-PrivateBootstrap $version $published.ManifestSha256 (Join-Path $testRoot 'consumer') $target
    Assert ($tokenCount -eq $before -and $downloadCount -eq $downloads) 'A verified cached bootstrap must work offline without credentials.'
    Rejected { Download-PrivateBootstrap $version ('0'*64) (Join-Path $testRoot 'bad-hash') $target } 'reviewed hash'
    Assert (!(Test-Path (Join-Path $testRoot "bad-hash/downloads/$version/$('0'*64)"))) 'A mismatched bootstrap download must never become active cache.'
    Rejected { Download-PrivateBootstrap $version '' (Join-Path $testRoot 'no-hash') $target } 'exact manifest SHA256'
    $workflow=Get-Content (Join-Path $repo '.github/workflows/publish-libraries.yml') -Raw
    Assert ($workflow.Contains("!(github.event_name == 'workflow_dispatch' && inputs.bootstrap_database_assets)")) 'Bootstrap-only dispatch must skip the regular release gate and dependent publication jobs.'
    Assert ($workflow.Contains("if: github.event_name == 'workflow_dispatch' && inputs.bootstrap_database_assets && github.repository == 'KDotIV/Sengoku-Backend' && github.ref == 'refs/heads/master'")) 'The bootstrap job must be explicitly gated to manual master use.'
    Assert ($workflow.Contains('path: artifacts/database-bootstrap-evidence/bootstrap-release.json')) 'Only reviewed bootstrap evidence may be retained publicly.'
    Write-Host "PASS $script:checks private SQL bootstrap checks (synthetic SQL and mocked cloud boundaries)."
} finally {
    $env:PRIVATE_DATABASE_FIXTURES_B64=$previousSecret
    $env:GITHUB_ACTIONS=$previousActions
    $checked=[IO.Path]::GetFullPath($testRoot); $parent=[IO.Path]::GetFullPath((Join-Path $repo '.local-e2e'))
    if ([IO.Path]::GetDirectoryName($checked) -cne $parent -or [IO.Path]::GetFileName($checked) -notmatch '^bootstrap-unit-[a-f0-9]{32}$') { throw 'Refusing unexpected bootstrap test cleanup.' }
    Remove-Item -LiteralPath $checked -Recurse -Force
}
