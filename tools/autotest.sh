#!/bin/bash
# Runs the game's self-test (plugin/SP2TerrainDiffusion/Diagnostics/AutoTest.cs) in the dev copy and puts every setting back. It opens the game on the screen.
#   tools/autotest.sh [world id] [-td-airports: only the airports; -td-pieces: only the pieces of villages and industry; vanilla -td-places: pictures of the game's own places; -td-villages: only the villages, with -td-cost what their frame time goes to, -td-at=NAME,NAME only these; -td-farms: only the fields; -td-roads: only the roads; -td-road=WAY/STRETCH: this one; -td-coarse: with coarser ground too]     pictures: BepInEx/TerrainDiffusion/autotest/<time>, numbers: [AUTO] and [SHOW] lines of BepInEx/LogOutput.log
# Several runs in one game, which saves its start and the flight's loading (the plugin is loaded again before each):
#   tools/autotest.sh open [world id] [words as above]    the first run; returns when the game closes, so start it in the background
#   tools/autotest.sh next [words as above]               another run in the same flight; returns when it is over
#   tools/autotest.sh wait                                until the run that goes on is over
#   tools/autotest.sh close                               closes the game; "open" then puts the settings back
G=/c/Geral/SP2_ALT; B=$G/BepInEx; C=$B/config/com.bepis.bepinex.scriptengine.cfg; W=$B/TerrainDiffusion/state.json; M=$B/config/com.luciano.sp2terraindiffusion.cfg
N=$B/TerrainDiffusion/autotest/next.txt; L=$B/LogOutput.log
running() { tasklist | grep -qi 'SimplePlanes 2.exe'; }
ends() { grep -a -c '\[AUTO\] end' "$L"; }
over() { while [ "$(ends)" -le "$1" ]; do running || { echo "the game has closed"; exit 1; }; sleep 1; done; grep -a '\[AUTO\] end' "$L" | tail -1; }
case "$1" in
  next) running || { echo "no game is open"; exit 1; }; K=$(ends); echo "${@:2}" > "$N"; over "$K"; exit;;
  wait) T=$(grep -a -c '\[AUTO\] self-test' "$L"); [ "$(ends)" -ge "$T" ] || over $((T - 1)); exit;;
  close) running && echo quit > "$N"; exit;;
  open) STAY=-td-stay; LIMIT=14000; shift;;
  *) LIMIT=1000;;
esac
# The words may come as one argument: they are split below.
if running; then echo "the game is already open"; exit 1; fi
rm -f "$N"
K=$(mktemp -d); cp "$C" "$K/engine" && cp "$W" "$K/state" && cp "$M" "$K/mod" || exit 1
trap 'cp "$K/engine" "$C"; cp "$K/state" "$W"; cp "$K/mod" "$M"' EXIT
sed -i 's/^LoadOnStart = false/LoadOnStart = true/' "$C"
printf '{\n  "currentWorld": "%s"\n}' "${1:-c2-test}" > "$W"
cd "$G" && timeout $LIMIT "./SimplePlanes 2.exe" -td-autotest $STAY ${@:2} > /dev/null 2>&1
# LogOutput.log can lose its last lines when the game closes; the game's own log has them
grep -a '\[AUTO\] end' "/c/Users/$USERNAME/AppData/LocalLow/Jundroo/SimplePlanes 2/Player.log" || echo "the self-test did not finish"
