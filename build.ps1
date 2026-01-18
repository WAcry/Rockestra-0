[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

dotnet build -c $Configuration
dotnet test -c $Configuration --no-build
dotnet pack -c $Configuration --no-build
