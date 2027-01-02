# Shared Windows development/deployment helpers. Dot-source from entry scripts.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-HagoromoSettings([string]$Path) {
    $raw = [IO.File]::ReadAllText($Path)
    if (-not $raw.TrimStart().StartsWith('{')) { throw "Expected a JSON object in $Path." }
    $config = ConvertFrom-Json -InputObject $raw
    if ($null -eq $config) { throw "Expected a JSON object in $Path." }
    $result = $null
    foreach ($property in $config.PSObject.Properties) {
        if ($property.Name -ieq 'DataDirectory') {
            if ($null -ne $result -or $property.Value -isnot [string] -or
                    [string]::IsNullOrWhiteSpace($property.Value) -or
                    $property.Value -match '[\x00-\x1f\x7f-\x9f]') {
                throw "Invalid setting in $Path."
            }
            $result = $property.Value
        } elseif ($property.Name -iin @('AttachmentsEnabled','CloudConversationsEnabled','AssistantContextEnabled','AssistantContextAutomaticEnabled') -and $property.Value -isnot [bool]) {
            throw "Invalid setting in $Path."
        }
        # Other keys may belong to a newer version. They do not select a data directory.
    }
    return $result
}
function Get-HagoromoRoot([string]$Profile = '') {
    $defaultRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'HagoromoChan'
    $dir = Join-Path $defaultRoot 'settings'
    $base = Join-Path $dir 'appsettings.json'
    if ($Profile -and $Profile -cnotmatch '\A[a-z0-9][a-z0-9-]{0,39}\z') { throw 'Invalid profile name.' }
    $configured = $null
    $hasBase = Test-Path -LiteralPath $base -PathType Leaf
    if ($hasBase) { $configured = Read-HagoromoSettings $base }
    if ($Profile) {
        $overlay = Read-HagoromoSettings (Join-Path $dir ("appsettings.$Profile.json"))
        if ($null -ne $overlay) { $configured = $overlay }
    } elseif (-not $hasBase -and -not [string]::IsNullOrWhiteSpace($env:HAGOROMO_DATA_DIR)) {
        return [IO.Path]::GetFullPath($env:HAGOROMO_DATA_DIR)
    }
    if ($null -eq $configured) { return [IO.Path]::GetFullPath($defaultRoot) }
    if ([IO.Path]::IsPathRooted($configured)) {
        if ([IO.Path]::DirectorySeparatorChar -eq [char]92 -and
                $configured -notmatch '^(?:[a-z]:[\\/]|[\\/]{2})') {
            throw 'DataDirectory must be absolute or relative to the settings directory.'
        }
        return [IO.Path]::GetFullPath($configured)
    }
    return [IO.Path]::GetFullPath([IO.Path]::Combine($dir, $configured))
}

function Invoke-HagoromoLauncherProcess([string]$Launcher, [string]$Root, [string]$Profile,
        [string]$Command, [switch]$Wait) {
    $arguments = @()
    if ($Command) { $arguments += $Command }
    if ($Profile) { $arguments += @('--profile', $Profile) }
    $old = $env:HAGOROMO_EXPECTED_DATA_ROOT
    try {
        $env:HAGOROMO_EXPECTED_DATA_ROOT = $Root
        $options = @{ FilePath = $Launcher; WorkingDirectory = (Split-Path $Launcher -Parent) }
        if ($arguments.Count -gt 0) { $options.ArgumentList = $arguments }
        if ($Wait) { $options.Wait = $true; $options.PassThru = $true }
        Start-Process @options
    } finally { $env:HAGOROMO_EXPECTED_DATA_ROOT = $old }
}

