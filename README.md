# SP2 Terrain Diffusion

A BepInEx mod for SimplePlanes 2 that adds infinite procedural worlds generated live by
[Terrain Diffusion](https://xandergos.github.io/terrain-diffusion/).

Work in progress. Done so far:
- WORLDS card in the main menu's fly dialog: create, edit, select and delete worlds (name, seed, mode, island-mod add-ons,
  world shape, tectonics & climate, civilization).
- FLY loads the last used world (multiplayer always loads Vanilla).

Not yet: terrain generation, streaming, water, weather, airports.

## Build
```
dotnet build plugin/SP2TerrainDiffusion/SP2TerrainDiffusion.csproj -c Release
```
Builds against the game in `C:\Geral\SP2_ALT` (change with `GameDir.props` or `-p:GameDir=...`) and copies the DLL to
its `BepInEx\scripts` folder (press F6 in game).
