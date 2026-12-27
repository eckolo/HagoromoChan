[CmdletBinding()]
param(
    [ValidatePattern('\A[a-z0-9][a-z0-9-]{0,39}\z')][string]$Profile,
    [ValidateSet('independent','shared')][string]$ConnectionMode = 'shared',
    [switch]$ChangeMode
)
. (Join-Path $PSScriptRoot 'Runtime.ps1')
$ConnectionMode = $ConnectionMode.ToLowerInvariant()

# Explicit opt-in for cloud reading. The shared mode uses the established
# connection but does not touch its relay token, tunnel or subscription.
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
$existing = Test-Path -LiteralPath $path
$scope = 'reader-' + [Guid]::NewGuid().ToString('N')
if ($existing) {
    $old = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($null -eq $old -or $null -eq $old.PSObject.Properties['accountScope'] -or
        $null -eq $old.PSObject.Properties['token']) {
        throw 'Existing reader grant is invalid; it was not overwritten.'
    }
    $oldMode = if ($null -eq $old.PSObject.Properties['connectionMode']) { 'independent' } else { $old.connectionMode }
    if ($oldMode -cnotin @('independent','shared') -or
        $old.accountScope -isnot [string] -or [string]::IsNullOrWhiteSpace($old.accountScope) -or
        $old.accountScope.Length -gt 512 -or $old.accountScope -ne $old.accountScope.Trim() -or
        $old.token -isnot [string] -or $old.token -notmatch '\A[0-9a-fA-F]{64}\z') {
        throw 'Existing reader grant is invalid; it was not overwritten.'
    }
    if ($oldMode -eq $ConnectionMode) {
        Write-Host 'Reader grant with the requested mode already exists; it was not overwritten.'
        return
    }
    if (-not $ChangeMode) {
        throw 'An existing reader grant uses another mode. To explicitly change it for the same account, specify -ChangeMode.'
    }
    # Preserve only the same local account binding. A new key invalidates
    # the previous independent connection; the host also checks mode changes.
    $scope = $old.accountScope
    $old = $null
}
$bytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
$key = ([BitConverter]::ToString($bytes)).Replace('-', '').ToLowerInvariant()
[Array]::Clear($bytes, 0, $bytes.Length)
# The scope is an opaque local binding for this explicitly chosen account/
# connection, not a claimed remote account ID. Do not reuse it for another account.
$grant = [ordered]@{ accountScope = $scope; token = $key }
if ($ConnectionMode -eq 'shared') { $grant['connectionMode'] = 'shared' }
$target = if ($existing) { Join-Path $root ('cloud-reader-grant-' + [Guid]::NewGuid().ToString('N') + '.tmp') } else { $path }
try {
    $stream = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($false))
        try { $writer.Write(($grant | ConvertTo-Json -Compress)) } finally { $writer.Dispose() }
    } finally { $stream.Dispose() }
    # Windows PowerShell converts a plain $null string argument to an empty
    # path. Pass a genuine CLR null for the optional backup filename.
    if ($existing) {
        [IO.File]::Replace($target, $path, [System.Management.Automation.Language.NullString]::Value)
    }
} finally {
    if ($existing -and (Test-Path -LiteralPath $target)) { Remove-Item -LiteralPath $target }
}
$key = $null
$grant = $null
Write-Host ('Reader grant configured for ' + $ConnectionMode + ' mode in the selected local SSP profile. Restart SSP normally.')
Write-Host 'Do not copy the grant or token into ChatGPT, Git, or a synchronized directory.'
