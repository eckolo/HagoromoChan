[CmdletBinding(DefaultParameterSetName='Timed')]
param(
    [Parameter(Mandatory=$true)][ValidateNotNullOrEmpty()][string]$Motion,
    [Parameter(ParameterSetName='Timed')][ValidateRange(1,10000)][int]$BeforeMs,
    [Parameter(ParameterSetName='Timed')][ValidateRange(1,10000)][int]$AfterMs,
    [Parameter(ParameterSetName='NoPadding')][switch]$NoPadding
)

$ErrorActionPreference = 'Stop'
if (-not ($Motion -cmatch '\A[a-z][a-z0-9-]*\z')) {
    throw 'Use an English motion key from docs/features/motion-preview.md.'
}
$project = Join-Path (Split-Path $PSScriptRoot -Parent) 'src/HagoromoChan.Desktop/HagoromoChan.Desktop.csproj'
$dotnet = (Get-Command dotnet -CommandType Application).Source
$stage = Join-Path ([IO.Path]::GetTempPath()) ('HagoromoChan-preview-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($stage)
try {
    Push-Location (Split-Path $PSScriptRoot -Parent)
    try {
        & $dotnet publish $project --configuration Release --self-contained false --nologo --output $stage
        if ($LASTEXITCODE -ne 0) { throw "Preview build failed (exit $LASTEXITCODE)." }
    } finally {
        Pop-Location
    }
    $command = @('--preview-motion', $Motion)
    if ($NoPadding) { $command += '--custom-padding' }
    if ($PSBoundParameters.ContainsKey('BeforeMs')) { $command += @('--before-ms', "$BeforeMs") }
    if ($PSBoundParameters.ContainsKey('AfterMs')) { $command += @('--after-ms', "$AfterMs") }
    $process = Start-Process -FilePath (Join-Path $stage 'HagoromoChan.Desktop.exe') -ArgumentList $command -Wait -PassThru
    if ($process.ExitCode -eq 2) { throw "Unknown motion or invalid arguments: $Motion. See docs/features/motion-preview.md." }
    if ($process.ExitCode -ne 0) { throw "Preview failed (exit $($process.ExitCode))." }
} finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
