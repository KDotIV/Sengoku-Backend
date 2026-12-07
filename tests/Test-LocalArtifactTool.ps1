#Requires -Version 7.4
$ErrorActionPreference='Stop'
$repo=Split-Path $PSScriptRoot
Import-Module (Join-Path $repo 'scripts/LocalDatabaseArtifact.psm1') -Force
. (Join-Path $repo 'scripts/Install-LocalArtifactTool.ps1')
$work=Join-Path $repo ('.local-e2e/artifacttool-unit-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$script:checks=0
function Assert([bool] $Condition,[string] $Message) { if (!$Condition) { throw $Message }; $script:checks++ }
function Rejected([scriptblock] $Action,[string] $Message) {
    try { & $Action | Out-Null } catch { Assert ($_.Exception.Message -like "*$Message*") "Unexpected rejection: $($_.Exception.Message)"; return }
    throw "Expected rejection: $Message"
}
function New-TestArchive([string] $Path,[System.Collections.IDictionary] $Files) {
    $stream=[IO.File]::Open($Path,[IO.FileMode]::CreateNew)
    $archive=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $Files.Keys) {
            $writer=[IO.StreamWriter]::new($archive.CreateEntry($name).Open())
            try { $writer.Write($Files[$name]) } finally { $writer.Dispose() }
        }
    } finally { $archive.Dispose(); $stream.Dispose() }
}
try {
    $script:attempts=0; $script:resolutions=0
    $arguments=@('artifacts','universal','download','--name','sengoku-database-bootstrap','--version','0.0.0-test','--path','C:/synthetic path')
    $normal={ param($TransferArguments,$TransferEnvironment)
        $script:attempts++
        Assert (($TransferArguments -join '|') -ceq ($arguments -join '|')) 'Universal arguments must be forwarded intact, including spaces and array boundaries.'
        Assert ($TransferEnvironment.AZURE_DEVOPS_EXT_PAT -ceq 'synthetic-token') 'Every attempt must receive the same explicit short-lived token.'
        Assert (!$TransferEnvironment.ContainsKey('AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH')) 'The first attempt must use the normal CLI path.'
    }
    Invoke-ArtifactToolFallback $arguments 'synthetic-token' $normal { $script:resolutions++; throw 'Resolver must not run after success.' }
    Assert ($attempts -eq 1 -and $resolutions -eq 0) 'A successful normal transfer must not install tools or retry.'
    $script:attempts=0
    Rejected { Invoke-ArtifactToolFallback $arguments 'synthetic-token' { $script:attempts++; throw (New-ArtifactToolTransferException 'download' '403 package authorization denied') } { $script:resolutions++; 'unused' } } 'private command output suppressed'
    Assert ($attempts -eq 1 -and $resolutions -eq 0) 'Ordinary package authorization failures must remain terminal.'
    $classified=New-ArtifactToolTransferException 'download' 'Failed to update Universal Packages tooling. TF400813: sensitive-identity'
    Assert ($classified.Data['ArtifactToolDiscoveryDenied'] -eq $true -and !$classified.Message.Contains('sensitive-identity')) 'The exact updater denial must carry a safe classification without private error details.'
    $nearMiss=New-ArtifactToolTransferException 'download' 'Failed to update Universal Packages tooling. network timeout'
    Assert (!$nearMiss.Data.Contains('ArtifactToolDiscoveryDenied')) 'Other updater failures must not be relabeled as the reviewed Windows denial.'
    $PSNativeCommandUseErrorActionPreference=$false
    $nativeError=& (Join-Path $PSHOME 'pwsh') -NoProfile -Command '[Console]::Error.WriteLine("ERROR: Failed to update Universal Packages tooling."); [Console]::Error.WriteLine("TF400813: synthetic-private-identity"); exit 1' 2>&1
    Assert ($LASTEXITCODE -eq 1) 'The regression must exercise a real native command failure.'
    $nativeClassified=New-ArtifactToolTransferException 'download' ($nativeError -join "`n")
    Assert ($nativeClassified.Data['ArtifactToolDiscoveryDenied'] -eq $true -and !$nativeClassified.Message.Contains('synthetic-private-identity')) 'Multiline native stderr must retain the reviewed denial classification without exposing private text.'
    $script:attempts=0; $script:resolutions=0
    $retry={ param($TransferArguments,$TransferEnvironment)
        $script:attempts++
        Assert (($TransferArguments -join '|') -ceq ($arguments -join '|')) 'Retry must preserve the full intended operation and exact version.'
        if ($script:attempts -eq 1) { throw (New-ArtifactToolTransferException 'download' 'Failed to update Universal Packages tooling. TF400813: denied') }
        Assert ($TransferEnvironment.AZURE_DEVOPS_EXT_ARTIFACTTOOL_OVERRIDE_PATH -ceq 'verified-tool-directory') 'Only the verified tool path may be supplied to the second attempt.'
    }
    if ($IsWindows) {
        Invoke-ArtifactToolFallback $arguments 'synthetic-token' $retry { param($Token) $script:resolutions++; Assert ($Token -ceq 'synthetic-token') 'Official discovery must receive the scoped token.'; 'verified-tool-directory' }
        Assert ($attempts -eq 2 -and $resolutions -eq 1) 'Only the exact Windows updater failure may install once and retry once.'
        $script:attempts=0; $script:resolutions=0
        Rejected { Invoke-ArtifactToolFallback $arguments 'synthetic-token' { $script:attempts++; throw (New-ArtifactToolTransferException 'download' 'Failed to update Universal Packages tooling. TF400813: denied') } { $script:resolutions++; 'verified' } } 'private command output suppressed'
        Assert ($attempts -eq 2 -and $resolutions -eq 1) 'A repeated failure must not cause unbounded retries.'
    } else {
        Rejected { Invoke-ArtifactToolFallback $arguments 'synthetic-token' $retry { $script:resolutions++; 'unused' } } 'private command output suppressed'
        Assert ($attempts -eq 1 -and $resolutions -eq 0) 'The Windows workaround must not change other platforms.'
    }

    $script:release=@{name='ArtifactTool';version='0.2.582';rid='win-x64';uri='https://officialtest.vsblob.vsassets.io/tool.zip?synthetic-signature=1'}
    function Invoke-RestMethod { param($Uri,$Headers,$TimeoutSec,$MaximumRedirection)
        Assert ($Uri -ceq 'https://vsblob.dev.azure.com/BattleLedger/_apis/clienttools/ArtifactTool/release?osName=Windows&arch=AMD64&version=0.2.582&api-version=5.0-preview') 'Tool discovery must target the fixed authenticated Microsoft endpoint and reviewed version.'
        Assert ($Headers.Authorization -ceq 'Bearer synthetic-token' -and $MaximumRedirection -eq 0) 'Token forwarding must stop at the trusted discovery endpoint.'
        return $script:release
    }
    $null=Get-ArtifactToolReleaseUri 'synthetic-token'
    foreach ($bad in @('http://officialtest.vsblob.vsassets.io/tool.zip','https://evil.example/tool.zip','https://officialtest.vsblob.vsassets.io.evil.example/tool.zip','https://user:password@officialtest.vsblob.vsassets.io/tool.zip','https://officialtest.vsblob.vsassets.io:444/tool.zip')) {
        $script:release.uri=$bad
        Rejected { Get-ArtifactToolReleaseUri 'synthetic-token' } 'unexpected version or download source'
    }
    $script:release.uri='https://officialtest.vsblob.vsassets.io/tool.zip'; $script:release.version='9.9.9'
    Rejected { Get-ArtifactToolReleaseUri 'synthetic-token' } 'unexpected version or download source'
    $script:release.version='0.2.582'
    $fixture=Join-Path $work 'fixture.zip'
    New-TestArchive $fixture ([ordered]@{'artifacttool.exe'='synthetic Microsoft tool';'Dependency.dll'='synthetic dependency'})
    $fixtureHash=(Get-FileHash -LiteralPath $fixture).Hash.ToLowerInvariant()
    $cache=Join-Path $work 'cache'; New-Item -ItemType Directory -Path $cache | Out-Null
    Copy-Item -LiteralPath $fixture -Destination (Join-Path $cache 'tool.zip')
    Expand-ArtifactToolArchive (Join-Path $cache 'tool.zip') $cache $fixtureHash
    $script:signatureStatus='Valid'
    function Get-AuthenticodeSignature { param($LiteralPath) return [pscustomobject]@{Status=$script:signatureStatus;SignerCertificate=[pscustomobject]@{Subject='CN=Microsoft Corporation, O=Microsoft Corporation'}} }
    $null=Test-ArtifactToolCache $cache $fixtureHash
    Rejected { Test-ArtifactToolCache $cache ('0'*64) } 'reviewed checksum'
    Add-Content -LiteralPath (Join-Path $cache 'Dependency.dll') 'tampered'
    Rejected { Test-ArtifactToolCache $cache $fixtureHash } 'has changed'
    Remove-Item -LiteralPath (Join-Path $cache 'Dependency.dll')
    [IO.Compression.ZipFile]::ExtractToDirectory($fixture,$cache,$true)
    $script:signatureStatus='NotSigned'
    Rejected { Test-ArtifactToolCache $cache $fixtureHash } 'valid Microsoft Authenticode'
    $script:signatureStatus='Valid'
    Set-Content -LiteralPath (Join-Path $cache 'unexpected.exe') 'unexpected'
    Rejected { Test-ArtifactToolCache $cache $fixtureHash } 'unlisted file'
    Remove-Item -LiteralPath (Join-Path $cache 'unexpected.exe')
    $unsafe=Join-Path $work 'unsafe.zip'
    New-TestArchive $unsafe ([ordered]@{'artifacttool.exe'='valid first';'../escaped.dll'='unsafe'})
    $unsafeTarget=Join-Path $work 'unsafe-target'; New-Item -ItemType Directory -Path $unsafeTarget | Out-Null
    Rejected { Expand-ArtifactToolArchive $unsafe $unsafeTarget (Get-FileHash $unsafe).Hash.ToLowerInvariant() } 'invalid relative path'
    Assert (@(Get-ChildItem $unsafeTarget).Count -eq 0 -and !(Test-Path (Join-Path $work 'escaped.dll'))) 'Archive path validation must finish before any extraction.'
    $unsafeWindows=Join-Path $work 'unsafe-windows.zip'
    New-TestArchive $unsafeWindows ([ordered]@{'artifacttool.exe'='valid first';'..\escaped.dll'='unsafe'})
    Rejected { Expand-ArtifactToolArchive $unsafeWindows $unsafeTarget (Get-FileHash $unsafeWindows).Hash.ToLowerInvariant() } 'invalid relative path'
    if ($IsWindows) {
        $localized=Join-Path $work 'localized.zip'
        New-TestArchive $localized ([ordered]@{'artifacttool.exe'='synthetic tool';'fr\Resource.dll'='localized resource'})
        $localizedRoot=Join-Path $work 'localized'; New-Item -ItemType Directory -Path $localizedRoot | Out-Null
        Copy-Item $localized (Join-Path $localizedRoot 'tool.zip')
        $localizedHash=(Get-FileHash $localized).Hash.ToLowerInvariant()
        Expand-ArtifactToolArchive (Join-Path $localizedRoot 'tool.zip') $localizedRoot $localizedHash
        $null=Test-ArtifactToolCache $localizedRoot $localizedHash
        Assert (Test-Path (Join-Path $localizedRoot 'fr/Resource.dll')) 'Microsoft Windows backslash resource paths must validate and extract safely.'
    }
    if ($IsWindows) {
        $script:installs=0
        $artifactToolArchiveSha256=$fixtureHash
        $artifactToolArchiveLength=(Get-Item $fixture).Length
        function Get-ArtifactToolCacheRoot { return Join-Path $work 'installed-tools' }
        function Save-ArtifactToolArchive { param($Uri,$Directory,$ExpectedLength) $script:installs++; Copy-Item -LiteralPath $fixture -Destination (Join-Path $Directory 'tool.zip') }
        $installed=Install-VerifiedLocalArtifactTool 'synthetic-token'
        Assert ($installs -eq 1 -and (Test-Path (Join-Path $installed 'artifacttool.exe'))) 'First install must validate before activating the cache.'
        $null=Install-VerifiedLocalArtifactTool 'synthetic-token'
        Assert ($installs -eq 1) 'A verified cached tool must not download again.'
        Add-Content -LiteralPath (Join-Path $installed 'Dependency.dll') 'tampered'
        Rejected { Install-VerifiedLocalArtifactTool 'synthetic-token' } 'has changed'
        Assert ($installs -eq 1) 'Corrupt cached tool files must fail closed instead of being silently replaced.'
    }
    Write-Host "PASS $script:checks ArtifactTool fallback checks (synthetic archives and mocked network/signatures)."
} finally {
    $checked=[IO.Path]::GetFullPath($work); $parent=[IO.Path]::GetFullPath((Join-Path $repo '.local-e2e'))
    if ([IO.Path]::GetDirectoryName($checked) -cne $parent -or [IO.Path]::GetFileName($checked) -notmatch '^artifacttool-unit-[a-f0-9]{32}$') { throw 'Refusing unexpected ArtifactTool test cleanup.' }
    Remove-Item -LiteralPath $checked -Recurse -Force
}
# The deliberate native failure above must not leak exit code 1 to CI's pwsh wrapper.
exit 0
