#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string[]]$Files,
    [switch]$Required
)
$ErrorActionPreference = 'Stop'
if (!$env:LUMA_SIGN_PFX_BASE64) {
    if ($Required -or $env:LUMA_SIGN_PASSWORD) { throw 'Missing release signing certificate.' }
    Write-Warning 'Signing is not configured. Artifacts will be unsigned.'
    return
}
$bytes = [Convert]::FromBase64String($env:LUMA_SIGN_PFX_BASE64)
try {
    $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
        $bytes, $env:LUMA_SIGN_PASSWORD, [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
    if (!$cert.HasPrivateKey -or $cert.NotAfter -lt [DateTime]::Now -or $cert.NotBefore -gt [DateTime]::Now) {
        throw 'No valid signing key.'
    }
    foreach ($file in $Files) {
        $target = (Resolve-Path -LiteralPath $file).Path
        $signed = Set-AuthenticodeSignature -LiteralPath $target -Certificate $cert -HashAlgorithm SHA256 -TimestampServer 'http://timestamp.digicert.com'
        $check = Get-AuthenticodeSignature -LiteralPath $target
        if ($signed.Status -ne 'Valid' -or $check.Status -ne 'Valid' -or !$check.TimeStamperCertificate -or $check.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
            throw "Signature or timestamp verification failed for $target ($($signed.StatusMessage))"
        }
    }
} finally {
    if ($cert) { $cert.Dispose() }
    [Array]::Clear($bytes,0,$bytes.Length)
}
