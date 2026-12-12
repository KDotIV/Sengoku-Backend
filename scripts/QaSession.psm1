#requires -Version 7.4
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:QaOrigin = [uri]'https://sengoku-alexandria-qa.azurewebsites.net'
$script:QaWorkRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../.local-e2e/qa-session'))
$script:QaSessions = [Collections.Concurrent.ConcurrentDictionary[guid,object]]::new()

function Resolve-QaSessionPath {
    param([AllowNull()][string] $SessionPath)
    if (-not $IsWindows) { throw 'QA session handoffs require Windows user encryption.' }
    try {
        $path = if ([string]::IsNullOrWhiteSpace($SessionPath)) {
            Join-Path $script:QaWorkRoot 'qa-admin-session.clixml'
        } else { [IO.Path]::GetFullPath($SessionPath) }
        if (-not $path.StartsWith($script:QaWorkRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
            [IO.Path]::GetFileName($path) -cne 'qa-admin-session.clixml') {
            throw 'Unapproved handoff path.'
        }
        # Include ancestors above the work root: a junction there can also escape it.
        $cursor = $path
        while ($cursor) {
            if (Test-Path -LiteralPath $cursor) {
                if ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw 'Reparse points are not allowed.'
                }
            }
            $cursor = [IO.Path]::GetDirectoryName($cursor)
        }
        if ((Test-Path -LiteralPath $path) -and -not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw 'A handoff must be a file.'
        }
        return $path
    } catch { throw 'The session path must be a regular qa-admin-session.clixml file beneath .local-e2e/qa-session, without reparse points.' }
}

function Open-QaSessionHandoff {
    param([string] $Path)
    # Exclusive ownership prevents concurrent consumers/replacement. DeleteOnClose
    # removes this exact file in finally, without a path-based deletion race.
    return [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read,
        [IO.FileShare]::None, 4096, [IO.FileOptions]::DeleteOnClose)
}

function Remove-QaSessionHandoff {
    param([AllowNull()][string] $SessionPath)
    $path = Resolve-QaSessionPath $SessionPath
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $false }
    $file = $null
    try { $file = Open-QaSessionHandoff $path }
    catch { throw 'The local session handoff could not be cleared; it may be in use.' }
    finally { if ($file) { $file.Dispose() } }
    return $true
}

function New-QaHttpHandler {
    param([Net.CookieContainer] $Cookies)
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $true
    $handler.CookieContainer = $Cookies
    # Keep the platform's TLS certificate validation; no certificate callback.
    return $handler
}

function Resolve-QaRequestUri {
    param([string] $Path, [switch] $InternalCsrf)
    try {
        if ([string]::IsNullOrWhiteSpace($Path) -or $Path.Length -gt 4096 -or
            -not $Path.StartsWith('/api/', [StringComparison]::Ordinal) -or
            $Path -match '[\\\x00-\x20#]') { throw 'Invalid relative route.' }
        $route = $Path.Split('?')[0]
        if ($route.Contains('%') -or $route.Contains('//') -or $route -match '(^|/)\.{1,2}(/|$)') {
            throw 'Encoded or normalized paths are not permitted.'
        }
        $uri = [uri]::new($script:QaOrigin, $Path)
        if ($uri.Scheme -cne 'https' -or $uri.Host -cne $script:QaOrigin.Host -or $uri.Port -ne 443 -or
            $uri.UserInfo -or $uri.Fragment -or $uri.AbsolutePath -cne $route) { throw 'Route escaped the QA API.' }
        $isSessionRead = $route -ceq '/api/user/Session' -and -not $uri.Query
        $isCsrfBootstrap = $InternalCsrf -and $route -ceq '/api/user/Csrf' -and -not $uri.Query
        if (-not $isSessionRead -and -not $isCsrfBootstrap -and
            ($route -match '(?i)^/api/(user|auth|accounts?)(/|$)' -or
             $route -match '(?i)(^|/)(login|logout|[^/]*password[^/]*)(/|$)')) {
            throw 'Account/session mutation routes are not permitted.'
        }
        return $uri
    } catch { throw 'Use a relative /api/ route on the fixed QA origin; encoded paths, traversal and account/authentication operations are not allowed.' }
}

