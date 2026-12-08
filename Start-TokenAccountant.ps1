[CmdletBinding()]
param(
    [ValidateRange(1, 65535)]
    [int] $Port,

    [string] $DataDirectory
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'TokenAccountant.csproj'
$previousPort = $env:TOKEN_ACCOUNTANT_PORT
$previousDataDirectory = $env:TOKEN_ACCOUNTANT_DATA
$result = 1

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET 10 SDK is required. Install it before starting Token Accountant.'
}

try {
    if ($PSBoundParameters.ContainsKey('Port')) {
        $env:TOKEN_ACCOUNTANT_PORT = [string] $Port
    }
    if ($PSBoundParameters.ContainsKey('DataDirectory')) {
        $env:TOKEN_ACCOUNTANT_DATA = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DataDirectory)
    }
    Push-Location -LiteralPath $PSScriptRoot
    try {
        & dotnet run --project $project --no-launch-profile
        $result = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
}
finally {
    $env:TOKEN_ACCOUNTANT_PORT = $previousPort
    $env:TOKEN_ACCOUNTANT_DATA = $previousDataDirectory
}

exit $result
