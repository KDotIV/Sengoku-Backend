#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Version, [Parameter(Mandatory)][string] $SourceRevision,
    [string] $WorkDirectory = '.local-e2e/database-release')
$ErrorActionPreference='Stop'
$qaPrivateTools=& (Join-Path $PSScriptRoot 'Sync-PrivateDatabaseTools.ps1')
. $qaPrivateTools.PublisherPath -Version $Version -SourceRevision $SourceRevision -WorkDirectory $WorkDirectory

# Used only by existing operator diagnostics. The capture job never reads app credentials.
function Get-QaSnapshotConnection($Settings, $ConnectionStrings) {
    $candidates=@($Settings | Where-Object { $_.name.Replace('__',':') -ceq 'ConnectionStrings:AlexandriaConnectionString' } | ForEach-Object value)
    # The explicit application setting is the canonical QA source. Legacy App Service
    # connection-string entries are used only when that explicit setting is absent.
    if (!$candidates.Count) { $candidates=@($ConnectionStrings | Where-Object name -CEQ 'AlexandriaConnectionString' | ForEach-Object connectionString) }
    if ($candidates.Count -ne 1 -or [string]::IsNullOrWhiteSpace($candidates[0])) { throw 'QA App Service must expose one unambiguous Alexandria database configuration.' }
    try { $builder=[System.Data.Common.DbConnectionStringBuilder]::new(); $builder.set_ConnectionString([string]$candidates[0]) }
    catch { throw 'QA database configuration is not a supported connection string; value suppressed.' }
    $parsed=@{}
    foreach ($definition in @(@('host','Host','Server'),@('database','Database','Initial Catalog'),@('username','Username','User ID','UserId','User Name','UID'),@('password','Password','Pwd'),@('port','Port'))) {
        $values=@($definition | Select-Object -Skip 1 | Where-Object { $builder.ContainsKey($_) } | ForEach-Object { [string]$builder[$_] })
        if ($values.Count -gt 1) { throw 'QA database configuration contains ambiguous aliases.' }
        $parsed[$definition[0]]=if ($values.Count) { $values[0] } else { '' }
    }
    if (!$parsed.port) { $parsed.port='5432' }
    if ($parsed.host -cne 'alexandia-qa.postgres.database.azure.com' -or $parsed.database -cne 'qa' -or $parsed.port -cne '5432') {
        throw 'Snapshot capture is restricted to the reviewed QA server and qa database.'
    }
    if ($parsed.username -cnotmatch '^[A-Za-z0-9_@.-]+$' -or [string]::IsNullOrEmpty($parsed.password) -or $parsed.password.Contains("`r") -or $parsed.password.Contains("`n")) {
        throw 'QA snapshot credentials cannot be represented safely in libpq credential files.'
    }
    return $parsed
}

function Get-QaSnapshotReader {
    # The vault supplies only the password. Neither the runner nor the secret can
    # redirect the database target or select a privileged application identity.
    $document=$null
    try {
        $json=Invoke-SnapshotProcess az @('keyvault','secret','show','--vault-name','bl-sengoku-backend-qa-kv',
            '--name','sengoku-qa-snapshot-reader-password','--query','value','--output','json','--only-show-errors') -TimeoutSeconds 60
        $document=[System.Text.Json.JsonDocument]::Parse([string]$json, [System.Text.Json.JsonDocumentOptions]::new())
        $password=$document.RootElement.GetString()
        if ([string]::IsNullOrWhiteSpace($password) -or $password.IndexOfAny([char[]]@(0,10,13)) -ge 0) {
            throw 'Invalid snapshot password.'
        }
        return @{host='alexandia-qa.postgres.database.azure.com';port='5432';database='qa';
            username='sengoku_qa_snapshot_reader';password=$password}
    } catch {
        throw 'Unable to load the QA snapshot reader password. Check the dedicated Key Vault secret and its read permission.'
    } finally {
        if ($document) { $document.Dispose() }
        $json=$null
        $password=$null
    }
}

