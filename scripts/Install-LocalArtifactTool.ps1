#Requires -Version 7.4
[CmdletBinding()]
param([string] $AccessToken)
$ErrorActionPreference='Stop'
$artifactToolVersion='0.2.582'
$artifactToolArchiveSha256='8c57c9b0cb11631a47876f9caa5a571dcd6c199a8d5d7dda0d5a71393ceeaf18'
$artifactToolArchiveLength=79785470L
if (!(Get-Command Assert-LocalArtifactPath -ErrorAction SilentlyContinue)) { Import-Module (Join-Path $PSScriptRoot 'LocalDatabaseArtifact.psm1') }

function Test-ArtifactToolCache([string] $Directory,[string] $ExpectedSha256) {
    $root=Assert-LocalArtifactPath $Directory
    $archivePath=Resolve-LocalArtifactFile $root 'tool.zip'
    if (!(Test-Path -LiteralPath $archivePath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $archivePath).Hash.ToLowerInvariant() -cne $ExpectedSha256) { throw 'ArtifactTool archive does not match its reviewed checksum.' }
    $archive=[IO.Compression.ZipFile]::OpenRead($archivePath)
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $total=0L
    try {
        if ($archive.Entries.Count -gt 1000) { throw 'ArtifactTool archive has too many entries.' }
        foreach ($entry in $archive.Entries) {
            # Microsoft's Windows archive uses backslashes for localized resource paths.
            $relative=$entry.FullName.Replace('\','/').TrimEnd('/')
            $path=Resolve-LocalArtifactFile $root $relative
            if (($entry.ExternalAttributes -shr 16 -band 0xF000) -eq 0xA000) { throw 'ArtifactTool archive contains a symbolic link.' }
            if (!$entry.Name) { continue }
            $total+=$entry.Length
            if ($total -gt 536870912 -or !$seen.Add($relative) -or $relative -ceq 'tool.zip') { throw 'ArtifactTool archive has an invalid or oversized inventory.' }
            if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -ne $entry.Length) { throw 'Cached ArtifactTool file is missing or has changed.' }
            $source=$entry.Open()
            try { $expected=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($source)).ToLowerInvariant() } finally { $source.Dispose() }
            if ((Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant() -cne $expected) { throw 'Cached ArtifactTool file failed checksum validation.' }
        }
    } finally { $archive.Dispose() }
    foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'ArtifactTool cache contains a reparse point.' }
        if (!$item.PSIsContainer) {
            $relative=[IO.Path]::GetRelativePath($root,$item.FullName).Replace('\','/')
            if ($relative -cne 'tool.zip' -and !$seen.Contains($relative)) { throw 'ArtifactTool cache contains an unlisted file.' }
        }
    }
    $executable=Resolve-LocalArtifactFile $root 'artifacttool.exe'
    if (!$seen.Contains('artifacttool.exe')) { throw 'The reviewed ArtifactTool executable is missing.' }
    $signature=Get-AuthenticodeSignature -LiteralPath $executable
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '^CN=Microsoft Corporation,') { throw 'ArtifactTool must have a valid Microsoft Authenticode signature.' }
    return $root
}

