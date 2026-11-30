<#
Run on jdh-dc-00 in an elevated PowerShell as jd.da.
Creates a self-signed Server Authentication cert for this DC in LocalMachine\My. AD DS picks it up for
LDAPS (636/3269) automatically (restart NTDS if it does not within a minute). Idempotent: reuses a valid cert.
#>
$fqdn = [System.Net.Dns]::GetHostEntry($env:COMPUTERNAME).HostName
$cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object {
    $_.Subject -eq "CN=$fqdn" -and $_.NotAfter -gt (Get-Date).AddDays(30) -and
    $_.EnhancedKeyUsageList.ObjectId -contains '1.3.6.1.5.5.7.3.1' } | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Subject "CN=$fqdn" -DnsName $fqdn, $env:COMPUTERNAME `
        -KeyAlgorithm RSA -KeyLength 2048 -HashAlgorithm SHA256 -KeyExportPolicy Exportable `
        -Provider 'Microsoft RSA SChannel Cryptographic Provider' `
        -KeySpec KeyExchange -KeyUsage DigitalSignature, KeyEncipherment `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.1') `
        -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(5)
}
if (-not $cert) { throw 'Certificate creation failed; not continuing.' }
"Cert: $($cert.Thumbprint) $($cert.Subject) expires $($cert.NotAfter)"
# Trust it locally so the DC's own LDAPS client works, and export the public part for Authentik/other clients.
$cer = Join-Path $env:TEMP "$env:COMPUTERNAME-ldaps.cer"
Export-Certificate -Cert $cert -FilePath $cer | Out-Null
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
Start-Sleep 5
$c = [Net.Sockets.TcpClient]::new('localhost', 636)
$s = [Net.Security.SslStream]::new($c.GetStream(), $false, { $true })
try { $s.AuthenticateAsClient($fqdn); "LDAPS OK ($($s.SslProtocol))" }
catch { "LDAPS still failing: $($_.Exception.InnerException.Message) - try: Restart-Service NTDS -Force" }
"Public cert: $cer"
