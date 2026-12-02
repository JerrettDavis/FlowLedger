<#
.SYNOPSIS
  Applies or checks personal tax data that lives only in the git-ignored private/ folder. Nothing personal is stored in this script.

.DESCRIPTION
  Seed     PUTs private/tax-profile.json to /api/tax/profile, so the next run starts with your saved profile.
  Paystub  POSTs private/paystub.json (one stub's year-to-date and per-paycheck figures) to /api/tax/paystub-projection and prints the year-end
           projection. With -Apply it merges the suggested wages, deferrals and withholding into private/tax-profile.json and saves the profile.
  Validate POSTs the request in private/return-<year>.json to /api/tax/estimate and compares the result with the figures from your
           filed return ("expected"), so you can see how closely the estimator reproduces a real return.

  The API is reached directly, the same way the E2E suite does: X-Api-Key plus X-Tenant-Id, and an X-Tenant-Sig when the stack has a
  tenant signing key (docker-compose.e2e.yml does; the Aspire dev run does not).

.EXAMPLE
  ./scripts/tax-private.ps1 -Action Seed
  ./scripts/tax-private.ps1 -Action Validate -Year 2025
  ./scripts/tax-private.ps1 -Action Paystub -Apply
#>
param(
    [Parameter(Mandatory)][ValidateSet('Seed', 'Validate', 'Paystub')][string]$Action,
    [string]$ApiUrl = $(if ($env:FLOWLEDGER_API_URL) { $env:FLOWLEDGER_API_URL } else { 'http://localhost:5001' }),
    [string]$ApiKey = $env:FLOWLEDGER_API_KEY,
    [string]$TenantId = $(if ($env:FLOWLEDGER_TENANT_ID) { $env:FLOWLEDGER_TENANT_ID } else { '00000000-0000-0000-0000-000000000001' }),
    [string]$SigningKey = $env:FLOWLEDGER_TENANT_SIGNING_KEY,
    [string]$Dir = (Join-Path $PSScriptRoot '..' 'private'),
    [int]$Year = 2025,
    [decimal]$Tolerance = 5,
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
if (-not $ApiKey) { throw 'Set -ApiKey or FLOWLEDGER_API_KEY.' }

function Invoke-FlowLedger([string]$Method, [string]$Path, $Body) {
    $headers = @{ 'X-Api-Key' = $ApiKey; 'X-Tenant-Id' = $TenantId }
    if ($SigningKey) {
        # Same wire format as TenantAssertionSigner.SignV2: v2 \n tenant(N) \n ts \n nonce \n METHOD \n path
        $ts = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
        $nonce = -join ((1..16) | ForEach-Object { '{0:x2}' -f (Get-Random -Maximum 256) })
        $payload = "v2`n$($TenantId.Replace('-', '').ToLowerInvariant())`n$ts`n$nonce`n$($Method.ToUpperInvariant())`n$Path"
        $hmac = [System.Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($SigningKey))
        $mac = ($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes($payload)) | ForEach-Object { $_.ToString('x2') }) -join ''
        $headers['X-Tenant-Sig'] = "v2.$ts.$nonce.$mac"
    }
    $call = @{ Method = $Method; Uri = ($ApiUrl.TrimEnd('/') + $Path); Headers = $headers; ContentType = 'application/json' }
    if ($null -ne $Body) { $call.Body = $Body }
    Invoke-RestMethod @call
}

switch ($Action) {
    'Seed' {
        $file = Join-Path $Dir 'tax-profile.json'
        if (-not (Test-Path $file)) { throw "Missing $file (create it; the private/ folder is git-ignored)." }
        $saved = Invoke-FlowLedger 'PUT' '/api/tax/profile' (Get-Content $file -Raw)
        Write-Host "Saved tax profile: $($saved.filingStatus), $($saved.qualifyingChildren) child(ren), expected wages $($saved.expectedWages)."
    }
    'Paystub' {
        $file = Join-Path $Dir 'paystub.json'
        if (-not (Test-Path $file)) { throw "Missing $file (create it; the private/ folder is git-ignored)." }
        $p = Invoke-FlowLedger 'POST' '/api/tax/paystub-projection' (Get-Content $file -Raw)
        Write-Host "Paychecks left in $($p.year): $($p.paychecksRemaining)"
        '{0,-34} {1,12:N2}' -f 'Projected gross', $p.projectedGross
        '{0,-34} {1,12:N2}' -f 'Projected federal taxable (box 1)', $p.projectedFederalTaxableWages
        '{0,-34} {1,12:N2}' -f 'Projected federal withholding', $p.projectedFederalWithholding
        '{0,-34} {1,12:N2}' -f 'Projected state withholding', $p.projectedStateWithholding
        $p.notes | ForEach-Object { Write-Host "  - $_" }
        if ($Apply) {
            $profileFile = Join-Path $Dir 'tax-profile.json'
            $profile = Get-Content $profileFile -Raw | ConvertFrom-Json -AsHashtable
            $profile['expectedWages'] = $p.suggested.expectedWages
            $profile['expectedPreTaxRetirement'] = $p.suggested.expectedPreTaxRetirement
            $profile['expectedFederalWithholding'] = $p.suggested.expectedFederalWithholding
            $json = $profile | ConvertTo-Json
            Set-Content -Path $profileFile -Value $json -Encoding utf8
            $saved = Invoke-FlowLedger 'PUT' '/api/tax/profile' $json
            Write-Host "Saved tax profile with expected wages $($saved.expectedWages), deferrals $($saved.expectedPreTaxRetirement), withholding $($saved.expectedFederalWithholding)."
        }
    }
    'Validate' {
        $file = Join-Path $Dir "return-$Year.json"
        if (-not (Test-Path $file)) { throw "Missing $file." }
        $ref = Get-Content $file -Raw | ConvertFrom-Json
        $req = $ref.request | ConvertTo-Json | ConvertFrom-Json -AsHashtable
        $req['year'] = [int]$ref.year
        $body = $req | ConvertTo-Json -Compress
        $r = Invoke-FlowLedger 'POST' '/api/tax/estimate' $body
        $rows = @(
            @{ Name = 'AGI';               Got = $r.estimate.adjustedGrossIncome; Want = $ref.expected.agi },
            @{ Name = 'Taxable income';    Got = $r.estimate.taxableIncome;       Want = $ref.expected.taxableIncome },
            @{ Name = 'Federal liability'; Got = $r.estimate.federalLiability;    Want = $ref.expected.federalLiability }
        )
        $ok = $true
        foreach ($row in $rows) {
            $diff = [decimal]$row.Got - [decimal]$row.Want
            $pass = [Math]::Abs($diff) -le $Tolerance
            if (-not $pass) { $ok = $false }
            '{0,-18} estimate {1,12:N2}   return {2,12:N2}   diff {3,8:N2}  {4}' -f $row.Name, $row.Got, $row.Want, $diff, $(if ($pass) { 'ok' } else { 'OFF' })
        }
        if (-not $ok) { exit 1 }
    }
}