function Get-QaSnapshotCaptureArguments([string] $CredentialDirectory, [string] $ContainerName, [string] $Owner) {
    if ($CredentialDirectory.IndexOfAny([char[]]",`r`n") -ge 0) { throw 'Unsupported QA credential directory.' }
    if ($Owner -cnotmatch '^[a-f0-9]{32}$' -or $ContainerName -cne "sengoku-qa-capture-$Owner") { throw 'Invalid QA capture container ownership.' }
    return @('run','--rm','--name',$ContainerName,'--label',"io.sengoku.snapshot-capture.owner=$Owner",'--security-opt','no-new-privileges=true',
        '--mount',"type=bind,source=$CredentialDirectory,target=/run/secrets,readonly",
        '--env','PGSERVICEFILE=/run/secrets/qa.pg_service.conf',
        'postgres@sha256:64c8b0d31e4ab6ea665e8426ea406a94bf52de3c05b3a4a8bf713704eefa9328',
        # Docker Desktop mounts can appear 0777; libpq needs a private copy inside Linux.
        'sh','-c','umask 077; cp /run/secrets/qa.pgpass /tmp/qa.pgpass; exec pg_dump "$@"','snapshot-capture',
        '--dbname=service=snapshot','--format=custom','--no-owner','--no-acl','--no-password','--lock-wait-timeout=30s')
}

function Remove-QaSnapshotCaptureContainer([string] $ContainerName, [string] $Owner) {
    if ($Owner -cnotmatch '^[a-f0-9]{32}$' -or $ContainerName -cne "sengoku-qa-capture-$Owner") { throw 'Invalid QA capture container ownership.' }
    # `docker run --rm` can outlive a killed client. Discover the exact name, then
    # verify its ownership and delete by immutable ID so a name replacement is safe.
    $inspection=(Invoke-SnapshotProcess docker @('ps','--all','--no-trunc','--filter',"name=^/$ContainerName$",'--format','{{.ID}}|{{.Label "io.sengoku.snapshot-capture.owner"}}')).Trim()
    if (!$inspection) { return }
    if ($inspection -cnotmatch '^(?<id>[a-f0-9]{64})\|(?<owner>[a-f0-9]{32})$' -or $Matches.owner -cne $Owner) {
        throw 'QA capture container ownership changed; refusing Docker cleanup.'
    }
    $null=Invoke-SnapshotProcess docker @('rm','--force','--volumes',$Matches.id)
}

function Assert-QaSnapshotLocalDockerEndpoint([string] $Endpoint) {
    $localEndpoint=$Endpoint -match '^npipe:/{2,4}\./pipe/[^/?#\r\n]+$' -or $Endpoint -match '^unix:///[^?#\r\n]+$'
    if (!$localEndpoint -and $Endpoint -match '^tcp://') {
        $uri=$null
        if ([Uri]::TryCreate($Endpoint,[UriKind]::Absolute,[ref]$uri)) {
            $address=$null
            $localEndpoint=$uri.Host -ieq 'localhost' -or
                ([Net.IPAddress]::TryParse($uri.Host.Trim('[',']'),[ref]$address) -and [Net.IPAddress]::IsLoopback($address))
        }
    }
    if (!$localEndpoint) { throw 'QA capture requires a local Docker engine.' }
}

