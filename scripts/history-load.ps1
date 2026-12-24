$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'history-load/Moav.HistoryLoad.csproj'
dotnet run --project $project -c Release -- @args
exit $LASTEXITCODE
