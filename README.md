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
  by height and slope. "Vanilla + procedural" puts it around the vanilla islands.
- Island mods (East Island, Classic Islands) are switched on or off per world, in memory only.
- World layout: plate tectonics (plate size, activity) and climate (temperature, humidity, prevailing wind with orographic
  rain, climate from the land, optional latitude zones) drive the model's coarse map; % of water, horizontal scale and vertical exaggeration work. "Vanilla + procedural"
  keeps the vanilla islands in a lake of the chosen size, shaped by the relief and surrounded by generated land; add-on
  islands a world keeps get open sea around them. Previews: `server\tools\preview_layout.py` (examples in
  `server\tools\previews`).
- Climate from the land (`server\sp2td\climate.py`): the model's four climate channels (sea-level temperature, its
  seasonality, annual rain and its variability) follow the distance to the coast and the land the prevailing wind
  crossed, by the Earth's medians (WorldClim 2.1 10', `earth_calibration.py climate`): coasts facing the wind are wetter
  with mild seasons, interiors far downwind drier with strong seasons. Optional latitude zones (equator to 60 degrees
  over a chosen distance, then back) give the Earth's bands per 5 degrees and its winds (easterly in the tropics,
  westerly beyond 30 degrees).
- The plates are calibrated against the real Earth (`server\tools\earth_calibration.py`, with ETOPO 2022, PB2002 plate
  boundaries and CRUST1.0): elevation across collisions, subduction zones, island arcs, ridges, rifts and transforms, the
  ocean age-depth curve, how high continents and how deep oceans are, the land fraction (Water slider at Natural =
  ~27% land, like the Earth) and the spread of plate sizes. Plates come in two levels: large plates (the Plate size
  slider; ~5000 km, the default, matches the Earth) made of sub-plates (the Sub-plate size slider, 1250 km by default),
  with a few big plates, many small ones and microplates along their borders. Continents are not plates: they ride
  inside them, so most coasts are quiet margins. Land and sea alternate at the sub-plate scale, so small sub-plates
  (e.g. 200 km plates of 50 km sub-plates) give a miniature Earth: belts and ocean basins shrink with them (down to
  half the Earth's width), mountains included.
- How rugged the land is follows the tectonic setting too. The coarse model only sees an elevation, so a 500 m shield
  and 500 m foothills would look alike; its relief channel is scaled by what the Earth shows near the same kind of
  plate border (`[Generator] ReliefFromTectonics`, 0 = off). `[Generator] ElevationConditioningNoise` sets how much
  noise the coarse model sees on the tectonic elevation (lower = it follows the plates more closely). Both regenerate
  the terrain when changed.
- Geology (`server\sp2td\geology.py`): the rock at the surface, in the 13 rock classes of the Global Lithological Map
  (GLiM, Hartmann & Moosdorf 2012): loose sediments, sandstone, limestone, evaporites, ash, lavas, granites, metamorphic
  rock... Its mix follows the Earth's near the same kind of plate border, at the same height and with the same rain
  (`earth_calibration.py geology`). Map units are nested from ~500 km down to ~500 m, so a granite massif holds smaller
  bodies, as on a real geological map. Steep slopes show the bedrock under loose sediments. The rock changes the model's
  relief channel (soft sediments smoother, granite and lavas rougher), and on steep ground it carves its own relief into
  the 30 m terrain (world option Rock detail, 0 = off):
  - layered rock (sandstone, limestone, lava flows): ledges and cliffs on folded strata;
  - granite: jointed blocks and domes;
  - metamorphic rock: ribs along the grain;
  - soft ash: gullies.

- World map in flight (key M, `[Map] Key`): satellite-style view of the generated world, sharper as you zoom in (30 m per
  pixel at the closest level), a tectonic plates view (borders by kind, plate motion arrows), a model input view (the elevation channel the
  diffusion model is conditioned on, one colour per 7.68 km cell, with the value under the cursor) and a geology view
  (rock classes with a legend and the rock under the cursor). Drag to pan, wheel or
  double click to zoom. The server only generates what the view needs, at its lowest priority, into the world's normal
  cache, so the flight is not slowed down. Offline preview: `server\tools\preview_map.py`.

Also done: rivers and lakes in the game's water, biomes, trees and grass, finer ground (TerrainSR), performance presets (Low, Medium, High,
Ultra: `Presets.cs`, in the worlds dialog and the flight panel). airports and roads with bridges (`docs/CIVILIZATION.md`). Not yet: weather, buildings in cities and villages.

## Package for players
`powershell -File installer\pack.ps1` makes `dist\SP2TerrainDiffusion-Setup-<version>.exe` (the version is in `Plugin.cs`). It is `installer\app`, a .NET 10 (LTS)
Windows Forms program that carries its own .NET, with the DLL, the generator's code and tables, and the players' README and credits inside. It installs, updates,
repairs, adds or removes the two terrain add-ons (TerrainSR, autoencoder) and uninstalls. It downloads BepInEx (if missing), a private Python, the libraries of
`installer\requirements.lock.txt` (exact versions and sha256) and the model, all inside the game's folder. Without the window, for tests:
`--silent --game "<folder>" [--no-terrainsr] [--no-autoencoder] [--uninstall]`; the log is `%TEMP%\SP2TerrainDiffusion-install.log`.
After changing a library, make the lock file again. Never run the installer on the dev copy's `scripts` DLL: it leaves it alone.

## Generator server
For development, set up once with `server\setup.ps1` (venv, pinned Terrain Diffusion, ONNX export). The plugin starts
`server\.venv\Scripts\python.exe -I server\run_server.py` by itself (config `[Server] Folder`, port 47860) and reuses a server
that already answers there, so a plugin reload (F6) keeps the loaded model. It stops with the game. To run it by hand:
```
server\.venv\Scripts\python.exe -I server\run_server.py --port 47860
```
Its log: `BepInEx\TerrainDiffusion\server.log` when started by the game. Blocks: `BepInEx\TerrainDiffusion\worlds\<id>\blocks`
(dropped and made again when the world's settings change or the generator changes).

The server is its own process, so it never runs on the game's main thread; what it does to share the CPU with the game
(SimplePlanes 2 is mostly limited by its main thread) is set in `[Server]`:
- `CpuPriority` (`below_normal`, also `idle` or `normal`): Windows priority of the server process; map tile threads
  run at the lowest thread priority on top of that.
- `CpuThreads` (2, 1..16): threads the numeric libraries (NumPy/BLAS, OpenMP, ONNX Runtime) may use; ONNX Runtime
  threads do not spin while waiting. By hand, `run_server.py --cpu-threads 0` leaves the libraries' defaults (all cores).
- `MapCpuJobs` (1, 1..8): map tiles rendered on the CPU at the same time.

The server reads them when it starts: quit the game (or stop the server) after changing them.

Layout tests (no model needed): `server\.venv\Scripts\python.exe -m unittest discover -s server\tests`.

## Build
```
dotnet build plugin/SP2TerrainDiffusion/SP2TerrainDiffusion.csproj -c Release
```
Builds against the game in `C:\Geral\SP2_ALT` (change with `GameDir.props` or `-p:GameDir=...`) and copies the DLL to
its `BepInEx\scripts` folder (press F6 in game).
