<#
Run ON jdh-dc-00 in an elevated PowerShell as jd.da.
Installs/starts OpenSSH Server, defaults the shell to PowerShell, authorizes one public key for administrators, opens port 22 to the
LAN only and disables password auth. Idempotent.
  .\dc-enable-ssh.ps1 -PublicKey (Get-Content id_ed25519.pub)
#>
param(
    [Parameter(Mandatory)][string]$PublicKey,
    [string]$LanCidr = '10.0.0.0/24'
)
$ErrorActionPreference = 'Stop'
$cap = Get-WindowsCapability -Online -Name 'OpenSSH.Server*' | Select-Object -First 1
if ($cap.State -ne 'Installed') { Add-WindowsCapability -Online -Name $cap.Name | Out-Null }
Set-Service sshd -StartupType Automatic
Start-Service sshd

$ps = (Get-Command pwsh.exe -ErrorAction SilentlyContinue).Source
if (-not $ps) { $ps = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" }
New-ItemProperty -Path 'HKLM:\SOFTWARE\OpenSSH' -Name DefaultShell -Value $ps -PropertyType String -Force | Out-Null

# Domain admins are local administrators on a DC, so sshd reads this file instead of the per-user authorized_keys.
$f = "$env:ProgramData\ssh\administrators_authorized_keys"
if (-not (Test-Path $f) -or -not (Select-String -Path $f -SimpleMatch $PublicKey -Quiet)) { Add-Content $f $PublicKey -Encoding ascii }
icacls $f /inheritance:r /grant 'SYSTEM:(F)' /grant 'BUILTIN\Administrators:(F)' | Out-Null

Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -DisplayName 'OpenSSH Server (LAN)' -Enabled True -Direction Inbound `
    -Protocol TCP -LocalPort 22 -Action Allow -RemoteAddress $LanCidr -Profile Any | Out-Null

$cfg = "$env:ProgramData\ssh\sshd_config"
(Get-Content $cfg) -replace '^#?PasswordAuthentication .*', 'PasswordAuthentication no' | Set-Content $cfg -Encoding ascii
Restart-Service sshd
Get-Service sshd | Format-Table Status, StartType -AutoSize
