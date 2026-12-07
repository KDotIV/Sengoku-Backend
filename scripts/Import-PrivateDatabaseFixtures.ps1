param([string] $ZipPath, [switch] $FromEnvironment,
    [string] $DatabaseRoot = (Join-Path $PSScriptRoot '../database'))
$ErrorActionPreference='Stop'
$repo=(Resolve-Path "$PSScriptRoot/..").Path
Import-Module (Join-Path $PSScriptRoot 'LocalDatabaseArtifact.psm1') -Force
$databaseDirectory = Assert-LocalArtifactPath $DatabaseRoot
function Resolve-FixtureTarget([string] $RelativePath) {
    if (!$RelativePath.StartsWith('database/', [StringComparison]::Ordinal) -or
        [IO.Path]::GetExtension($RelativePath) -cne '.sql') { throw 'Unexpected private fixture path.' }
    Resolve-LocalArtifactFile $databaseDirectory $RelativePath.Substring('database/'.Length)
}
if ($FromEnvironment) {
    if (!$env:PRIVATE_DATABASE_FIXTURES_B64) { throw 'Configure PRIVATE_DATABASE_FIXTURES_B64 for trusted integration runs.' }
    $compressed=[IO.MemoryStream]::new([Convert]::FromBase64String($env:PRIVATE_DATABASE_FIXTURES_B64))
    $decompressor=[IO.Compression.BrotliStream]::new($compressed,[IO.Compression.CompressionMode]::Decompress)
    $reader=[IO.StreamReader]::new($decompressor)
    try { $contents=$reader.ReadToEnd() | ConvertFrom-Json -AsHashtable } finally { $reader.Dispose(); $decompressor.Dispose(); $compressed.Dispose() }
    foreach ($entry in $contents.GetEnumerator()) { $null = Resolve-FixtureTarget $entry.Key }
    foreach ($entry in $contents.GetEnumerator()) {
        $target=Resolve-FixtureTarget $entry.Key
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        [IO.File]::WriteAllText($target,$entry.Value)
    }
    Write-Host 'Private database fixtures imported locally.'
    return
} else { $stream=[IO.File]::OpenRead((Resolve-Path -LiteralPath $ZipPath)) }
$zip=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Read)
try {
    foreach($entry in $zip.Entries) { $null = Resolve-FixtureTarget $entry.FullName }
    foreach($entry in $zip.Entries) {
        $target=Resolve-FixtureTarget $entry.FullName
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$target,$true)
    }
} finally { $zip.Dispose(); $stream.Dispose() }
Write-Host 'Private database fixtures imported locally.'
