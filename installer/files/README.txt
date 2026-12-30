SP2 TERRAIN DIFFUSION (beta)
============================
Endless worlds for SimplePlanes 2, made while you fly by a neural network (Terrain Diffusion): plate tectonics, climate and
biomes, rivers and lakes you can land on, trees, airports, roads, and a world map. Single player only.


WHAT YOU NEED
- Windows 10 (1903 or newer) or 11, 64-bit. Not Linux, Proton or the Steam Deck.
- A DirectX 12 graphics card. 8 GB of video memory recommended; with 4 to 6 GB lighter settings are picked by themselves.
  Below that the processor does the work, too slowly to be useful.
  Measured on an AMD RX 7600 (8 GB); testers also run it on NVIDIA cards. Intel cards should work: tell us!
- 16 GB of RAM.
- 9 GB free on the game's drive while installing (about 2.5 GB stay), and an internet connection for a 2.8 GB download.


INSTALL
1. Close the game and run SP2TerrainDiffusion-Setup. The program is not signed, so Windows may warn about it: More info > Run anyway.
2. Check the game's folder and the two add-ons, then press Install. The download is most of the time.
   If something fails or you cancel, run it again; it goes on where it stopped.

   "Already on this computer": before downloading, the installer looks for every file it needs (your Python 3.11 and its libraries, other
   copies of the game, the Hugging Face cache, Downloads, Documents and Desktop), checks what it finds and downloads only the rest.
   If it does not find yours, tick the box and show the folder.

Add-ons (each is switched on world by world, in the world's settings > Ground detail; both are optional)
- TerrainSR: a ground point every 7.5 m near you instead of 30 m, and better rivers. Costs graphics card time and frame rate.
- Autoencoder: makes new land faster, a little smoother up close.
  Both on in the same world can show faint straight lines on plains.

To update, run the newer installer: it finds the old version, downloads only what changed, and your worlds and settings stay.
To add or remove an add-on, or to repair, run the same installer again.
To remove the mod, press Uninstall in it. Your worlds stay in BepInEx\TerrainDiffusion\worlds until you delete them.


PLAY
1. Main menu > FLY > WORLDS > New world. The defaults are fine; press save, then Select.
2. The area around the start is made in the background: one to three minutes for a new world. "Enter now" also works
   at once, but then the ground appears little by little.
3. FLY. The key M opens the world map; click it with the right button to teleport. Near a runway the same menu puts you on it, or
   on the approach to it. The map's Civilization layer shows cities, villages, roads and airports.

For boats, seaplanes and good-looking rivers, turn on the game's "Rivers and waves" water setting.


PERFORMANCE
Low, Medium, High and Ultra are in FLY > WORLDS, and in flight in the menu > Terrain Diffusion. Every distance and density can
also be changed one by one there. None of this makes a world again.
- Low frame rate: try Low. The "Advanced" sections show what costs what; trees and their distance come first.
- Ground that arrives late: that is the generator, not the preset. Close other programs that use the graphics card; the
  panel says "SLOW: graphics memory full" when they are the cause. Flying lower and slower helps too.
- "TerrainSR (7.5 m ground)" in a world's settings gives much finer ground and rivers, and is much heavier. It is off in new worlds.
All other settings: BepInEx\config\com.luciano.sp2terraindiffusion.cfg


SOMETHING IS WRONG
- Install problems: send %TEMP%\SP2TerrainDiffusion-install.log
- In the game: send BepInEx\LogOutput.log, and BepInEx\TerrainDiffusion\server.log and server.stderr.txt. Take them before
  starting the game again (it starts new ones). They hold folder names of your computer; look at them first if you mind.
- Say what you were doing, your graphics card, and the world's seed and settings.
- The screen goes black for a moment and the ground stops coming: the graphics driver was reset. Update the driver, and take
  back any overclock or undervolt.

The generator is a separate program that runs only on your computer (127.0.0.1) and closes with the game. The mod sends nothing to
the internet; only the installer downloads.


KNOWN LIMITS
- Trees have no collisions. Cities and villages are only names on the map so far, and there is no weather yet.
- Some long roads run on high viaducts, a few airports have no road, and there can be a small step where a road meets an apron or another road.
- Multiplayer always uses the normal map.
- Lakes and rivers far away are drawn without water until you get closer.
- Other mods for terrain or water may not get along with it.

Credits and licences: THIRD_PARTY.txt
