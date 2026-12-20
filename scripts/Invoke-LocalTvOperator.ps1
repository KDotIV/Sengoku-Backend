#requires -Version 7.4
using namespace System.Net.Http
using namespace System.Text.Json
<#
.SYNOPSIS
Run one TV operator request against the disposable local Provider and Junes rehearsal.
.EXAMPLE
./scripts/Invoke-LocalTvOperator.ps1
.EXAMPLE
./scripts/Invoke-LocalTvOperator.ps1 -Action Command -File ./delay.json -ConfirmChange
.EXAMPLE
./scripts/Invoke-LocalTvOperator.ps1 -Action Receipt -RequestId $requestId
.EXAMPLE
./scripts/Invoke-LocalTvOperator.ps1 -Action NetworkCheck
.EXAMPLE
./scripts/Invoke-LocalTvOperator.ps1 -Action Preview -File ./changes.json
.EXAMPLE
./scripts/Invoke-LocalTvOperator.ps1 -Action Commit -File ./reviewed.json -ConfirmChange
#>
[CmdletBinding()]
param(
    [ValidateSet('Status','Receipt','Command','Preview','Commit','NetworkCheck')] [string] $Action = 'Status',
    [guid] $RequestId = [guid]::Empty,
    [string] $File,
    [switch] $ConfirmChange
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$changing = $Action -in 'Command','Commit'
$post = $changing -or $Action -eq 'Preview'
if ($changing -ne $ConfirmChange.IsPresent) { throw 'Use -ConfirmChange only for a reviewed Command or Commit.' }
if (($Action -eq 'Receipt') -ne $PSBoundParameters.ContainsKey('RequestId') -or
    ($Action -eq 'Receipt' -and $RequestId -eq [guid]::Empty)) {
    throw 'Supply -RequestId with a nonempty UUID only for Receipt. Include write IDs in the reviewed JSON.'
}
if ($post -ne $PSBoundParameters.ContainsKey('File')) { throw 'Supply -File for Command, Preview or Commit only.' }
$route = switch ($Action) {
    Status  { 'status' }
    NetworkCheck { 'active-networks' }
    Receipt { "receipts/$RequestId" }
    Command { 'commands' }
    Preview { 'adjustments/preview' }
    Commit  { 'adjustments/commit' }
}

# Forward the original JSON, including exact timestamp precision. Provider owns schema validation.
$body = $null
if ($post) {
    $document = $null
    try {
        $path = [IO.Path]::GetFullPath($File, $PWD.ProviderPath)
        if ($path -match '^[\\/]{2}' -or [IO.FileInfo]::new($path).Length -gt 32768) { throw }
        $body = [IO.File]::ReadAllText($path, [Text.UTF8Encoding]::new($false, $true))
        $document = [JsonDocument]::Parse($body)
        $root = $document.RootElement
        if ($root.ValueKind -ne 'Object') { throw }
        if ($Action -in 'Preview','Commit' -and $root.GetProperty('changes').ValueKind -ne 'Array') { throw }
        if ($changing) {
            $RequestId = $root.GetProperty('requestId').GetGuid()
            if ($RequestId -eq [guid]::Empty -or !$root.GetProperty('confirm').GetBoolean()) { throw }
            if ($Action -eq 'Command' -and $root.GetProperty('action').GetString() -cnotin 'markDelayed','editSlot') { throw }
        }
    } catch {
        throw 'Supply a local JSON object up to 32 KiB. Preview and Commit require a changes array. Writes require a requestId UUID and confirm set to true. Commands allow markDelayed or editSlot.'
    } finally { if ($document) { $document.Dispose() } }
}

$origin = 'https://127.0.0.1:7028'
try {
    $provider = Get-Content -LiteralPath "$PSScriptRoot/../.local-e2e/tv-operator/provider.json" -Raw | ConvertFrom-Json
    if ($provider.baseUrl -cne $origin -or $provider.certificateSha256 -notmatch '^[0-9a-f]{64}$') { throw }
} catch { throw 'Start the disposable local Provider with -Serve and -JunesOperatorConnection before using this tool.' }

# Certificate callbacks run outside the PowerShell runspace. Trust only this local host's ephemeral pin.
Add-Type -TypeDefinition @'
using System;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
public static class LocalTvOperatorTransport {
    public static HttpClientHandler Handler(string pin) => new HttpClientHandler {
        UseProxy = false, AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            cert != null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
            cert.NotBefore <= DateTime.Now && DateTime.Now <= cert.NotAfter &&
            String.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase)
    };
}
'@

