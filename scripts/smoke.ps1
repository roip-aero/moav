$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
try {
  npm run build --workspace '@moav/client'
  if ($LASTEXITCODE -ne 0) { throw 'Client build failed' }
  dotnet run -c Release --file scripts/smoke.cs
  if ($LASTEXITCODE -ne 0) { throw 'Smoke test failed' }
} finally {
  Pop-Location
}
