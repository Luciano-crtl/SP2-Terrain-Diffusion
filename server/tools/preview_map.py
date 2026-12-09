"""PNG previews of the in-game map (key M): renders map tiles the way the server answers /map/tile, without the game.

    server\\.venv\\Scripts\\python.exe -I server\\tools\\preview_map.py --world <worlds\\id folder> --level 9 --out <folder>
    server\\.venv\\Scripts\\python.exe -I server\\tools\\preview_map.py --world <...> --level 2 --model --wait 120 --out <folder>

The world runs in a temporary folder (never the world's own cache). Without --model only the tectonic outline and what
needs no network is drawn; with --model the GPU worker runs and the tiles are rendered again until they are final or
--wait seconds pass.
"""
from __future__ import annotations

import argparse
import shutil
import sys
import tempfile
import threading
import time
import types
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from preview_layout import settings_from_args  # noqa: E402
from sp2td import maptiles  # noqa: E402
from sp2td import server as S  # noqa: E402


def mosaic(srv, w, layer, level, cx_km, cz_km, n):
    """n x n tiles centred on (cx, cz) km. Returns (RGB image, worst quality, all final, ms per tile)."""
    px_km = 2 ** level * w.spacing / 1000.0
    span = maptiles.TILE * px_km
    tx0 = int(np.floor(cx_km / span)) - n // 2
    ty0 = int(np.floor(-cz_km / span)) - n // 2
    img = np.zeros((n * maptiles.TILE, n * maptiles.TILE, 3), dtype=np.uint8)
    worst, final, ms = 3, True, []
    for a in range(n):
        for b in range(n):
            t = time.perf_counter()
            out = maptiles.render(srv, w, layer, level, tx0 + b, ty0 + a)
            ms.append((time.perf_counter() - t) * 1000)
            tile = np.frombuffer(out["rgb"], np.uint8).reshape(maptiles.TILE, maptiles.TILE, 3)[::-1]
            img[a * maptiles.TILE:(a + 1) * maptiles.TILE, b * maptiles.TILE:(b + 1) * maptiles.TILE] = tile
            if out["quality"] in maptiles.QUALITY:  # the "input" layer is exact at every level
                worst = min(worst, maptiles.QUALITY.index(out["quality"]))
            final &= out["final"]
    return img, maptiles.QUALITY[worst], final, ms


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--world", help="a world folder (worlds\\<id>) to read world.json from")
    p.add_argument("--seed", type=int, default=1627423718)
    p.add_argument("--lake-km", type=float, default=5.0)
    p.add_argument("--water-bias", type=float, default=0.0)
    p.add_argument("--plate-km", type=float, default=5000.0)
    p.add_argument("--sub-km", type=float, default=1250.0, help="sub-plate size (capped by --plate-km)")
    p.add_argument("--activity", type=float, default=1.0)
    p.add_argument("--hscale", type=float, default=1.0)
    p.add_argument("--vscale", type=float, default=1.0)
    p.add_argument("--procedural", action="store_true")
    p.add_argument("--level", type=int, action="append", help="map level(s) (0 = 30 m per pixel); default 11 9 6")
    p.add_argument("--tiles", type=int, default=3, help="tiles per side")
    p.add_argument("--x-km", type=float, default=8.0)
    p.add_argument("--z-km", type=float, default=-16.0)
    p.add_argument("--model", action="store_true", help="run the GPU worker so the tiles get real data")
    p.add_argument("--wait", type=float, default=90.0, help="with --model: seconds to wait for final tiles")
    p.add_argument("--climate-geo", type=float, help="climate from the geography, 0..2 (default: the world's / 1)")
    p.add_argument("--zones-km", type=float, help="latitude zones: km from the equator to 60 degrees (0 = off)")
    p.add_argument("--start-lat", type=float, help="latitude at the origin with --zones-km")
    p.add_argument("--out", default=".")
    a = p.parse_args(argv)
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    seed, s = settings_from_args(a)

    tmp = Path(tempfile.mkdtemp(prefix="sp2td_map_"))
    try:
        folder = tmp / "TerrainDiffusion" / "worlds" / "preview"
        folder.mkdir(parents=True)
        srv = S.Server(types.SimpleNamespace(profile="auto", memory_cache_mb=1024, block_timeout=180, parent_pid=0))
        if a.model:
            threading.Thread(target=srv.run_worker, daemon=True).start()
        w = srv.open_world("preview", seed, str(folder), s)
        print(f"seed {seed}: {s.describe()}")
        for level in a.level or [11, 9, 6]:
            for layer in maptiles.LAYERS:
                t0 = time.time()
                while True:
                    img, q, final, ms = mosaic(srv, w, layer, level, a.x_km, a.z_km, a.tiles)
                    if final or not a.model or time.time() - t0 > a.wait:
                        break
                    time.sleep(3.0)
                name = out / f"map_L{level}_{layer}.png"
                Image.fromarray(img).save(name)
                px = 2 ** level * w.spacing
                print(f"L{level} {layer}: {px:.0f} m/px, {a.tiles * maptiles.TILE * px / 1000:.0f} km wide, quality {q}"
                      f"{' (final)' if final else ''}, render {np.median(ms):.0f} ms median / {max(ms):.0f} max"
                      f" -> {name}")
    finally:
        with srv.cond:
            srv._drop_jobs("preview")
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    main()
