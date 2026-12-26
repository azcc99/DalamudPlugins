# Usage: .\release.ps1 0.2.2   (builds, zips and updates repo.json; then commit and push)
param([Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$lib = "$env:APPDATA\XIVLauncher\addon\Hooks\dev\"
dotnet build .\TerrainFeet -c Release "-p:DalamudLibPath=$lib" "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
$out = '.\TerrainFeet\bin\Release\net10.0-windows'
$manifest = Get-Content "$out\TerrainFeet.json" -Raw | ConvertFrom-Json
$manifest.AssemblyVersion = "$Version.0"
$manifest | ConvertTo-Json | Set-Content "$out\TerrainFeet.json"
$manifest | ConvertTo-Json | Set-Content .\TerrainFeet\TerrainFeet.json
Compress-Archive -Force -Path "$out\TerrainFeet.dll", "$out\TerrainFeet.json", "$out\TerrainFeet.deps.json" -DestinationPath .\plugins\TerrainFeet\latest.zip
$parsed = Get-Content .\repo.json -Raw | ConvertFrom-Json
$repo = @($parsed)   # separate lines so Windows PowerShell 5.1 does not nest the array
foreach ($p in $repo | Where-Object InternalName -eq 'TerrainFeet') {
    $p.AssemblyVersion = "$Version.0"
    $p.LastUpdate = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
}
ConvertTo-Json -InputObject $repo | Set-Content .\repo.json
