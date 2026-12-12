#requires -Version 7.4
[CmdletBinding()]
param([switch] $RequireWindows)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) {
    if ($RequireWindows) { throw 'Windows is required for QA session DPAPI tests.' }
    Write-Host 'SKIP QA session module integration: Windows DPAPI is required.'
    return
}
$repoRoot = Split-Path $PSScriptRoot
$workRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot '.local-e2e/qa-session'))
$testRoot = Join-Path $workRoot ('test-module-' + [guid]::NewGuid().ToString('N'))
$modulePath = Join-Path $repoRoot 'scripts/QaSession.psm1'
$wrapperPath = Join-Path $repoRoot 'scripts/Use-QaSession.ps1'
$module = Import-Module $modulePath -PassThru -Force
$script:checks = 0
$script:caseNumber = 0
$script:callbackEntered = $false
$script:lastHandle = [guid]::Empty
$secret = 'a' * 64
$privateDetail = 'SYNTHETIC-PRIVATE-UPSTREAM-DETAIL'
$identity = '{"userId":9,"isAdmin":true}'
$qaOrigin = 'https://sengoku-alexandria-qa.azurewebsites.net'
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
public sealed class QaSessionTestContent : StringContent {
    public bool WasDisposed;
    public QaSessionTestContent(string text) : base(text) {}
    protected override void Dispose(bool disposing) { WasDisposed = true; base.Dispose(disposing); }
}
public sealed class QaSessionTestRequest {
    public string Method, Uri, Body, Csrf, Cookie, Authorization, Accept;
}
public sealed class QaSessionTestHandler : HttpMessageHandler {
    public CookieContainer Cookies;
    public bool WasDisposed;
    public bool ThrowOnDispose;
    public int FailureAt = -1;
    public List<QaSessionTestRequest> Requests = new();
    public List<QaSessionTestContent> Contents = new();
    private Queue<(int Status, string Body, string Location)> responses = new();
    public void Add(int status, string body, string location = null) { responses.Enqueue((status, body, location)); }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        Requests.Add(new QaSessionTestRequest {
            Method = request.Method.Method, Uri = request.RequestUri.AbsoluteUri,
            Accept = request.Headers.Accept.ToString(),
            Body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct),
            Csrf = request.Headers.TryGetValues("X-CSRF-TOKEN", out var csrf) ? string.Join(",", csrf) : null,
            Cookie = Cookies?.GetCookieHeader(request.RequestUri),
            Authorization = request.Headers.Authorization?.ToString()
        });
        if (Requests.Count == FailureAt) throw new IOException("SYNTHETIC-PRIVATE-UPSTREAM-DETAIL");
        if (responses.Count == 0) throw new InvalidOperationException("Unexpected synthetic HTTP request.");
        var item = responses.Dequeue();
        var content = new QaSessionTestContent(item.Body);
        Contents.Add(content);
        var response = new HttpResponseMessage((HttpStatusCode)item.Status) { Content = content };
        response.Headers.TryAddWithoutValidation("X-Private-Response", "SYNTHETIC-PRIVATE-UPSTREAM-DETAIL");
        if (item.Location != null) response.Headers.Location = new Uri(item.Location);
        return response;
    }
    protected override void Dispose(bool disposing) {
        WasDisposed = true; base.Dispose(disposing);
        if (ThrowOnDispose) throw new IOException("SYNTHETIC-PRIVATE-UPSTREAM-DETAIL");
    }
}
'@
function Assert-That([bool] $Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
    $script:checks++
}
function Assert-Rejected([scriptblock] $Action, [string] $Message) {
    try { & $Action | Out-Null }
    catch {
        Assert-That (-not $_.Exception.Message.Contains($secret) -and -not $_.Exception.Message.Contains($privateDetail)) 'Errors must suppress synthetic secret and upstream details.'
        $script:checks++
        return
    }
    throw $Message
}
function New-Case([string] $Username = 'qa-admin-session', [string] $Token = $secret) {
    $script:caseNumber++
    $directory = Join-Path $testRoot ('case-' + $script:caseNumber)
    New-Item -ItemType Directory -Path $directory | Out-Null
    $path = Join-Path $directory 'qa-admin-session.clixml'
    $secure = ConvertTo-SecureString -String $Token -AsPlainText -Force
    try { [pscredential]::new($Username, $secure) | Export-Clixml -LiteralPath $path }
    finally { $secure.Dispose() }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = [Security.AccessControl.FileSecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($sid)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'Allow'))
    Set-Acl -LiteralPath $path -AclObject $acl
    $handler = [QaSessionTestHandler]::new()
    & $module {
        param($handler)
        $script:TestHandler = $handler
        function script:New-QaHttpHandler([Net.CookieContainer] $Cookies) {
            $script:TestHandler.Cookies = $Cookies
            return $script:TestHandler
        }
    } $handler
    return [pscustomobject]@{ Path=$path; Handler=$handler }
}
function Assert-Cleaned($Case, [bool] $HandlerCreated = $true) {
    Assert-That (-not (Test-Path -LiteralPath $Case.Path)) 'Session file must be deleted on completion or failure.'
    if ($HandlerCreated) { Assert-That $Case.Handler.WasDisposed 'HTTP handler must be disposed.' }
    Assert-That (@($Case.Handler.Contents | Where-Object { -not $_.WasDisposed }).Count -eq 0) 'Every HTTP response must be disposed.'
    Assert-That ((& $module { $script:QaSessions.Count }) -eq 0) 'No opaque handle may remain after the callback.'
    foreach ($request in $Case.Handler.Requests) {
        $uri = [uri]$request.Uri
        Assert-That ($uri.Scheme -ceq 'https' -and $uri.Host -ceq 'sengoku-alexandria-qa.azurewebsites.net' -and $uri.Port -eq 443) 'All HTTP requests must remain on fixed HTTPS QA.'
        Assert-That ($null -eq $request.Authorization -and $request.Uri -notmatch '(?i)/(login|logout|revoke|register|password)(/|$)') 'Requests must not create/revoke credentials or add authorization headers.'
        Assert-That ($request.Accept -ceq 'application/json') 'Request JSON for every response, including string-valued intake results.'
    }
}
try {
    $productionHandler = & $module { New-QaHttpHandler ([Net.CookieContainer]::new()) }
    try {
        Assert-That (-not $productionHandler.AllowAutoRedirect -and $productionHandler.UseCookies) 'Production transport must retain cookies but prohibit redirects.'
        Assert-That ($null -eq $productionHandler.ServerCertificateCustomValidationCallback) 'Production transport must preserve platform TLS certificate validation.'
    } finally { $productionHandler.Dispose() }
    Assert-That (@($module.ExportedFunctions.Keys | Sort-Object) -join ',' -ceq 'Invoke-QaSessionCheck,Invoke-QaSessionRequest') 'Public module must expose only verification and opaque session requests.'

    $case = New-Case
    $case.Handler.Add(200, '{"userId":9,"isAdmin":true,"privateField":"SYNTHETIC-PRIVATE-UPSTREAM-DETAIL"}')
    $summary = Invoke-QaSessionCheck -SessionPath $case.Path
    Assert-That ($summary.UserId -eq 9 -and $summary.IsAdmin -eq $true -and @($summary.PSObject.Properties).Count -eq 2) 'Default result must include only trusted user ID and Admin flag.'
    Assert-That ($case.Handler.Requests.Count -eq 1 -and $case.Handler.Requests[0].Uri -ceq "$qaOrigin/api/user/Session") 'Verification must issue exactly one fixed identity GET.'
    Assert-That ($case.Handler.Requests[0].Cookie -ceq "__Host-sengoku-session=$secret") 'Imported cookie must be used only in the private cookie container.'
    Assert-That (-not ($summary | ConvertTo-Json -Depth 5).Contains($secret)) 'Verification output must not expose the cookie.'
    Assert-Cleaned $case

    foreach ($denial in @(
        @{Status=401;Body=$privateDetail}, @{Status=403;Body=$privateDetail}, @{Status=302;Body=$privateDetail},
        @{Status=200;Body='{'}, @{Status=200;Body='null'}, @{Status=200;Body='{}'},
        @{Status=200;Body='{"userId":9,"isAdmin":false}'}, @{Status=200;Body='{"userId":9,"isAdmin":"true"}'},
        @{Status=200;Body='{"userId":0,"isAdmin":true}'}, @{Status=200;Body='{"userId":-1,"isAdmin":true}'},
        @{Status=200;Body='{"userId":1.5,"isAdmin":true}'}, @{Status=200;Body='{"userId":"9","isAdmin":true}'},
        @{Status=200;Body='{"userId":2147483648,"isAdmin":true}'}
    )) {
        $case = New-Case
        $case.Handler.Add($denial.Status, $denial.Body)
        $script:callbackEntered = $false
        Assert-Rejected { Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock { param($session) $script:callbackEntered=$true; Invoke-QaSessionRequest -Session $session -Path '/api/admin/vip-sources' } } 'Denied or malformed identity must reject.'
        Assert-That (-not $script:callbackEntered -and $case.Handler.Requests.Count -eq 1) 'Invalid identity must prevent every callback/API action and retry.'
        Assert-Cleaned $case
    }

    foreach ($invalid in @('expired','future','wrong-name','invalid-token','oversize','malformed')) {
        $case = if ($invalid -eq 'wrong-name') { New-Case -Username 'other' } elseif ($invalid -eq 'invalid-token') { New-Case -Token 'invalid' } else { New-Case }
        switch ($invalid) {
            expired { [IO.File]::SetLastWriteTimeUtc($case.Path, [DateTime]::UtcNow.AddMinutes(-16)) }
            future { [IO.File]::SetLastWriteTimeUtc($case.Path, [DateTime]::UtcNow.AddMinutes(1)) }
            oversize { [IO.File]::WriteAllText($case.Path, ('x' * 16385)) }
            malformed { [IO.File]::WriteAllText($case.Path, 'not-a-credential') }
        }
        Assert-Rejected { Invoke-QaSessionCheck -SessionPath $case.Path } 'Invalid local handoff must reject before HTTP.'
        Assert-That ($case.Handler.Requests.Count -eq 0) 'Invalid handoff must never make a network request.'
        Assert-Cleaned $case $false
    }

    $case = New-Case
    $case.Handler.Add(200, $identity)
    $case.Handler.Add(200, '{"enabled":false,"version":0}')
    $read = Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock {
        param($session)
        Assert-That ($session -is [guid]) 'Callback must receive only an opaque GUID.'
        $script:lastHandle=$session
        Assert-Rejected { $stream=[IO.File]::Open($case.Path, 'Open', 'Read', 'ReadWrite'); $stream.Dispose() } 'Active handoff must be exclusively owned.'
        Invoke-QaSessionRequest -Session $session -Path '/api/admin/vip-sources?selected=synthetic'
    }
    Assert-That ($read.Status -eq 200 -and $read.Data.enabled -eq $false -and $read.Data.version -eq 0) 'Read result must preserve explicit JSON false and zero.'
    Assert-That ($case.Handler.Requests.Count -eq 2 -and $null -eq $case.Handler.Requests[1].Csrf) 'Safe reads must not bootstrap/send CSRF.'
    Assert-Cleaned $case
    Assert-Rejected { Invoke-QaSessionRequest -Session $script:lastHandle -Path '/api/admin/vip-sources' } 'Retained opaque handle must be unusable.'
    Assert-That ($case.Handler.Requests.Count -eq 2) 'Closed handle must cause no network calls.'

    foreach ($verb in @('POST','PUT','PATCH','DELETE')) {
        $case = New-Case
        $case.Handler.Add(200, $identity)
        $case.Handler.Add(200, '{"requestToken":"synthetic-csrf-one"}')
        $case.Handler.Add(200, '{"accepted":true}')
        $case.Handler.Add(200, '{"requestToken":"synthetic-csrf-two"}')
        $case.Handler.Add(204, '')
        $responses = @(Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock {
            param($session)
            Invoke-QaSessionRequest -Session $session -Method $verb -Path '/api/admin/vip-sources/synthetic' -Body '{"enabled":false,"version":0}' -AllowWrite
            Invoke-QaSessionRequest -Session $session -Method $verb -Path '/api/admin/vip-sources/synthetic' -Body '{}' -AllowWrite
        })
        Assert-That ($case.Handler.Requests.Count -eq 5 -and $responses.Count -eq 2) 'Every authorized write requires a separate fresh CSRF GET and exactly one mutation.'
        Assert-That ($case.Handler.Requests[1].Uri -ceq "$qaOrigin/api/user/Csrf" -and $case.Handler.Requests[3].Uri -ceq "$qaOrigin/api/user/Csrf") 'CSRF bootstrap must use only the fixed QA endpoint.'
        Assert-That ($case.Handler.Requests[2].Csrf -ceq 'synthetic-csrf-one' -and $case.Handler.Requests[4].Csrf -ceq 'synthetic-csrf-two') 'Each write must use its own fresh CSRF token.'
        Assert-That ($case.Handler.Requests[2].Body -ceq '{"enabled":false,"version":0}' -and $responses[1].Status -eq 204 -and $null -eq $responses[1].Data) 'JSON request defaults and empty success response must be preserved.'
        Assert-That (-not ($responses | ConvertTo-Json -Depth 5).Contains('synthetic-csrf')) 'Results must not expose CSRF tokens.'
        Assert-Cleaned $case
    }

    $case = New-Case
    $case.Handler.Add(200, $identity); $case.Handler.Add(200, '{"requestToken":"synthetic-csrf"}'); $case.Handler.Add(200, '{"registered":true}')
    $registered = Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock {
        param($session)
        Invoke-QaSessionRequest -Session $session -Method POST -Path '/api/leagues/RegisterUserToLeague' -Body '{"leagueId":1}' -AllowWrite
    }
    Assert-That ($registered.Data.registered -eq $true -and $case.Handler.Requests.Count -eq 3) 'Legitimate league registration must remain available with explicit write opt-in and CSRF.'
    Assert-Cleaned $case

    $deniedRequests = @(
        @{Method='PUT';Path='/api/admin/vip-sources/synthetic';Body='{}'},
        @{Method='GET';Path='https://example.invalid/api/test'}, @{Method='GET';Path='//example.invalid/api/test'},
        @{Method='GET';Path='/api/../user/Session'}, @{Method='GET';Path='/api/%2e%2e/user/Session'},
        @{Method='GET';Path='/api/test#fragment'}, @{Method='GET';Path='/api/test\other'},
        @{Method='GET';Path='/api/user/Csrf'}, @{Method='GET';Path='/api/user/Session?extra=1'},
        @{Method='GET';Path='/api/admin/vip-sources';Body='{}'}, @{Method='TRACE';Path='/api/admin/vip-sources'},
        @{Method='PUT';Path='/api/admin/vip-sources/synthetic';Body='{';AllowWrite=$true},
        @{Method='PUT';Path='/api/admin/vip-sources/synthetic';Body=('x' * 1048577);AllowWrite=$true}
    )
    foreach ($path in @('/api/user/Login','/api/user/Logout','/api/user/Session','/api/user/Register','/api/auth/token','/api/account/password','/api/admin/logout')) {
        $deniedRequests += @{Method='POST';Path=$path;Body='{}';AllowWrite=$true}
    }
    foreach ($request in $deniedRequests) {
        $case = New-Case
        $case.Handler.Add(200, $identity)
        Assert-Rejected { Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock { param($session) Invoke-QaSessionRequest -Session $session @request } } 'Unsafe route/method/body must reject before action.'
        Assert-That ($case.Handler.Requests.Count -eq 1) 'Denied request must not fetch CSRF, mutate, redirect or retry.'
        Assert-Cleaned $case
    }

    foreach ($csrf in @(@{Status=403;Body=$privateDetail}, @{Status=200;Body='{}'}, @{Status=200;Body='{"requestToken":false}'},
        @{Status=200;Body='{"requestToken":""}'}, @{Status=200;Body='{"requestToken":"line\r\ninjection"}'})) {
        $case = New-Case
        $case.Handler.Add(200, $identity); $case.Handler.Add($csrf.Status, $csrf.Body)
        Assert-Rejected { Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock { param($session) Invoke-QaSessionRequest -Session $session -Method PUT -Path '/api/admin/vip-sources/synthetic' -Body '{}' -AllowWrite } } 'Failed CSRF must prevent mutation.'
        Assert-That ($case.Handler.Requests.Count -eq 2) 'Failed CSRF must never send a write or retry.'
        Assert-Cleaned $case
    }

    foreach ($status in @(302,401,403,409,503)) {
        $case = New-Case
        $case.Handler.Add(200, $identity); $case.Handler.Add(200, '{"requestToken":"synthetic-csrf"}')
        $case.Handler.Add($status, $privateDetail, 'https://example.invalid/steal')
        $result = Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock { param($session) Invoke-QaSessionRequest -Session $session -Method PUT -Path '/api/admin/vip-sources/synthetic' -Body '{}' -AllowWrite }
        Assert-That ($result.Status -eq $status -and $null -eq $result.Data -and @($result.PSObject.Properties).Count -eq 2) 'Rejected writes must expose only status with no response body or headers.'
        Assert-That ($case.Handler.Requests.Count -eq 3) 'Conflict, redirect and upstream errors must not be retried.'
        Assert-Cleaned $case
    }

    foreach ($failure in @('transport','malformed','oversize','callback')) {
        $case = New-Case
        $case.Handler.Add(200, $identity)
        if ($failure -eq 'transport') { $case.Handler.FailureAt=2 }
        elseif ($failure -eq 'malformed') { $case.Handler.Add(200, '{') }
        elseif ($failure -eq 'oversize') { $case.Handler.Add(200, ('x' * 1048577)) }
        Assert-Rejected { Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock {
            param($session)
            if ($failure -eq 'callback') { throw $privateDetail }
            Invoke-QaSessionRequest -Session $session -Path '/api/admin/vip-sources'
        } } 'Failed request/callback must clean its session and suppress private details.'
        Assert-That ($case.Handler.Requests.Count -eq $(if ($failure -eq 'callback') {1} else {2})) 'Failed callback/transport must not retry or revoke.'
        Assert-Cleaned $case
    }

    foreach ($phase in @('validation','csrf','read','write')) {
        $case = New-Case
        $case.Handler.Add(200, $identity)
        if ($phase -eq 'csrf') { $case.Handler.Add(403, $privateDetail) }
        if ($phase -eq 'read') { $case.Handler.FailureAt=2 }
        if ($phase -eq 'write') { $case.Handler.Add(200, '{"requestToken":"synthetic-csrf"}'); $case.Handler.FailureAt=3 }
        $message = Invoke-QaSessionCheck -SessionPath $case.Path -ScriptBlock {
            param($session)
            try {
                if ($phase -eq 'read') { Invoke-QaSessionRequest -Session $session -Path '/api/admin/vip-sources' | Out-Null }
                else { Invoke-QaSessionRequest -Session $session -Method PUT -Path '/api/admin/vip-sources/synthetic' -Body '{}' -AllowWrite:($phase -ne 'validation') | Out-Null }
            } catch { return $_.Exception.Message }
            throw 'Expected synthetic request failure.'
        }
        $expected = switch ($phase) {
            validation { 'rejected before sending' }
            csrf { 'write was not sent' }
            read { 'QA read failed' }
            write { 'outcome may be unknown' }
        }
        Assert-That ($message.Contains($expected) -and -not $message.Contains($privateDetail) -and -not $message.Contains($secret)) 'Safe error classification must distinguish unsent and ambiguous writes.'
        $expectedCalls = switch ($phase) { validation {1}; csrf {2}; read {2}; write {3} }
        Assert-That ($case.Handler.Requests.Count -eq $expectedCalls) 'Request failure classification must reflect actual send count without retries.'
        Assert-Cleaned $case
    }

    $case = New-Case
    $case.Handler.Add(200, $identity); $case.Handler.ThrowOnDispose=$true
    Assert-Rejected { Invoke-QaSessionCheck -SessionPath $case.Path } 'Resource disposal failure must be reported safely.'
    Assert-Cleaned $case

    $case = New-Case
    $case.Handler.Add(200, $identity)
    $verified = & $wrapperPath -Action Verify -SessionPath $case.Path
    Assert-That ($verified.UserId -eq 9 -and $verified.IsAdmin -eq $true -and $case.Handler.Requests.Count -eq 1) 'Verify wrapper must consume the handoff with one identity check.'
    Assert-Cleaned $case

    $case = New-Case
    $cleared = & $wrapperPath -Action Clear -SessionPath $case.Path
    Assert-That ($cleared.Cleared -eq $true -and -not (Test-Path -LiteralPath $case.Path) -and $case.Handler.Requests.Count -eq 0) 'Clear wrapper must delete only local handoff without contacting QA.'
    $cleared = & $wrapperPath -Action Clear -SessionPath $case.Path
    Assert-That ($cleared.Cleared -eq $false) 'Clearing an absent local handoff must be harmless.'
    foreach ($action in @('clear','cLeAr')) {
        $case = New-Case
        $cleared = & $wrapperPath -Action $action -SessionPath $case.Path
        Assert-That ($cleared.Cleared -eq $true -and -not (Test-Path -LiteralPath $case.Path) -and $case.Handler.Requests.Count -eq 0) 'Every accepted Clear casing must delete only the local handoff without contacting QA.'
    }
    Assert-Rejected { & $wrapperPath -Action Clear -SessionPath (Join-Path $repoRoot 'qa-admin-session.clixml') } 'Clear wrapper must reject paths outside its workspace.'
    Write-Host "PASS $script:caseNumber QA session scenarios / $script:checks assertions (synthetic transport, DPAPI import, identity, CSRF, privacy and cleanup)."
} finally {
    Remove-Module $module -ErrorAction SilentlyContinue
    $resolved = [IO.Path]::GetFullPath($testRoot)
    if ([IO.Path]::GetDirectoryName($resolved) -cne $workRoot -or -not [IO.Path]::GetFileName($resolved).StartsWith('test-module-') -or
        ((Get-Item -LiteralPath $resolved -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe synthetic cleanup target.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