function Send-QaHttpRequest {
    param($State, [string] $Method, [uri] $Uri, [AllowNull()][string] $Body, [AllowNull()][string] $Csrf)
    $request = $null
    $response = $null
    $raw = $null
    try {
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $Uri)
        # Provider can otherwise format a successful string result as text/plain.
        $request.Headers.Accept.ParseAdd('application/json')
        if ($Csrf) { [void]$request.Headers.TryAddWithoutValidation('X-CSRF-TOKEN', $Csrf) }
        if ($Method -cne 'GET' -and -not [string]::IsNullOrEmpty($Body)) {
            $request.Content = [Net.Http.StringContent]::new($Body, [Text.Encoding]::UTF8, 'application/json')
        }
        # Exactly one send; ResponseContentRead applies the timeout and size bound
        # to the full response. Redirects and retries are never followed here.
        $response = $State.Client.SendAsync($request).GetAwaiter().GetResult()
        $status = [int]$response.StatusCode
        $data = $null
        if ($status -ge 200 -and $status -lt 300 -and $status -ne 204) {
            $raw = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            if ([string]::IsNullOrWhiteSpace($raw)) { throw 'Successful JSON response was empty.' }
            $data = ConvertFrom-Json -InputObject $raw -AsHashtable -NoEnumerate -ErrorAction Stop
        }
        # Error bodies and response headers can contain arbitrary upstream data.
        return [pscustomobject]@{ Status=$status; Data=$data }
    } catch { throw 'The bounded QA request failed or returned invalid JSON. No automatic retry was sent; a write outcome may require reconciliation.' }
    finally {
        $raw=$null
        if ($response) { $response.Dispose() }
        if ($request) { $request.Dispose() }
    }
}

function Invoke-QaSessionRequest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][guid] $Session,
        [string] $Method = 'GET',
        [Parameter(Mandatory)][string] $Path,
        [AllowNull()][string] $Body,
        [switch] $AllowWrite
    )
    $state = $null
    $csrf = $null
    $phase = 'validation'
    $unsafeRequest = $false
    try {
        if (-not $script:QaSessions.TryGetValue($Session, [ref]$state)) { throw 'The opaque session handle is not active.' }
        $verb = $Method.ToUpperInvariant()
        if ($verb -cnotin @('GET','POST','PUT','PATCH','DELETE')) { throw 'Unsupported HTTP method.' }
        $uri = Resolve-QaRequestUri $Path
        if ($uri.AbsolutePath -ceq '/api/user/Session' -and $verb -cne 'GET') { throw 'Session identity is read-only.' }
        if ($verb -ceq 'GET' -and -not [string]::IsNullOrEmpty($Body)) { throw 'GET does not accept a body.' }
        if ($verb -cne 'GET') {
            $unsafeRequest = $true
            if (-not $AllowWrite) { throw 'Each unsafe request requires -AllowWrite.' }
            if (-not [string]::IsNullOrEmpty($Body)) {
                if ([Text.Encoding]::UTF8.GetByteCount($Body) -gt 1048576) { throw 'Request body exceeded its bound.' }
                $null = ConvertFrom-Json -InputObject $Body -AsHashtable -NoEnumerate -ErrorAction Stop
            }
            $phase = 'csrf'
            $token = Send-QaHttpRequest $state 'GET' (Resolve-QaRequestUri '/api/user/Csrf' -InternalCsrf) $null $null
            if ($token.Status -ne 200 -or $token.Data -isnot [Collections.IDictionary] -or
                -not $token.Data.Contains('requestToken') -or $token.Data.requestToken -isnot [string] -or
                [string]::IsNullOrWhiteSpace($token.Data.requestToken) -or $token.Data.requestToken.Length -gt 8192 -or
                $token.Data.requestToken -match '[\r\n]') { throw 'Fresh CSRF bootstrap failed.' }
            $csrf = $token.Data.requestToken
            $token = $null
        }
        $phase = 'request'
        return Send-QaHttpRequest $state $verb $uri $Body $csrf
    } catch {
        switch ($phase) {
            'validation' { throw 'QA request rejected before sending. Check the active handle, route, method, JSON and per-write -AllowWrite opt-in.' }
            'csrf' { throw 'Fresh QA CSRF bootstrap failed. The requested write was not sent.' }
            default {
                if ($unsafeRequest) { throw 'The QA write request failed and its outcome may be unknown. Read the current state before another write; no automatic retry was sent.' }
                throw 'The bounded QA read failed or returned invalid JSON. No automatic retry was sent.'
            }
        }
    }
    finally { $csrf=$null; $state=$null }
}

