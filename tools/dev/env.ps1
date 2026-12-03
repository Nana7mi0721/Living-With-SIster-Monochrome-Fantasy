# Dot-source helper for local tools and Cargo on PATH.
$T = Split-Path -Parent $PSScriptRoot
$Root = Split-Path -Parent $T
$env:Path = "$T\bin;$T\cmake\bin;$T\ffmpeg\bin;$env:USERPROFILE\.cargo\bin;$env:Path"
Write-Host "[env] LWSMF_ROOT=$Root"
