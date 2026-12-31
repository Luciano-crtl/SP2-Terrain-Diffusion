#!/bin/bash
# Runs the game's self-test (plugin/SP2TerrainDiffusion/Diagnostics/AutoTest.cs) in the dev copy and puts every setting back. It opens the game on the screen.
#   tools/autotest.sh [world id] [-td-airports: only the airports; -td-villages: only the villages, with -td-cost what their frame time goes to; -td-farms: only the fields; -td-roads: only the roads; -td-road=WAY/STRETCH: this one; -td-coarse: with coarser ground too]     pictures: BepInEx/TerrainDiffusion/autotest/<time>, numbers: [AUTO] and [SHOW] lines of BepInEx/LogOutput.log
G=/c/Geral/SP2_ALT; B=$G/BepInEx; C=$B/config/com.bepis.bepinex.scriptengine.cfg; W=$B/TerrainDiffusion/state.json; M=$B/config/com.luciano.sp2terraindiffusion.cfg
if tasklist | grep -qi 'SimplePlanes 2.exe'; then echo "the game is already open"; exit 1; fi
K=$(mktemp -d); cp "$C" "$K/engine" && cp "$W" "$K/state" && cp "$M" "$K/mod" || exit 1
trap 'cp "$K/engine" "$C"; cp "$K/state" "$W"; cp "$K/mod" "$M"' EXIT
sed -i 's/^LoadOnStart = false/LoadOnStart = true/' "$C"
printf '{\n  "currentWorld": "%s"\n}' "${1:-c2-test}" > "$W"
cd "$G" && timeout 1000 "./SimplePlanes 2.exe" -td-autotest "${@:2}" > /dev/null 2>&1
# LogOutput.log can lose its last lines when the game closes; the game's own log has them
grep -a '\[AUTO\] end' "/c/Users/$USERNAME/AppData/LocalLow/Jundroo/SimplePlanes 2/Player.log" || echo "the self-test did not finish"
