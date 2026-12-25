$node = Get-Command node -CommandType Application -ErrorAction Stop | Select-Object -First 1
& $node.Source (Join-Path $PSScriptRoot 'verify-m6.mjs') @args
exit $LASTEXITCODE
