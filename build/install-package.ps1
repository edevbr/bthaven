#requires -Version 5.1
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$packages = @(Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object { $_.Extension -in '.msix', '.appx' })
$certificates = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cer' -File)
if ($packages.Count -ne 1 -or $certificates.Count -ne 1) {
    throw 'Expected exactly one MSIX/AppX and one public CER beside this installer.'
}
if (Get-ChildItem -LiteralPath $PSScriptRoot -Recurse -File -Force | Where-Object { $_.Extension -in '.pfx', '.p12', '.key', '.pem' }) {
    throw 'Private-key material found. Do not distribute this folder; remove it only after owner approval.'
}
$package = $packages[0]
$certificatePath = $certificates[0].FullName
if ([Security.Cryptography.X509Certificates.X509Certificate2]::GetCertContentType($certificatePath) -ne [Security.Cryptography.X509Certificates.X509ContentType]::Cert) {
    throw 'The CER must contain only a public certificate, not a PFX or certificate bundle.'
}
$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($certificatePath)
try {
    $constraints = @($certificate.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.19' })
    $eku = @($certificate.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.37' })
    if ($certificate.HasPrivateKey -or $constraints.Count -ne 1 -or $constraints[0].CertificateAuthority -or
        $eku.Count -ne 1 -or $eku[0].EnhancedKeyUsages.Value -notcontains '1.3.6.1.5.5.7.3.3' -or
        $certificate.NotBefore -gt (Get-Date) -or $certificate.NotAfter -le (Get-Date)) {
        throw 'Expected a currently valid, non-CA code-signing public certificate.'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $package.FullName
    if (-not $signature.SignerCertificate -or $signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint -or
        $signature.Status -notin 'Valid', 'UnknownError', 'NotTrusted') {
        throw "Package signature is missing, rejected, or does not match the CER: $($signature.Status)."
    }
    if ($signature.Status -ne 'Valid') {
        Write-Warning "Package signature is UNVERIFIED ($($signature.Status)); its integrity cannot yet be certified. Trust requires your explicit approval, and installation requires a Valid signature afterward."
    }
    $storePath = "Cert:\LocalMachine\TrustedPeople\$($certificate.Thumbprint)"
    if (-not (Test-Path -LiteralPath $storePath)) {
        Write-Host 'Windows will request elevation for public-certificate trust only. Installation remains in this user session.'
        $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        # This folder is user-writable, so nothing in it runs elevated: the elevated process receives fixed code that
        # carries the certificate validated above. That code must not contain double quotes or comments.
        $trustCommand = @'
$ErrorActionPreference = 'Stop'
$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new([Convert]::FromBase64String('@CERTIFICATE@'))
Write-Host ('Subject: {0}' -f $certificate.Subject)
Write-Host ('Expires: {0}' -f $certificate.NotAfter)
Write-Host ('Thumbprint: {0}' -f $certificate.Thumbprint)
Write-Host 'This trusts this publisher for ALL users in LocalMachine\TrustedPeople, never Root.'
Write-Host 'Verify the thumbprint with the publisher through a separate trusted channel.'
$approval = Read-Host 'To approve the public certificate import, type its complete thumbprint (anything else cancels)'
if (($approval -replace '\s', '') -ne $certificate.Thumbprint) { throw 'Certificate import cancelled.' }
$store = [Security.Cryptography.X509Certificates.X509Store]::new('TrustedPeople', 'LocalMachine')
$store.Open('ReadWrite')
try { $store.Add($certificate) } finally { $store.Close() }
'@.Replace('@CERTIFICATE@', [Convert]::ToBase64String($certificate.RawData)) -replace "`r?`n", '; '
        $process = Start-Process -FilePath $powershell -Verb RunAs -Wait -PassThru -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', ('"{0}"' -f $trustCommand)
        )
        if ($process.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $storePath)) { throw 'Certificate trust was not approved or failed.' }
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $package.FullName
    if ($signature.Status -ne 'Valid' -or -not $signature.SignerCertificate -or
        $signature.SignerCertificate.Thumbprint -ne $certificate.Thumbprint) {
        throw "Package signature is not trusted and valid: $($signature.Status)."
    }
    $dependencies = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'Dependencies') -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Extension -in '.appx', '.msix' })
    foreach ($dependency in $dependencies) {
        $dependencySignature = Get-AuthenticodeSignature -LiteralPath $dependency.FullName
        if ($dependencySignature.Status -ne 'Valid') {
            throw "Dependency signature must be trusted and Valid: $($dependency.Name) ($($dependencySignature.Status))."
        }
    }
    Write-Host "Package: $($package.FullName)`nSHA256: $((Get-FileHash -LiteralPath $package.FullName -Algorithm SHA256).Hash)"
    Write-Host "Publisher: $($certificate.Subject)`nDependencies: $($dependencies.Name -join ', ')"
    if ((Read-Host 'Type INSTALL to install this package and the listed dependencies for the current user') -cne 'INSTALL') { throw 'Installation cancelled.' }
    $arguments = @{ Path = $package.FullName; ErrorAction = 'Stop' }
    if ($dependencies.Count) { $arguments.DependencyPath = [string[]]$dependencies.FullName }
    try { Add-AppxPackage @arguments }
    catch {
        if ($_.Exception.Message -match '0x80073CFB') {
            throw 'This version of BTHaven is already installed with different content (0x80073CFB). Ask the publisher for a build with a higher version, or uninstall BTHaven first (this deletes its local settings).'
        }
        throw
    }
    Write-Output 'INSTALL-DONE'
}
finally {
    $certificate.Dispose()
}