function Invoke-QaSessionCheck {
    [CmdletBinding()]
    param(
        [AllowNull()][string] $SessionPath,
        [scriptblock] $ScriptBlock
    )
    $path = Resolve-QaSessionPath $SessionPath
    $file = $null
    $reader = $null
    $credential = $null
    $serialized = $null
    $token = $null
    $cookie = $null
    $cookies = $null
    $handler = $null
    $client = $null
    $handle = [guid]::Empty
    $phase = 'handoff'
    try {
        $file = Open-QaSessionHandoff $path
        $age = [DateTimeOffset]::UtcNow - [DateTimeOffset]::new([IO.File]::GetLastWriteTimeUtc($path))
        if ($age.TotalSeconds -lt -30 -or $age.TotalMinutes -gt 15 -or $file.Length -lt 1 -or $file.Length -gt 16384) {
            throw 'The encrypted session handoff is stale, future-dated or outside its size bound.'
        }
        $reader = [IO.StreamReader]::new($file, [Text.Encoding]::UTF8, $true, 1024, $true)
        $serialized = $reader.ReadToEnd()
        $reader.Dispose(); $reader=$null
        $credential = [Management.Automation.PSSerializer]::Deserialize($serialized)
        $serialized=$null
        if ($credential -isnot [pscredential] -or $credential.UserName -cne 'qa-admin-session') { throw 'Unexpected encrypted handoff type.' }
        $token = $credential.GetNetworkCredential().Password
        if ($token -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'Invalid session token.' }
        $cookies = [Net.CookieContainer]::new()
        $cookie = [Net.Cookie]::new('__Host-sengoku-session',$token,'/',$script:QaOrigin.Host)
        $cookie.Secure=$true; $cookie.HttpOnly=$true
        $cookies.Add($script:QaOrigin,$cookie)
        $token=$null; $cookie=$null
        $handler = New-QaHttpHandler $cookies
        $client = [Net.Http.HttpClient]::new($handler)
        $client.BaseAddress = $script:QaOrigin
        $client.Timeout = [TimeSpan]::FromSeconds(25)
        $client.MaxResponseContentBufferSize = 1048576
        $state = [pscustomobject]@{ Client=$client }
        $phase = 'identity'
        $identity = Send-QaHttpRequest $state 'GET' (Resolve-QaRequestUri '/api/user/Session') $null $null
        if ($identity.Status -ne 200 -or $identity.Data -isnot [Collections.IDictionary] -or
            -not $identity.Data.Contains('userId') -or -not $identity.Data.Contains('isAdmin') -or
            ($identity.Data.userId -isnot [int] -and $identity.Data.userId -isnot [long]) -or
            $identity.Data.userId -lt 1 -or $identity.Data.userId -gt [int]::MaxValue -or
            $identity.Data.isAdmin -isnot [bool] -or $identity.Data.isAdmin -ne $true) {
            throw 'The session is not a server-authorized QA administrator.'
        }
        $safeIdentity = [pscustomobject]@{ UserId=[int]$identity.Data.userId; IsAdmin=$true }
        $identity=$null
        $handle = [guid]::NewGuid()
        if (-not $script:QaSessions.TryAdd($handle,$state)) { throw 'Could not allocate a session handle.' }
        $phase = 'check'
        if ($null -ne $ScriptBlock) { & $ScriptBlock $handle }
        else { $safeIdentity }
    } catch {
        switch ($phase) {
            'handoff' { throw 'The protected QA session handoff could not be opened or validated. Create a fresh handoff; no API check ran.' }
            'identity' { throw 'The QA session could not be verified as a server-authorized Admin. The supplied check did not run.' }
            default { throw 'The supplied QA check failed. No request was automatically retried; reconcile any attempted write before proceeding.' }
        }
    }
    finally {
        $removed=$null
        if ($handle -ne [guid]::Empty) { $null=$script:QaSessions.TryRemove($handle,[ref]$removed) }
        $removed=$null
        $serialized=$null; $token=$null; $cookie=$null
        # Closing the exclusively owned file deletes the handoff, including failures.
        # No login, logout, session revocation or password operation is performed.
        $cleanupFailed=$false
        $resources=@($reader,$client,$(if (-not $client) { $handler }),
            $(if ($credential -is [pscredential]) { $credential.Password }),$file)
        foreach ($resource in $resources) {
            if ($null -ne $resource) {
                try { $resource.Dispose() } catch { $cleanupFailed=$true }
            }
        }
        $client=$null; $handler=$null; $cookies=$null; $credential=$null; $resources=$null
        if ($cleanupFailed) { throw 'QA session resource cleanup failed; confirm the local encrypted handoff was removed. The shared session was not revoked.' }
    }
}

Export-ModuleMember -Function Invoke-QaSessionCheck,Invoke-QaSessionRequest
