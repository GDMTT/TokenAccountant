[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug',

    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'tests/TokenAccountant.Tests.csproj'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET 10 SDK is required to run the tests.'
}

$arguments = @('run', '--project', $project, '--no-launch-profile', '--configuration', $Configuration)
if ($NoBuild) {
    $arguments += '--no-build'
}

& dotnet @arguments
exit $LASTEXITCODE
