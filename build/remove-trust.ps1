#requires -Version 5.1
#requires -RunAsAdministrator
<#
.SYNOPSIS
Removes publisher certificates from LocalMachine\TrustedPeople and LocalMachine\Root by thumbprint.
.DESCRIPTION
Use it to revoke the trust of an old or leaked signing certificate. Run from an elevated PowerShell.
Each removal asks for confirmation; -WhatIf only lists what would be removed.
.EXAMPLE
.\build\remove-trust.ps1 -Thumbprint 0123456789ABCDEF0123456789ABCDEF01234567
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param([Parameter(Mandatory)][string[]]$Thumbprint)

$ErrorActionPreference = 'Stop'
$targets = @(foreach ($value in $Thumbprint) {
    $normalized = $value -replace '\s', ''
    if ($normalized -notmatch '^[0-9A-Fa-f]{40}$') { throw "Not a certificate thumbprint: $value" }
    $normalized.ToUpperInvariant()
})

foreach ($target in $targets) {
    foreach ($store in 'TrustedPeople', 'Root') {
        $path = "Cert:\LocalMachine\$store\$target"
        if (-not (Test-Path -LiteralPath $path)) {
            Write-Output "Not present: $path"
            continue
        }
        $subject = (Get-Item -LiteralPath $path).Subject
        if ($PSCmdlet.ShouldProcess("$path ($subject)", 'Remove certificate trust')) {
            Remove-Item -LiteralPath $path -Confirm:$false
            Write-Output "Removed: $path"
        }
    }
}
