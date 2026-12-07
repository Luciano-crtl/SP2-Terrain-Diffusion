# SP2 Terrain Diffusion

A BepInEx mod for SimplePlanes 2 that adds infinite procedural worlds generated live by
[Terrain Diffusion](https://xandergos.github.io/terrain-diffusion/).

Work in progress. Done so far:
- WORLDS card in the main menu's fly dialog: create, edit, select and delete worlds (name, seed, mode, island-mod add-ons,
  world shape, tectonics & climate, civilization).
- FLY loads the last used world (multiplayer always loads Vanilla).
- "Procedural only" worlds load their own map with start locations, drawn with SP2's own terrain material; the game's
  slope wind works over it.
- A local generator server (`server/`, Terrain Diffusion on ONNX Runtime DirectML) makes the world in 15.4 km blocks
  cached on disk. Selecting a procedural world in the menu pre-generates the area around the start (progress bar);
  "Enter now" works at any time. The flight starts on flat land picked by the server.
- The ground streams around the aircraft up to 80 km: 30 m detail with collision nearby, coarser rings farther out, painted
  by height and slope. "Vanilla + procedural" puts it around the vanilla islands, with open sea between.
- Island mods (East Island, Classic Islands) are switched on or off per world, in memory only.
- The vanilla islands' positions are recorded for the "Vanilla + procedural" lake.

Not yet: tectonics, rivers and lakes, weather, airports.

## Generator server
Set up once with `server\setup.ps1` (venv, pinned Terrain Diffusion, ONNX export). The plugin starts
`server\.venv\Scripts\python.exe -I server\run_server.py` by itself (config `[Server] Folder`, port 47860) and reuses a server
that already answers there, so a plugin reload (F6) keeps the loaded model. It stops with the game. To run it by hand:
```
server\.venv\Scripts\python.exe -I server\run_server.py --port 47860
```
Its log: `BepInEx\TerrainDiffusion\server.log` when started by the game. Blocks: `BepInEx\TerrainDiffusion\worlds\<id>\blocks`.

## Build
```
dotnet build plugin/SP2TerrainDiffusion/SP2TerrainDiffusion.csproj -c Release
```
Builds against the game in `C:\Geral\SP2_ALT` (change with `GameDir.props` or `-p:GameDir=...`) and copies the DLL to
its `BepInEx\scripts` folder (press F6 in game).
