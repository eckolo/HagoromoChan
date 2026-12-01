# Compatibility: -SkipBuild is accepted, but ordinary start never builds.
param([switch]$SkipBuild, [ValidatePattern('\A[a-z0-9][a-z0-9-]{0,39}\z')][string]$Profile)
. (Join-Path $PSScriptRoot 'Runtime.ps1')
Start-HagoromoInstalled (Get-HagoromoRoot $Profile) $Profile
