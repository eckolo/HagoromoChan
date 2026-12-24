[CmdletBinding()]
param([ValidatePattern('\A[a-z0-9][a-z0-9-]{0,39}\z')][string]$Profile)
. (Join-Path $PSScriptRoot 'Runtime.ps1')

# Explicit one-time setup for the independent reader; never touch the normal
# relay token, launcher settings, tunnel profile, or subscription.
$root = Get-HagoromoRoot $Profile
$local = [IO.Path]::GetFullPath([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData))
if (-not $root.StartsWith($local.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase)) {
    throw 'For this trial, configure a local AppData profile, not a synchronized or repository directory.'
}
if (-not (Test-Path -LiteralPath $root -PathType Container)) {
    throw 'The designated SSP profile must already exist.'
}
$path = Join-Path $root 'cloud-reader-grant.json'
if (Test-Path -LiteralPath $path) {
    Write-Host 'Independent reader grant already exists; it was not overwritten.'
    return
}
$bytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
$key = ([BitConverter]::ToString($bytes)).Replace('-', '').ToLowerInvariant()
[Array]::Clear($bytes, 0, $bytes.Length)
# The scope is an opaque local binding for this explicitly chosen account/
# connection, not a claimed remote account ID. Do not reuse it for another account.
$grant = [ordered]@{ accountScope = ('reader-' + [Guid]::NewGuid().ToString('N')); token = $key }
$stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($false))
    try { $writer.Write(($grant | ConvertTo-Json -Compress)) } finally { $writer.Dispose() }
} finally { $stream.Dispose() }
$key = $null
$grant = $null
Write-Host 'Independent reader grant created in the selected local SSP profile. Restart SSP normally to enable the candidate endpoint.'
Write-Host 'Do not copy the grant or token into ChatGPT, Git, or a synchronized directory.'
