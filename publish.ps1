# Makes DriftWall.exe.
#   .\publish.ps1                  one big file that works on any PC (includes .NET)
#   .\publish.ps1 -Small           a small file that needs the .NET 10 Desktop Runtime installed
#   .\publish.ps1 -Runtime win-arm64   for ARM PCs
param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [switch]$Small
)

$ErrorActionPreference = "Stop"
$selfContained = if ($Small) { "false" } else { "true" }
dotnet publish "$PSScriptRoot\DriftWall.csproj" -c Release -r $Runtime --self-contained $selfContained -p:PublishSingleFile=true
Write-Host "Done. Your .exe is in: $PSScriptRoot\bin\Release\net10.0-windows\$Runtime\publish\"
