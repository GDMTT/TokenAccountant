[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'tests/TokenAccountant.Tests.csproj'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET 10 SDK is required to run the tests.'
}

& dotnet run --project $project --no-launch-profile
exit $LASTEXITCODE
