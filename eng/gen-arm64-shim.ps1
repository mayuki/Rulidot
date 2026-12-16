# Assembles kernel/cpu/Arm64Shim.asm, the code at EL1 of the virtual machine that the guest's own code runs in on an
# arm64 host, into kernel/cpu/Arm64Shim.g.cs (armasm.ps1 says how, and what it takes).
#
#   pwsh eng/gen-arm64-shim.ps1

$cpu = Join-Path $PSScriptRoot '../kernel/cpu'
$header = "// SPDX-License-Identifier: GPL-2.0-or-later`n// Copyright (C) 2026 Mayuki Sawatari"
& (Join-Path $PSScriptRoot 'armasm.ps1') -Source (Join-Path $cpu 'Arm64Shim.asm') -Output (Join-Path $cpu 'Arm64Shim.g.cs') -Namespace Rulidot.GuestCpu -Class Arm64Shim -Header $header