function Send-LocalTvRequest([string] $Path, [switch] $Post, [string] $Json) {
    $request = $response = $null
    try {
        $request = [HttpRequestMessage]::new(($Post ? [HttpMethod]::Post : [HttpMethod]::Get), $Path)
        $request.Headers.Accept.ParseAdd('application/json')
        if ($Post) {
            $csrf = Send-LocalTvRequest '/api/user/Csrf' | ConvertFrom-Json
            $request.Headers.Add('X-CSRF-TOKEN', [string] $csrf.requestToken)
            if ($Json) { $request.Content = [StringContent]::new($Json, [Text.Encoding]::UTF8, 'application/json') }
        }
        $response = $client.SendAsync($request).GetAwaiter().GetResult()
        if ($Path -eq '/api/admin/junes/operations/active-networks') {
            # Only the disposable rehearsal is supported. Do not write addresses to the console or pipeline.
            if ($response.Headers.CacheControl.NoStore -ne $true) { throw }
            if ([int] $response.StatusCode -eq 200 -and $response.Content.Headers.ContentType.MediaType -eq 'application/json') {
                $stream = $response.Content.ReadAsStream()
                $snapshot = [JsonDocument]::Parse($stream)
                try {
                    $count = $snapshot.RootElement.GetProperty('networks').GetArrayLength()
                    return [pscustomobject]@{ HttpStatus = 200; NoStore = $true; Count = $count }
                } finally { $snapshot.Dispose() }
            }
            throw
        }
        if (!$response.IsSuccessStatusCode) { throw }
        if ([int] $response.StatusCode -eq 204) { return }
        if ($response.Content.Headers.ContentType.MediaType -ne 'application/json') { throw }
        return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    } catch {
        $status = if ($response) { "HTTP $([int] $response.StatusCode)" } else { 'no usable response' }
        $recovery = if ($changing -and $Path -like '/api/admin/*') {
            " Check -Action Receipt -RequestId $RequestId and current status before any further change."
        }
        throw "Local Provider $Path failed ($status). No retry was sent.$recovery"
    } finally {
        if ($response) { $response.Dispose() }
        if ($request) { $request.Dispose() }
    }
}

$client = [HttpClient]::new([LocalTvOperatorTransport]::Handler($provider.certificateSha256))
$client.BaseAddress = $origin
$client.Timeout = [TimeSpan]::FromSeconds(30)
$client.MaxResponseContentBufferSize = 2MB
$signedIn = $false
try {
    # The same synthetic account seeded by tests/LocalEnvironment in disposable mode.
    $null = Send-LocalTvRequest '/api/user/Login' -Post -Json '{"email":"admin@local.test","password":"LocalOnly-12345!"}'
    $signedIn = $true
    $session = Send-LocalTvRequest '/api/user/Session' | ConvertFrom-Json
    if ($session.isAdmin -isnot [bool] -or !$session.isAdmin) { throw 'Local Admin session required.' }
    Send-LocalTvRequest "/api/admin/junes/operations/$route" -Post:$post -Json $body
} finally {
    if ($signedIn) {
        try { $null = Send-LocalTvRequest '/api/user/Logout' -Post }
        catch { Write-Warning 'Local sign-out failed. No operator request was retried.' }
    }
    $client.Dispose()
}