function Write-QaSnapshotCredentials($Connection, [string] $Directory) {
    New-Item -ItemType Directory -Path $Directory | Out-Null
    if (!$IsWindows) { [IO.File]::SetUnixFileMode($Directory,[IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) }
    else {
        $acl=[Security.AccessControl.DirectorySecurity]::new()
        $acl.SetAccessRuleProtection($true,$false)
        $rule=[Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.WindowsIdentity]::GetCurrent().User,'FullControl','ContainerInherit,ObjectInherit','None','Allow')
        $acl.AddAccessRule($rule); Set-Acl -LiteralPath $Directory -AclObject $acl
    }
    $escape={param([string]$Value) $Value.Replace('\','\\').Replace(':','\:')}
    $pass=Join-Path $Directory 'qa.pgpass'
    $line=(@($Connection.host,$Connection.port,$Connection.database,$Connection.username,$Connection.password) | ForEach-Object { & $escape $_ }) -join ':'
    [IO.File]::WriteAllText($pass,$line+"`n")
    $service=Join-Path $Directory 'qa.pg_service.conf'
    $roots=Join-Path $Directory 'qa-roots.pem'
    $rootStore=[Security.Cryptography.X509Certificates.X509Store]::new([Security.Cryptography.X509Certificates.StoreName]::Root,[Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine)
    try {
        $rootStore.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly)
        $pem=[Text.StringBuilder]::new()
        foreach ($certificate in $rootStore.Certificates) {
            try { $null=$pem.AppendLine($certificate.ExportCertificatePem()) }
            finally { $certificate.Dispose() }
        }
        if (!$pem.Length) { throw 'The runner trusted root store is empty; verified QA TLS requires trusted public CA certificates.' }
        [IO.File]::WriteAllText($roots,$pem.ToString())
    } finally { $rootStore.Dispose() }
    [IO.File]::WriteAllText($service,(@('[snapshot]',"host=$($Connection.host)","port=$($Connection.port)","dbname=$($Connection.database)","user=$($Connection.username)",
        'sslmode=verify-full','sslrootcert=/run/secrets/qa-roots.pem','passfile=/tmp/qa.pgpass','options=-c default_transaction_read_only=on','connect_timeout=30') -join "`n")+"`n")
    if (!$IsWindows) { foreach ($file in @($pass,$service,$roots)) { [IO.File]::SetUnixFileMode($file,[IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite) } }
}

function Assert-QaSnapshotLiveRevision([string] $Revision) {
    # Provider also checks the Dispatcher revision. The snapshot identity needs
    # no App Service permissions and must never follow a redirect to another host.
    $uri='https://sengoku-alexandria-qa.azurewebsites.net/health/ready'
    for ($attempt=1; $attempt -le 3; $attempt++) {
        try {
            $response=Invoke-WebRequest -Uri $uri -MaximumRedirection 0 -SkipHttpErrorCheck `
                -ConnectionTimeoutSeconds 15 -OperationTimeoutSeconds 30
        } catch [Net.Http.HttpRequestException] {
            if ($attempt -eq 3) { throw 'QA readiness request failed.' }
            Start-Sleep -Seconds 5
            continue
        }
        if ($response.StatusCode -eq 200) { break }
        if ($attempt -eq 3 -or $response.StatusCode -notin @(408,500,502,503,504)) { throw 'QA readiness request failed.' }
        Start-Sleep -Seconds 5
    }
    $document=$null
    try {
        $document=[Text.Json.JsonDocument]::Parse([string]$response.Content, [Text.Json.JsonDocumentOptions]::new())
        $report=$document.RootElement
        if ($report.GetProperty('status').GetString() -cne 'ready' -or $report.GetProperty('revision').GetString() -cne $Revision) {
            throw 'Mismatched readiness.'
        }
    } catch {
        throw 'QA readiness did not confirm the exact snapshot revision.'
    } finally {
        if ($document) { $document.Dispose() }
    }
}

function Invoke-QaSnapshotProducer([string] $RawDump, [string] $Assets, [string] $ReleaseVersion, [string] $PolicyVersion, [string] $Revision, [string] $Output) {
    $null=& (Join-Path $PSScriptRoot 'Build-LocalDatabaseArtifact.ps1') -QaDumpPath $RawDump `
        -SanitizationSqlPath (Join-Path $Assets 'local/sanitize.sql') -ValidationSqlPath (Join-Path $Assets 'local/validate.sql') `
        -DatabaseRoot $Assets -Version $ReleaseVersion -PolicyVersion $PolicyVersion -SourceRevision $Revision `
        -DatasetKind sanitized-qa -OutputDirectory $Output -PrivateToolRoot $PSScriptRoot -DiscardPrivateDiagnostics
}

function Get-QaSnapshotPolicyManifest {
    # Prepare populated the cache under the publisher identity. Verify the repository
    # pin again after the identity switch without hydrating developer overrides.
    $artifact=& (Join-Path $PSScriptRoot 'Sync-LocalDatabaseArtifact.ps1') -SkipHydration
    return $artifact.Manifest
}

function Assert-QaSnapshotPolicy($Prepared, [string] $Assets) {
    # Only the original Junes 010 package predates the bracket catalog.
    # The private SQL checks the exact schema versions reviewed for each policy.
    $baseline='qa-schema-20261213-junes10-v8'
    # Use ordinal string equality. PowerShell's linguistic comparisons can ignore invisible characters.
    $catalogPolicies=@(Get-LocalArtifactCatalogPolicy)
    $policy=$Prepared.PSObject.Properties['policyVersion']
    if (!$policy -or $policy.Value -isnot [string] -or
        (!$baseline.Equals($policy.Value,[StringComparison]::Ordinal) -and !$catalogPolicies.Contains($policy.Value))) {
        throw 'QA capture requires a reviewed private policy covering Junes 010, 011, 013, 014, 015, 016, 017, the combined 018 and 019 release, or 020. Check the exact policy identifier in the pinned artifact.'
    }
    $manifest=Get-QaSnapshotPolicyManifest
    if ($manifest.datasetKind -cne 'sanitized-qa' -or $manifest.sanitization.policyVersion -isnot [string] -or
        !$manifest.sanitization.policyVersion.Equals($policy.Value,[StringComparison]::Ordinal)) {
        throw 'Prepared policy does not match the reviewed database artifact.'
    }
    $required=@('local/sanitize.sql','local/validate.sql','migrations/007_RequestScheduler.sql')
    $projection='migrations/008_JunesBracketCatalog.sql'
    if ($catalogPolicies.Contains($policy.Value)) {
        $required+=$projection
    } elseif ($manifest.files.path -contains "database/$projection" -or
              (Test-Path -LiteralPath (Resolve-LocalArtifactFile $Assets $projection))) {
        throw 'Migration 008 requires the reviewed bracket catalog policy.'
    }
    foreach ($name in $required) {
        $entry=@($manifest.files | Where-Object path -CEQ "database/$name")
        $file=Resolve-LocalArtifactFile $Assets $name
        if ($entry.Count -ne 1 -or !(Test-Path -LiteralPath $file -PathType Leaf) -or
            (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash -ne $entry[0].sha256) {
            throw "Private snapshot SQL does not match the pinned manifest for $name."
        }
    }
}

function Invoke-QaSnapshotCapture([string] $ReleaseVersion, [string] $Revision, [string] $Directory) {
    $null=Assert-SnapshotRelease $ReleaseVersion $Revision
    $work=Get-SnapshotWorkRoot $Directory
    $prepared=Get-Content -LiteralPath (Join-Path $work 'prepared.json') -Raw | ConvertFrom-Json
    $assets=Assert-LocalArtifactPath (Join-Path $work 'database')
    if ($prepared.version -cne $ReleaseVersion -or $prepared.sourceRevision -cne $Revision -or $prepared.databaseRoot -cne $assets) { throw 'Prepared snapshot assets do not match this release.' }
    Assert-QaSnapshotPolicy $prepared $assets
    # Reject a remote Docker engine before mounting credentials or any private dump.
    $context=if ($env:DOCKER_CONTEXT) { $env:DOCKER_CONTEXT } elseif (!$env:DOCKER_HOST) { (Invoke-SnapshotProcess docker @('context','show')).Trim() } else { $null }
    $endpoint=if ($context) { (Invoke-SnapshotProcess docker @('context','inspect',$context,'--format','{{.Endpoints.docker.Host}}')).Trim() } else { $env:DOCKER_HOST }
    Assert-QaSnapshotLocalDockerEndpoint $endpoint
    Assert-QaSnapshotLiveRevision $Revision
    $connection=Get-QaSnapshotReader
    $credentials=Join-Path $work ('credentials-'+[Guid]::NewGuid().ToString('N'))
    $rawDump=Join-Path $work ('qa-'+[Guid]::NewGuid().ToString('N')+'.dump')
    $captureOwner=[Guid]::NewGuid().ToString('N')
    $captureContainer="sengoku-qa-capture-$captureOwner"
    try {
        Write-QaSnapshotCredentials $connection $credentials
        $connection=$null
        $null=Invoke-SnapshotProcess docker (Get-QaSnapshotCaptureArguments $credentials $captureContainer $captureOwner) -OutputPath $rawDump
        Invoke-QaSnapshotProducer $rawDump $assets $ReleaseVersion $prepared.policyVersion $Revision (Join-Path $work 'package')
    } finally {
        try { Remove-QaSnapshotCaptureContainer $captureContainer $captureOwner }
        finally {
            $connection=$null
            $pathComparison=if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
            foreach ($file in @($rawDump,(Join-Path $credentials 'qa.pgpass'),(Join-Path $credentials 'qa.pg_service.conf'),(Join-Path $credentials 'qa-roots.pem'))) {
                $checked=Assert-LocalArtifactPath $file
                if (!$checked.StartsWith($work+[IO.Path]::DirectorySeparatorChar,$pathComparison)) { throw 'QA capture cleanup escaped its workspace.' }
                if (Test-Path -LiteralPath $checked -PathType Leaf) { Remove-Item -LiteralPath $checked -Force }
            }
            if (Test-Path -LiteralPath $credentials -PathType Container) { Remove-Item -LiteralPath $credentials }
        }
    }
    Write-Host 'Captured QA read-only, sanitized and validated the local snapshot, and removed raw capture credentials and data.'
}

if ($MyInvocation.InvocationName -eq '.') { return }
Invoke-QaSnapshotCapture $Version $SourceRevision $WorkDirectory
