#Requires -Version 7.4
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-LocalArtifactVersion([string] $Version) {
    if ($Version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9a-z]+(?:[.-][0-9a-z]+)*)?$') {
        throw 'Use an exact lowercase package version, never a wildcard or latest selector.'
    }
}

function Get-LocalArtifactCatalogPolicy {
    # Package validation and hosted capture must agree on which policies require migration 008.
    'qa-schema-20261213-bracket-v9'
    'qa-schema-20261213-junes11-v10'
    'qa-schema-20261213-junes13-v11'
    'qa-schema-20261213-junes14-v12'
    'qa-schema-20261213-junes15-v13'
    'qa-schema-20261218-junes16-v14'
    'qa-schema-20261219-junes17-v15'
    # A single policy covers the two reviewed polling migrations, 018 and 019.
    'qa-schema-20261219-junes19-v16'
    'qa-schema-20261219-junes20-v17'
    # Operator controls, delayed starts and schedule adjustments were installed together.
    'qa-schema-20261220-junes23-v18'
    # Bracket polling, bracket history and archive exclusions are private.
    'qa-schema-20261221-junes24-v19'
}

function New-ArtifactToolTransferException([string] $Operation,[string] $PrivateError) {
    $exception=[InvalidOperationException]::new("Private database artifact $Operation failed; private command output suppressed.")
    if ($PrivateError.Contains('Failed to update Universal Packages tooling.') -and $PrivateError.Contains('TF400813:')) {
        $exception.Data['ArtifactToolDiscoveryDenied']=$true
    }
    return $exception
}

function Invoke-ArtifactToolFallback {
    param([string[]] $Arguments,[string] $AccessToken,[scriptblock] $Execute,
        [scriptblock] $ResolveTool = { param($Token) & (Join-Path $PSScriptRoot 'Install-LocalArtifactTool.ps1') -AccessToken $Token })
    if ($Arguments.Count -lt 3 -or $Arguments[0] -cne 'artifacts' -or $Arguments[1] -cne 'universal' -or
        $Arguments[2] -cnotin @('download','publish') -or !$AccessToken) { throw 'A scoped Universal Package transfer is required.' }
    $environment=@{AZURE_DEVOPS_EXT_PAT=$AccessToken}
    try { & $Execute $Arguments $environment }
    catch {
        if (!$IsWindows -or !$_.Exception.Data.Contains('ArtifactToolDiscoveryDenied') -or !$_.Exception.Data['ArtifactToolDiscoveryDenied']) { throw }
        # The observed Windows SDK discovery denial is the only retryable error.
        # Package authorization failures, collisions and other errors remain terminal.
        $directory=& $ResolveTool $AccessToken
        $environment.AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH=$directory
        & $Execute $Arguments $environment
    }
}

function Invoke-LocalArtifactTransfer {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('Download','Publish')][string] $Operation,
        [Parameter(Mandatory)][string] $Version,
        [Parameter(Mandatory)][string] $Path
    )
    Assert-LocalArtifactVersion $Version
    $checkedPath=Assert-LocalArtifactPath $Path
    if (!(Get-Command az -ErrorAction SilentlyContinue)) { throw 'Install Azure CLI with the azure-devops extension and sign in to the private Sengoku project.' }
    $token=$null
    $oldToken=$env:AZURE_DEVOPS_EXT_PAT
    $oldPatVariable=$env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR
    try {
        # Always refresh from the active Azure login. Never use a cached DevOps PAT or ask for a new PAT.
        $token=& az account get-access-token --resource '499b84ac-1321-427f-aa17-267ca6975798' --query accessToken --output tsv --only-show-errors 2>$null
        if ($LASTEXITCODE -ne 0 -or $token -isnot [string] -or [string]::IsNullOrWhiteSpace($token) -or $token.Contains("`n") -or $token.Contains("`r")) {
            throw 'Could not obtain a fresh Azure DevOps Entra token from the current Azure login.'
        }
        $token=$token.Trim()
        if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::add-mask::$token" }
        $env:AZURE_DEVOPS_EXT_PAT=$token
        $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR=$null
        $arguments=@('artifacts','universal',$Operation.ToLowerInvariant(),'--organization','https://dev.azure.com/BattleLedger',
            '--project','Sengoku','--scope','project','--feed','sengoku-private','--name','sengoku-local-database',
            '--version',$Version,'--path',$checkedPath,'--only-show-errors','--output','none')
        if ($Operation -eq 'Publish') { $arguments+=@('--description','Validated local PostgreSQL 18 test database and private SQL assets') }
        Invoke-ArtifactToolFallback $arguments $token {
            param($TransferArguments,$TransferEnvironment)
            $previous=@{}
            foreach ($name in @('AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_URL','AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_VERSION')) {
                $previous[$name]=[Environment]::GetEnvironmentVariable($name)
                # .NET can preserve a null assignment as a present, empty variable.
                # Azure CLI treats presence as an override, even when the value is empty.
                Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
            }
            try {
                if ($TransferEnvironment.ContainsKey('AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH')) { $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH=$TransferEnvironment.AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH }
                $PSNativeCommandUseErrorActionPreference=$false
                $privateOutput=& az @TransferArguments 2>&1
                if ($LASTEXITCODE -ne 0) { throw (New-ArtifactToolTransferException $TransferArguments[2] ($privateOutput -join "`n")) }
            } finally {
                foreach ($name in $previous.Keys) {
                    if ($null -eq $previous[$name]) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
                    else { Set-Item -LiteralPath "Env:$name" -Value $previous[$name] }
                }
            }
        }
    } finally {
        $env:AZURE_DEVOPS_EXT_PAT=$oldToken
        $env:AZURE_DEVOPS_EXT_ARTIFACTTOOL_PATVAR=$oldPatVariable
        $token=$null
    }
}

