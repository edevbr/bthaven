#requires -Version 5.1
<#
.SYNOPSIS
Publishes the signed x64 Release sideload MSIX.
.DESCRIPTION
1. Raise Identity Version in src\BTHaven.App\Package.appxmanifest. Windows rejects a different build that
   reuses an installed version (0x80073CFB).
2. Get a signing certificate thumbprint with .\build\make-cert.ps1.
3. Run this script, then assemble the shareable folder with .\build\copy-to-desktop.ps1.
.EXAMPLE
.\build\package.ps1 -Thumbprint 0123456789ABCDEF0123456789ABCDEF01234567
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$Thumbprint,
    # Path to dotnet.exe when it is not on PATH.
    [string]$DotNet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
# Array elements reach dotnet verbatim; bare -p:Name=value tokens can be split by Windows PowerShell.
# -restore is required: ReadyToRun needs the compiler package restored for the Release configuration.
$arguments = @(
    'msbuild', 'src/BTHaven.App/BTHaven.App.csproj', '-restore', '-t:Publish',
    '-p:Platform=x64', '-p:Configuration=Release',
    '-p:GenerateAppxPackageOnBuild=true', '-p:UapAppxPackageBuildMode=SideloadOnly', '-p:AppxBundle=Never',
    '-p:AppxPackageSigningEnabled=true', "-p:PackageCertificateThumbprint=$Thumbprint"
)

# Run from the repository root so global.json selects the SDK.
Push-Location (Join-Path $PSScriptRoot '..')
try {
    & $DotNet @arguments
    if ($LASTEXITCODE -ne 0) { throw "MSIX publish failed with exit code $LASTEXITCODE." }
}
finally {
    Pop-Location
}
