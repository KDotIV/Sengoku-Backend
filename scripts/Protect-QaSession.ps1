#Requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Destination)
$ErrorActionPreference = 'Stop'
$buffer = [char[]]::new(65)
$secure = $null
$stream = $null
$created = $false

function Assert-SessionDirectory([string] $Directory) {
    $directoryInfo = [IO.DirectoryInfo]::new($Directory)
    while ($directoryInfo) {
        if (!$directoryInfo.Exists -or ($directoryInfo.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Session directories must exist and cannot contain reparse points.'
        }
        $directoryInfo = $directoryInfo.Parent
    }
}

try {
    if (!$IsWindows) { throw 'Windows DPAPI is required.' }
    if (![IO.Path]::IsPathFullyQualified($Destination)) { throw 'An absolute session destination is required.' }
    $destinationPath = [IO.Path]::GetFullPath($Destination)
    $allowedRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../.local-e2e/qa-session')) + [IO.Path]::DirectorySeparatorChar
    if (!$destinationPath.StartsWith($allowedRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($destinationPath) -cne 'qa-admin-session.clixml') {
        throw 'Unexpected private session destination.'
    }
    $parent = [IO.Path]::GetDirectoryName($destinationPath)
    Assert-SessionDirectory $parent
    $length = 0
    while ($length -lt $buffer.Length) {
        $read = [Console]::In.Read($buffer, $length, $buffer.Length - $length)
        if ($read -eq 0) { break }
        $length += $read
    }
    if ($length -ne 64) { throw 'Invalid session input.' }
    $token = [string]::new($buffer, 0, $length)
    if ($token -cnotmatch '\A[A-Fa-f0-9]{64}\z') { throw 'Invalid session input.' }
    $secure = ConvertTo-SecureString -String $token -AsPlainText -Force
    $token = $null
    $credential = [pscredential]::new('qa-admin-session', $secure)
    $serialized = [Management.Automation.PSSerializer]::Serialize($credential)
    $acl = [Security.AccessControl.FileSecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl.SetOwner($identity)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity, 'FullControl', 'Allow'))
    Assert-SessionDirectory $parent
    # CreateNew prevents overwrite; this overload applies the private ACL at creation.
    # Only current-user DPAPI ciphertext reaches disk. The token arrives solely on stdin.
    $stream = [IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($destinationPath),
        [IO.FileMode]::CreateNew, [Security.AccessControl.FileSystemRights]::FullControl,
        [IO.FileShare]::None, 4096, [IO.FileOptions]::None, $acl)
    $created = $true
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($serialized)
    $stream.Write($bytes, 0, $bytes.Length)
    $stream.Flush($true)
    $stream.Dispose()
    $stream = $null
    [Console]::Out.Write('stored')
} catch {
    if ($stream) { $stream.Dispose(); $stream = $null }
    if ($created) {
        try {
            Assert-SessionDirectory $parent
            if (Test-Path -LiteralPath $destinationPath -PathType Leaf) {
                $attributes = [IO.File]::GetAttributes($destinationPath)
                if (!($attributes -band [IO.FileAttributes]::ReparsePoint)) { Remove-Item -LiteralPath $destinationPath -Force }
            }
        } catch { }
    }
    [Console]::Error.Write('Session protection failed; private details suppressed.')
    exit 1
} finally {
    [Array]::Clear($buffer)
    if ($stream) { $stream.Dispose() }
    if ($secure) { $secure.Dispose() }
    $token = $null; $credential = $null; $serialized = $null; $bytes = $null
}
