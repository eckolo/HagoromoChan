# Compatibility: -SkipBuild is accepted, but ordinary start never builds.
param([switch]$SkipBuild, [switch]$ReactionDiagnostic, [ValidatePattern('\A[a-z0-9][a-z0-9-]{0,39}\z')][string]$Profile)
. (Join-Path $PSScriptRoot 'Runtime.ps1')
$oldDiagnostic = $env:HAGOROMO_REACTION_DIAGNOSTIC
try {
    if ($ReactionDiagnostic) { $env:HAGOROMO_REACTION_DIAGNOSTIC = '1' }
    else { Remove-Item Env:HAGOROMO_REACTION_DIAGNOSTIC -ErrorAction SilentlyContinue }
    Start-HagoromoInstalled (Get-HagoromoRoot $Profile) $Profile
} finally { $env:HAGOROMO_REACTION_DIAGNOSTIC = $oldDiagnostic }