function Assert-LocalArtifactPath([string] $Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $current = $full
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Artifact paths must not contain symbolic links or reparse points.'
            }
        }
        $parent = [IO.Path]::GetDirectoryName($current)
        if ($parent -eq $current) { break }
        $current = $parent
    }
    return $full
}

function Resolve-LocalArtifactFile([string] $Root, [string] $Relative) {
    if ($Relative -notmatch '^[A-Za-z0-9._/-]+$' -or $Relative.StartsWith('/') -or
        @($Relative.Split('/') | Where-Object { $_ -in @('', '.', '..') }).Count -gt 0) {
        throw 'Artifact contains an invalid relative path.'
    }
    $base = [IO.Path]::GetFullPath($Root).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $candidate = [IO.Path]::GetFullPath((Join-Path $base $Relative))
    $comparison=if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if (!$candidate.StartsWith($base + [IO.Path]::DirectorySeparatorChar, $comparison)) {
        throw 'Artifact path escapes its package directory.'
    }
    return Assert-LocalArtifactPath $candidate
}

function Get-LocalArtifactJson([string] $Path) {
    try {
        $json = [IO.File]::ReadAllText($Path)
        $value = $json | ConvertFrom-Json -AsHashtable -Depth 30
        # PowerShell 7.4 converts ISO dates to local DateTime values and cannot opt out.
        # Read this evidence field as its original JSON string so +00:00 stays UTC.
        if ($value -is [hashtable] -and $value.ContainsKey('validatedAt')) {
            $document = [Text.Json.JsonDocument]::Parse($json)
            try {
                $timestamp = $document.RootElement.GetProperty('validatedAt')
                if ($timestamp.ValueKind -ne [Text.Json.JsonValueKind]::String) { throw 'Invalid validation instant.' }
                $value.validatedAt = $timestamp.GetString()
            } finally { $document.Dispose() }
        }
        return $value
    }
    catch { throw 'Artifact metadata is not valid JSON.' }
}

