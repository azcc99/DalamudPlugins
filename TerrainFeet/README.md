# Terrain Feet
Foot IK extracted from FFXIV Lightwarden (https://github.com/hbyunjoe/FFXIV-Lightwarden), GNU AGPL v3 or later (see LICENSE).

## Build
Needs the .NET 10 SDK and Dalamud (run the game once through XIVLauncher). PowerShell:

    dotnet build -c Release "-p:DalamudLibPath=$env:APPDATA\XIVLauncher\addon\Hooks\dev\"

## Install
Dalamud Settings > Experimental > Dev Plugin Locations: add the full path to
`bin\Release\net10.0-windows\TerrainFeet.dll`, then enable it in the plugin installer. `/footik` opens settings.
Turn off Lightwarden's Foot IK while using this; two solvers would fight.

## Limits
- Real step detection reads static zone models; moving or unusual geometry falls back to collision.
- Off while mounted, flying, swimming and in cutscenes. GPose is optional and off by default.