function Open-HagoromoLock([string]$Path) {
    try {
        return [IO.File]::Open($Path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch [IO.IOException] {
        if (($_.Exception.HResult -band 0xFFFF) -in 32,33) { return $null }
        throw
    }
}

function Get-HagoromoLauncher([string]$Root) {
    return (Join-Path $Root 'app\HagoromoChan.exe')
}

function Invoke-HagoromoControl([string]$Root, [string]$Argument, [string]$Profile = '') {
    $launcher = Get-HagoromoLauncher $Root
    if (-not (Test-Path -LiteralPath $launcher -PathType Leaf)) {
        throw 'Managed runtime is missing. Run Update.ps1.'
    }
    $process = Invoke-HagoromoLauncherProcess $launcher $Root $Profile $Argument -Wait
    if ($process.ExitCode -ne 0) {
        throw "Manager rejected or could not receive $Argument (exit $($process.ExitCode)). No unrelated process was stopped."
    }
}

function Wait-HagoromoStopped([string]$Root, [int]$TimeoutSeconds = 70) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $lock = Open-HagoromoLock (Join-Path $Root 'launcher.lock')
        if ($null -ne $lock) { return $lock }
        Start-Sleep -Milliseconds 250
    } while ($timer.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    throw 'Managed application did not stop within the limit. Check logs\launcher.log. Deployment aborted.'
}

function Assert-HagoromoChildrenStopped([string]$Root) {
    foreach ($name in 'desktop.lock','relay.lock') {
        $probe = Open-HagoromoLock (Join-Path $Root $name)
        if ($null -eq $probe) { throw "An old/independent process still holds $name. Stop it normally first." }
        $probe.Dispose()
    }
    $names = @('tunnel-client','tunnel-client-runtime','tunnel-client-runtime-cloudflared')
    $config = Join-Path $Root 'launcher.json'
    if (Test-Path -LiteralPath $config) {
        $settings = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json
        $names += [IO.Path]::GetFileNameWithoutExtension([string]$settings.Executable)
    }
    if (@(Get-Process -Name $names -ErrorAction SilentlyContinue).Count -gt 0) {
        throw 'A tunnel client is still running. Stop the old/manual tunnel normally before proceeding; no process was killed.'
    }
}

function Start-HagoromoInstalled([string]$Root, [string]$Profile = '') {
    $launcher = Get-HagoromoLauncher $Root
    if (-not (Test-Path -LiteralPath $launcher -PathType Leaf)) {
        throw 'Managed runtime is missing. Run Update.ps1 first.'
    }
    Invoke-HagoromoLauncherProcess $launcher $Root $Profile
}

function Get-HagoromoSharedFingerprint([string]$RepoRoot) {
    $files = @()
    foreach ($project in 'HagoromoChan.Contracts','HagoromoChan.Relay','HagoromoChan.Launcher') {
        $files += @(Get-ChildItem -LiteralPath (Join-Path $RepoRoot ('src\' + $project)) -File -Recurse |
            Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' })
    }
    foreach ($name in 'global.json','Directory.Build.props','Directory.Build.targets','Directory.Packages.props','NuGet.Config','HagoromoChan.sln') {
        $file = Join-Path $RepoRoot $name
        if (Test-Path -LiteralPath $file -PathType Leaf) { $files += Get-Item -LiteralPath $file }
    }
    $lines = @($files | Sort-Object FullName | ForEach-Object {
        $_.FullName.Substring($RepoRoot.Length + 1).Replace('\','/') + ':' +
            (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    })
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($lines -join [Environment]::NewLine)))).Replace('-','')
    } finally { $sha.Dispose() }
}

function Assert-HagoromoStage([string]$Root, [string]$Stage) {
    $full = [IO.Path]::GetFullPath($Stage)
    $parent = [IO.Path]::GetFullPath((Split-Path $full -Parent))
    if (-not [string]::Equals($parent, [IO.Path]::GetFullPath($Root), [StringComparison]::OrdinalIgnoreCase) -or
        (Split-Path $full -Leaf) -notmatch '^app-stage-[0-9a-f]{32}$') {
        throw 'Only an app-stage directory created under the HagoromoChan data directory is accepted.'
    }
    if (-not (Test-Path -LiteralPath $full -PathType Container)) { throw 'Stage directory does not exist.' }
    if ((Get-Item -LiteralPath $full).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'A stage directory cannot be a junction or symlink.'
    }
    foreach ($relative in 'HagoromoChan.exe','Desktop\HagoromoChan.Desktop.exe','Relay\HagoromoChan.Relay.exe','build-info.json') {
        if (-not (Test-Path -LiteralPath (Join-Path $full $relative) -PathType Leaf)) {
            throw "Incomplete stage: $relative"
        }
    }
    return $full
}
