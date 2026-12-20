# Fast repository verification (PowerShell). Same steps as scripts/verify.sh.
# Usage: ./scripts/verify.ps1 [-SkipNpm] [-SkipDotnet]
param([switch]$SkipNpm, [switch]$SkipDotnet)
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..')
function Invoke-Step([string]$Name, [scriptblock]$Command) {
  Write-Host "`n== $Name"
  & $Command
  if ($LASTEXITCODE -ne 0) { throw "Step '$Name' failed with exit code $LASTEXITCODE" }
}
if (-not $SkipDotnet) {
  Invoke-Step 'restore' { dotnet restore Moav.slnx }
  Invoke-Step 'build'   { dotnet build Moav.slnx -c Release --no-restore }
  Invoke-Step 'format'  { dotnet format Moav.slnx --verify-no-changes --no-restore }
  Invoke-Step 'test'    { dotnet test --solution Moav.slnx -c Release --no-build }
}
if (-not $SkipNpm) {
  Invoke-Step 'npm ci'  { npm ci --no-audit --no-fund }
  Invoke-Step 'lint'    { npm run lint }
  Invoke-Step 'format'  { npm run format:check }
  Invoke-Step 'build'   { npm run build }
  Invoke-Step 'test'    { npm test }
}
Write-Host "`n== verify passed"