function Expand-ArtifactToolArchive([string] $ArchivePath,[string] $Directory,[string] $ExpectedSha256) {
    if ((Get-FileHash -LiteralPath $ArchivePath).Hash.ToLowerInvariant() -cne $ExpectedSha256) { throw 'Official ArtifactTool download failed the pinned archive checksum.' }
    $root=Assert-LocalArtifactPath $Directory
    $archive=[IO.Compression.ZipFile]::OpenRead($ArchivePath)
    $paths=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $total=0L
    try {
        if ($archive.Entries.Count -gt 1000) { throw 'ArtifactTool archive has too many entries.' }
        foreach ($entry in $archive.Entries) {
            $relative=$entry.FullName.Replace('\','/').TrimEnd('/')
            $null=Resolve-LocalArtifactFile $root $relative
            $total+=$entry.Length
            if ($total -gt 536870912 -or !$paths.Add($relative) -or $relative -ceq 'tool.zip' -or
                ($entry.ExternalAttributes -shr 16 -band 0xF000) -eq 0xA000) { throw 'ArtifactTool archive has an invalid or oversized inventory.' }
        }
    } finally { $archive.Dispose() }
    [IO.Compression.ZipFile]::ExtractToDirectory($ArchivePath,$root)
}

function Get-ArtifactToolReleaseUri([string] $Token) {
    if (!$Token) { throw 'A fresh Entra token is required for official ArtifactTool discovery.' }
    $uri='https://vsblob.dev.azure.com/BattleLedger/_apis/clienttools/ArtifactTool/release?osName=Windows&arch=AMD64&version=0.2.582&api-version=5.0-preview'
    try { $release=Invoke-RestMethod -Uri $uri -Headers @{Authorization='Bearer '+$Token} -TimeoutSec 45 -MaximumRedirection 0 }
    catch { throw 'Official ArtifactTool metadata could not be verified; private response suppressed.' }
    $download=$null
    if ($release.name -cne 'ArtifactTool' -or $release.version -cne '0.2.582' -or $release.rid -cne 'win-x64' -or
        ![Uri]::TryCreate([string]$release.uri,[UriKind]::Absolute,[ref]$download) -or $download.Scheme -cne 'https' -or
        $download.Port -ne 443 -or $download.UserInfo -or $download.Fragment -or $download.Host -cnotmatch '^[a-z0-9]+\.vsblob\.vsassets\.io$') {
        throw 'Official ArtifactTool metadata has an unexpected version or download source.'
    }
    return $download
}

function Save-ArtifactToolArchive([Uri] $Uri,[string] $Directory,[long] $ExpectedLength) {
    # Bound total bytes and time. Parallel ranges avoid slow single-connection downloads;
    # every range, total length and the final pinned SHA256 are verified before execution.
    if ($ExpectedLength -le 0 -or $ExpectedLength -gt 134217728) { throw 'Unsupported ArtifactTool archive size.' }
    $parts=@(); $cancel=[Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(5))
    try {
        for ($offset=0L; $offset -lt $ExpectedLength; $offset+=5000000L) {
            $end=[Math]::Min($offset+4999999L,$ExpectedLength-1)
            $handler=[Net.Http.HttpClientHandler]::new(); $handler.AllowAutoRedirect=$false
            $client=[Net.Http.HttpClient]::new($handler); $client.Timeout=[TimeSpan]::FromMinutes(5)
            $request=[Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get,$Uri)
            $request.Version=[Version]'1.1'; $request.VersionPolicy=[Net.Http.HttpVersionPolicy]::RequestVersionExact
            $request.Headers.Range=[Net.Http.Headers.RangeHeaderValue]::new($offset,$end)
            $parts+=[pscustomobject]@{Start=$offset;End=$end;Length=$end-$offset+1;Client=$client;Request=$request;
                Task=$client.SendAsync($request,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$cancel.Token);
                Response=$null;Stream=$null;Copy=$null;Path=(Join-Path $Directory "part-$offset.bin")}
        }
        foreach ($part in $parts) {
            $part.Response=$part.Task.GetAwaiter().GetResult()
            $range=$part.Response.Content.Headers.ContentRange
            if ([int]$part.Response.StatusCode -ne 206 -or !$range -or $range.From -ne $part.Start -or $range.To -ne $part.End -or
                $range.Length -ne $ExpectedLength -or $part.Response.Content.Headers.ContentLength -ne $part.Length) { throw 'Official ArtifactTool download returned an unexpected byte range.' }
            $part.Stream=[IO.File]::Open($part.Path,[IO.FileMode]::CreateNew)
            $part.Copy=$part.Response.Content.CopyToAsync($part.Stream,$cancel.Token)
        }
        foreach ($part in $parts) {
            $null=$part.Copy.GetAwaiter().GetResult(); $part.Stream.Dispose(); $part.Stream=$null
            if ((Get-Item -LiteralPath $part.Path).Length -ne $part.Length) { throw 'Official ArtifactTool download was incomplete.' }
        }
        $output=[IO.File]::Open((Join-Path $Directory 'tool.zip'),[IO.FileMode]::CreateNew)
        try {
            foreach ($part in $parts) {
                $source=[IO.File]::OpenRead($part.Path)
                try { $source.CopyTo($output) } finally { $source.Dispose() }
            }
        } finally { $output.Dispose() }
    } catch { throw 'Official ArtifactTool archive download failed; private response suppressed.' }
    finally {
        $cancel.Cancel()
        foreach ($part in $parts) {
            if ($part.Stream) { $part.Stream.Dispose() }; if ($part.Response) { $part.Response.Dispose() }
            $part.Request.Dispose(); $part.Client.Dispose()
            if (Test-Path -LiteralPath $part.Path) { Remove-Item -LiteralPath $part.Path -Force }
        }
        $cancel.Dispose()
    }
}

function Get-ArtifactToolCacheRoot {
    return Assert-LocalArtifactPath ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../.local-e2e/tools')))
}

function Install-VerifiedLocalArtifactTool([string] $Token) {
    if (!$IsWindows) { throw 'This verified ArtifactTool fallback applies only to Windows.' }
    $toolsRoot=Get-ArtifactToolCacheRoot
    $cache=Resolve-LocalArtifactFile $toolsRoot "artifacttool-$artifactToolVersion-win-x64"
    if (Test-Path -LiteralPath $cache) { return Test-ArtifactToolCache $cache $artifactToolArchiveSha256 }
    New-Item -ItemType Directory -Path $toolsRoot -Force | Out-Null
    $stage=Resolve-LocalArtifactFile $toolsRoot ('.artifacttool-'+[Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage | Out-Null
    try {
        $uri=Get-ArtifactToolReleaseUri $Token
        Save-ArtifactToolArchive $uri $stage $artifactToolArchiveLength
        Expand-ArtifactToolArchive (Join-Path $stage 'tool.zip') $stage $artifactToolArchiveSha256
        $null=Test-ArtifactToolCache $stage $artifactToolArchiveSha256
        try { [IO.Directory]::Move($stage,$cache) }
        catch { if (!(Test-Path -LiteralPath $cache -PathType Container)) { throw }; $null=Test-ArtifactToolCache $cache $artifactToolArchiveSha256 }
        return Test-ArtifactToolCache $cache $artifactToolArchiveSha256
    } finally {
        if (Test-Path -LiteralPath $stage) {
            $checked=Assert-LocalArtifactPath $stage
            if ([IO.Path]::GetDirectoryName($checked) -cne $toolsRoot -or [IO.Path]::GetFileName($checked) -notmatch '^\.artifacttool-[a-f0-9]{32}$') { throw 'Refusing unexpected ArtifactTool staging cleanup.' }
            Remove-Item -LiteralPath $checked -Recurse -Force
        }
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }
Install-VerifiedLocalArtifactTool $AccessToken
