[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET 10 SDK is required to build Token Accountant.'
}

$solution = Join-Path $PSScriptRoot 'TokenAccountant.slnx'
# A single MSBuild node works in managed shells that restrict worker processes.
& dotnet build $solution --configuration $Configuration -m:1
exit $LASTEXITCODE
