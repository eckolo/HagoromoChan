# Compatibility: -SkipBuild is accepted, but ordinary start never builds.
param([switch]$SkipBuild, [switch]$ReactionDiagnostic, [ValidatePattern('\A[a-z0-9][a-z0-9-]{0,39}\z')][string]$Profile)
. (Join-Path $PSScriptRoot 'Runtime.ps1')
$oldDiagnostic = $env:HAGOROMO_REACTION_DIAGNOSTIC
try {
    $root = Get-HagoromoRoot $Profile
    if ($ReactionDiagnostic) {
        # A second launcher cannot modify the running desktop environment.
        $probe = Open-HagoromoLock (Join-Path $root 'launcher.lock')
        if ($null -eq $probe) { throw 'Stop the existing HagoromoChan normally before starting reaction diagnostics.' }
        $probe.Dispose()
        $env:HAGOROMO_REACTION_DIAGNOSTIC = '1'
        Write-Host ("Reaction diagnostic log: " + (Join-Path $root 'logs\reaction-context.log'))
    }
    else { Remove-Item Env:HAGOROMO_REACTION_DIAGNOSTIC -ErrorAction SilentlyContinue }
    Start-HagoromoInstalled $root $Profile -ReactionDiagnostic:$ReactionDiagnostic
} finally { $env:HAGOROMO_REACTION_DIAGNOSTIC = $oldDiagnostic }
