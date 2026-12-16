# Assembles guest.asm into Guest.g.cs (../armasm.ps1 says how, and what it takes).
#
#   pwsh eng/whp-arm64/gen-guest.ps1

& (Join-Path $PSScriptRoot '../armasm.ps1') -Source (Join-Path $PSScriptRoot 'guest.asm') -Output (Join-Path $PSScriptRoot 'Guest.g.cs') -Namespace WhpArm64 -Class Guest