function Assert-LocalArtifactEvidence([hashtable] $Evidence, [hashtable] $Manifest, [string] $SnapshotHash) {
    foreach ($key in @('formatVersion','datasetKind','policyVersion','sourceRevision','snapshotSha256','postgresMajor','validatedAt','checks')) {
        if (!$Evidence.ContainsKey($key)) { throw 'Snapshot validation evidence is incomplete.' }
    }
    if ($Evidence.formatVersion -ne 1 -or $Evidence.datasetKind -ne $Manifest.datasetKind -or
        $Evidence.policyVersion -isnot [string] -or
        !$Evidence.policyVersion.Equals($Manifest.sanitization.policyVersion,[StringComparison]::Ordinal) -or
        $Evidence.sourceRevision -ne $Manifest.sourceRevision -or $Evidence.snapshotSha256 -cne $SnapshotHash -or
        $Evidence.postgresMajor -ne 18) { throw 'Snapshot validation evidence does not match this artifact.' }
    $validationText = if ($Evidence.validatedAt -is [DateTime]) { $Evidence.validatedAt.ToString('o') } else { [string]$Evidence.validatedAt }
    $validated = [DateTimeOffset]::MinValue
    if (![DateTimeOffset]::TryParse($validationText, [ref]$validated) -or
        $validated.Offset -ne [TimeSpan]::Zero) { throw 'Snapshot validation evidence needs a UTC validation instant.' }
    if ($Evidence.checks -isnot [hashtable]) { throw 'Snapshot validation checks are missing.' }
    foreach ($check in @('restore','credentials','sessions','destinations','pendingWork','syntheticAdmin')) {
        if (!$Evidence.checks.ContainsKey($check) -or $Evidence.checks[$check] -cne 'passed') {
            throw 'Snapshot validation evidence does not record all required successful checks.'
        }
    }
    # These are attestations from the trusted private publisher, bound to the dump digest.
    # File hashes cannot independently prove that database contents were sanitized.
}

function Test-LocalDatabaseArtifact {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $PackagePath,
        [string] $ExpectedVersion,
        [string] $ExpectedManifestSha256
    )
    $packageRoot = Assert-LocalArtifactPath $PackagePath
    if (!(Test-Path -LiteralPath $packageRoot -PathType Container)) { throw 'The local database artifact directory does not exist.' }
    $entries = @(Get-ChildItem -LiteralPath $packageRoot -Recurse -Force)
    if (@($entries | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count) {
        throw 'Artifact contains a symbolic link or reparse point.'
    }
    $manifestPath = Resolve-LocalArtifactFile $packageRoot 'manifest.json'
    if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) { throw 'The database artifact manifest is missing.' }
    $manifestHash = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($ExpectedManifestSha256 -and ($ExpectedManifestSha256 -notmatch '^[a-fA-F0-9]{64}$' -or
        $manifestHash -cne $ExpectedManifestSha256.ToLowerInvariant())) { throw 'The artifact manifest does not match the repository pin.' }
    $manifest = Get-LocalArtifactJson $manifestPath
    if ($manifest -isnot [hashtable]) { throw 'Invalid database artifact manifest.' }
    foreach ($key in @('formatVersion','packageVersion','sourceRevision','postgresMajor','datasetKind','snapshotFile','sanitization','files')) {
        if (!$manifest.ContainsKey($key)) { throw 'Database artifact manifest is incomplete.' }
    }
    Assert-LocalArtifactVersion $manifest.packageVersion
    if ($manifest.formatVersion -ne 1 -or $manifest.postgresMajor -ne 18 -or
        $manifest.sourceRevision -notmatch '^[a-fA-F0-9]{40}$' -or
        $manifest.datasetKind -cnotin @('sanitized-qa','synthetic') -or $manifest.snapshotFile -cne 'snapshot.dump') {
        throw 'Unsupported database artifact format, source revision or dataset kind.'
    }
    if ($ExpectedVersion -and $manifest.packageVersion -cne $ExpectedVersion) { throw 'The artifact package version does not match the requested version.' }
    if ($manifest.sanitization -isnot [hashtable] -or !$manifest.sanitization.ContainsKey('policyVersion') -or
        $manifest.sanitization.policyVersion -isnot [string] -or
        $manifest.sanitization.policyVersion -cnotmatch '^[a-z0-9][a-z0-9._-]{0,99}\z' -or
        !$manifest.sanitization.ContainsKey('evidenceFile') -or $manifest.sanitization.evidenceFile -cne 'sanitization.json') {
        throw 'Artifact sanitization policy and evidence are required.'
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $snapshotHash = $null
    foreach ($file in @($manifest.files)) {
        if ($file -isnot [hashtable] -or !$file.ContainsKey('path') -or !$file.ContainsKey('sha256') -or !$file.ContainsKey('size')) {
            throw 'Artifact file inventory is invalid.'
        }
        $relative = [string]$file.path
        if (($relative -cnotin @('snapshot.dump','sanitization.json','tooling/Export-PrivateDatabaseFixtures.ps1','tooling/Publish-LocalDatabaseSnapshot.ps1') -and $relative -cnotmatch '^database/.+\.sql$') -or !$seen.Add($relative)) {
            throw 'Artifact inventory has an unexpected or duplicate file.'
        }
        $path = Resolve-LocalArtifactFile $packageRoot $relative
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw 'An artifact file is missing.' }
        if ($file.sha256 -cnotmatch '^[a-f0-9]{64}$' -or $file.size -isnot [ValueType] -or
            [decimal]$file.size -lt 0 -or [decimal]$file.size -ne [long]$file.size -or
            (Get-Item -LiteralPath $path).Length -ne [long]$file.size -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -cne $file.sha256) {
            throw 'An artifact file failed checksum or size validation.'
        }
        if ($relative -ceq 'snapshot.dump') { $snapshotHash = $file.sha256 }
    }
    if (!$seen.Contains('snapshot.dump') -or !$seen.Contains('sanitization.json')) { throw 'Artifact snapshot and validation evidence are required.' }
    if (@(Get-LocalArtifactCatalogPolicy).Contains($manifest.sanitization.policyVersion) -and
        @($manifest.files | Where-Object { $_.path -ceq 'database/migrations/008_JunesBracketCatalog.sql' -and $_.size -gt 0 }).Count -ne 1) {
        throw 'The bracket catalog package requires private migration 008_JunesBracketCatalog.sql.'
    }
    foreach ($item in @($entries | Where-Object { !$_.PSIsContainer })) {
        $relative = [IO.Path]::GetRelativePath($packageRoot, $item.FullName).Replace('\','/')
        if ($relative -cne 'manifest.json' -and !$seen.Contains($relative)) { throw 'Artifact contains a file outside its checked inventory.' }
    }
    $snapshotPath = Join-Path $packageRoot 'snapshot.dump'
    $stream = [IO.File]::OpenRead($snapshotPath)
    try {
        $header = [byte[]]::new(5)
        if ($stream.Read($header,0,5) -ne 5 -or [Text.Encoding]::ASCII.GetString($header) -cne 'PGDMP') {
            throw 'Snapshot must be a PostgreSQL custom-format dump.'
        }
    } finally { $stream.Dispose() }
    $evidence = Get-LocalArtifactJson (Join-Path $packageRoot 'sanitization.json')
    Assert-LocalArtifactEvidence $evidence $manifest $snapshotHash
    return [pscustomobject]@{
        PackagePath = $packageRoot; Manifest = $manifest; ManifestSha256 = $manifestHash
        SnapshotPath = $snapshotPath
    }
}

