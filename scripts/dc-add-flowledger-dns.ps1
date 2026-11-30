<#
Run ON jdh-dc-00 in an elevated PowerShell as jd.da (the DnsServer cmdlets exist only on the DC / with RSAT).
Adds flowledger.jerrettdavis.com as a CNAME to jdh-docker-00. Idempotent.
#>
$ErrorActionPreference = 'Stop'
$zone  = 'jerrettdavis.com'
$name  = 'flowledger'
$alias = 'jdh-docker-00.jerrettdavis.com.'

Import-Module DnsServer
$existing = Get-DnsServerResourceRecord -ZoneName $zone -Name $name -ErrorAction SilentlyContinue
if ($existing) {
    "Already present:"; $existing | Format-Table HostName, RecordType, @{n='Data';e={$_.RecordData.HostNameAlias}} -AutoSize
} else {
    Add-DnsServerResourceRecordCName -ZoneName $zone -Name $name -HostNameAlias $alias
    "Added $name.$zone -> $alias"
}
Start-Sleep 2
Resolve-DnsName "$name.$zone" -Server localhost | Format-Table Name, Type, NameHost, IPAddress -AutoSize