function Import-LocalDatabaseAssets {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Artifact, [Parameter(Mandatory)][string] $DatabaseRoot)
    $targetRoot = Assert-LocalArtifactPath $DatabaseRoot
    $imported = [Collections.Generic.List[string]]::new()
    $overrides = [Collections.Generic.List[string]]::new()
    $copies = @()
    foreach ($file in @($Artifact.Manifest.files | Where-Object { $_.path.StartsWith('database/',[StringComparison]::Ordinal) })) {
        $relative = $file.path.Substring('database/'.Length)
        $target = Resolve-LocalArtifactFile $targetRoot $relative
        if (Test-Path -LiteralPath $target) {
            if (!(Test-Path -LiteralPath $target -PathType Leaf)) { throw 'An asset target is not a regular file.' }
            if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -cne $file.sha256) { $overrides.Add($relative) }
        } else { $copies += [pscustomobject]@{ Relative=$relative; Source=(Join-Path $Artifact.PackagePath $file.path); Target=$target; Sha256=$file.sha256 } }
    }
    foreach ($copy in $copies) {
        New-Item -ItemType Directory -Path (Split-Path $copy.Target) -Force | Out-Null
        $null = Assert-LocalArtifactPath $copy.Target
        $temporary = Join-Path (Split-Path $copy.Target) ('.artifact-copy-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        $null = Assert-LocalArtifactPath $temporary
        try {
            [IO.File]::Copy($copy.Source, $temporary, $false)
            if ((Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash.ToLowerInvariant() -cne $copy.Sha256) {
                throw 'An artifact SQL asset changed during hydration.'
            }
            # Rename only after the full copy, and never overwrite a file created after preflight.
            try { [IO.File]::Move($temporary, $copy.Target, $false); $imported.Add($copy.Relative) }
            catch {
                $null = Assert-LocalArtifactPath $copy.Target
                if (!(Test-Path -LiteralPath $copy.Target -PathType Leaf)) { throw }
                if ((Get-FileHash -LiteralPath $copy.Target -Algorithm SHA256).Hash.ToLowerInvariant() -cne $copy.Sha256) {
                    $overrides.Add($copy.Relative)
                }
            }
        } finally {
            if (Test-Path -LiteralPath $temporary) {
                $null = Assert-LocalArtifactPath $temporary
                Remove-Item -LiteralPath $temporary -Force
            }
        }
    }
    return [pscustomobject]@{ ImportedAssets=$imported.ToArray(); LocalOverrides=$overrides.ToArray() }
}

function Import-LocalDatabaseTools {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Artifact, [Parameter(Mandatory)][string] $ScriptsRoot)
    # Unlike editable SQL overrides, executable tools must exactly match the verified pin.
    $verified=Test-LocalDatabaseArtifact $Artifact.PackagePath -ExpectedVersion $Artifact.Manifest.packageVersion -ExpectedManifestSha256 $Artifact.ManifestSha256
    $targetRoot=Assert-LocalArtifactPath $ScriptsRoot
    $copies=@()
    foreach ($name in @('Export-PrivateDatabaseFixtures.ps1','Publish-LocalDatabaseSnapshot.ps1')) {
        $entry=@($verified.Manifest.files | Where-Object path -CEQ "tooling/$name")
        if ($entry.Count -ne 1) { throw "The pinned artifact lacks private tool $name. Publish a reviewed tooling package and update the pin." }
        $target=Resolve-LocalArtifactFile $targetRoot $name
        if (Test-Path -LiteralPath $target) {
            if (!(Test-Path -LiteralPath $target -PathType Leaf) -or (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -cne $entry[0].sha256) {
                throw "Private tool $name differs from the verified pin. Preserve and review local changes before replacing it; no tool was executed."
            }
        }
        $copies+=@{Name=$name;Source=(Join-Path $verified.PackagePath "tooling/$name");Target=$target;Sha256=$entry[0].sha256}
    }
    # Preflight both destinations before copying either. Never replace a local edit.
    foreach ($copy in $copies) {
        if (!(Test-Path -LiteralPath $copy.Target)) {
            New-Item -ItemType Directory -Path $targetRoot -Force | Out-Null
            $temporary=Resolve-LocalArtifactFile $targetRoot ('.private-tool-'+[Guid]::NewGuid().ToString('N')+'.tmp')
            try {
                [IO.File]::Copy($copy.Source,$temporary,$false)
                if ((Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash.ToLowerInvariant() -cne $copy.Sha256) { throw 'Private tool changed during hydration.' }
                $null=Assert-LocalArtifactPath $copy.Target
                try { [IO.File]::Move($temporary,$copy.Target,$false) }
                catch { if (!(Test-Path -LiteralPath $copy.Target -PathType Leaf) -or (Get-FileHash -LiteralPath $copy.Target -Algorithm SHA256).Hash.ToLowerInvariant() -cne $copy.Sha256) { throw } }
            } finally { if (Test-Path -LiteralPath $temporary) { $null=Assert-LocalArtifactPath $temporary; Remove-Item -LiteralPath $temporary -Force } }
        }
        $null=Assert-LocalArtifactPath $copy.Target
        if ((Get-FileHash -LiteralPath $copy.Target -Algorithm SHA256).Hash.ToLowerInvariant() -cne $copy.Sha256) { throw 'Private tool changed after hydration; no tool was executed.' }
    }
    [pscustomobject]@{PublisherPath=(Join-Path $targetRoot 'Publish-LocalDatabaseSnapshot.ps1');ExporterPath=(Join-Path $targetRoot 'Export-PrivateDatabaseFixtures.ps1');ManifestSha256=$verified.ManifestSha256;Version=$verified.Manifest.packageVersion}
}

Export-ModuleMember -Function Assert-LocalArtifactVersion,Assert-LocalArtifactPath,Resolve-LocalArtifactFile,Get-LocalArtifactCatalogPolicy,Test-LocalDatabaseArtifact,Import-LocalDatabaseAssets,Import-LocalDatabaseTools,Invoke-LocalArtifactTransfer,New-ArtifactToolTransferException,Invoke-ArtifactToolFallback
