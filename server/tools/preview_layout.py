"""PNG previews of a world's layout (P6 acceptance): tectonic map, the lake around the vanilla islands and, with --model,
the coarse map and the low-resolution heights the model actually makes.

    server\\.venv\\Scripts\\python.exe -I server\\tools\\preview_layout.py --seed 123 --lake-km 5 --out <folder>
    server\\.venv\\Scripts\\python.exe -I server\\tools\\preview_layout.py --world <worlds\\id folder> --model --out <folder>

--world reads world.json (and vanilla_footprint.json next to the worlds folder) like the game does. --model loads the
networks (GPU, ~10 s) and runs the coarse stage around the origin and the latents of the blocks around the lake.
"""
from __future__ import annotations

import argparse
import json
import sys
import time
import types
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from sp2td import blocks  # noqa: E402
from sp2td.pipeline import CELL_PX, Layout  # noqa: E402
from sp2td.settings import WorldSettings, Zone  # noqa: E402

VANILLA = {"minX": 0.0, "minZ": -40500.0, "maxX": 16200.0, "maxZ": 8100.0}


def colour(elev: np.ndarray) -> np.ndarray:
    """Hypsometric RGB: blues under 0 m, green-brown-white over."""
    e = np.asarray(elev, dtype=np.float64)
    out = np.zeros(e.shape + (3,), dtype=np.float64)
    sea = np.clip(-e / 5000.0, 0.0, 1.0) ** 0.5
    shallow = np.array([110, 170, 220.0])
    deep = np.array([10, 30, 90.0])
    out[e < 0] = (shallow + (deep - shallow) * sea[..., None])[e < 0]
    stops = [(0, (70, 140, 60)), (300, (120, 170, 80)), (900, (190, 180, 110)), (1800, (150, 110, 70)),
             (3000, (230, 230, 230)), (6000, (255, 255, 255))]
    h = np.maximum(e, 0.0)
    land = np.zeros(e.shape + (3,))
    for (h0, c0), (h1, c1) in zip(stops[:-1], stops[1:]):
        t = np.clip((h - h0) / (h1 - h0), 0.0, 1.0)[..., None]
        sel = (h >= h0)[..., None]
        land = np.where(sel, np.array(c0) + (np.array(c1) - np.array(c0)) * t, land)
    out[e >= 0] = land[e >= 0]
    return out.clip(0, 255).astype(np.uint8)


def save(img: np.ndarray, path: Path, rects=(), to_px=None, note: str = ""):
    im = Image.fromarray(img)
    d = ImageDraw.Draw(im)
    for r in rects:
        (x0, y0), (x1, y1) = to_px(r["minX"], r["maxZ"]), to_px(r["maxX"], r["minZ"])
        d.rectangle([min(x0, x1), min(y0, y1), max(x0, x1), max(y0, y1)], outline=(230, 40, 40))
    if note:
        d.text((4, 4), note, fill=(255, 255, 255))
    im.save(path)
    print("wrote", path)


def settings_from_args(a) -> tuple[int, WorldSettings]:
    if a.world:
        folder = Path(a.world)
        w = json.loads((folder / "world.json").read_text(encoding="utf-8"))
        sh, tc = w.get("shape", {}), w.get("tectonicsClimate", {})
        s = WorldSettings.from_json({"mode": w.get("mode"), **sh, **tc})
        seed = int(w["seed"])
        fp = folder.parent.parent / "vanilla_footprint.json"
        area = dict(VANILLA)
        if fp.exists():
            j = json.loads(fp.read_text(encoding="utf-8"))
            bs = [i["bounds"] for i in j.get("islands", []) if "bounds" in i]
            if bs:
                area = {"minX": min(b["minX"] for b in bs), "minZ": min(b["minZ"] for b in bs),
                        "maxX": max(b["maxX"] for b in bs), "maxZ": max(b["maxZ"] for b in bs)}
    else:
        seed = a.seed
        s = WorldSettings(mode="ProceduralOnly" if a.procedural else "Hybrid", lake_size_km=a.lake_km,
                          water_bias=a.water_bias, plate_size_km=a.plate_km, sub_plate_km=a.sub_km, tectonic_activity=a.activity,
                          horizontal_scale=a.hscale, vertical_exaggeration=a.vscale)
        area = dict(VANILLA)
    if getattr(a, "climate_geo", None) is not None:
        s.climate_geography = a.climate_geo
    if getattr(a, "zones_km", None) is not None:
        s.climate_zones_km = a.zones_km
    if getattr(a, "start_lat", None) is not None:
        s.start_latitude_deg = a.start_lat
    if getattr(a, "relief", None) is not None:
        s.relief_strength = a.relief
    if getattr(a, "elev_noise", None) is not None:
        s.elevation_cond_noise = a.elev_noise
    if s.mode == "Hybrid" and not s.zones:
        s.zones = [Zone.from_json({"kind": "lake", "name": "vanilla", "sizeKm": s.lake_size_km, **area})]
    return seed, s


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--world", help="a world folder (worlds\\<id>) to read world.json from")
    p.add_argument("--seed", type=int, default=1627423718)
    p.add_argument("--lake-km", type=float, default=25.0)
    p.add_argument("--water-bias", type=float, default=0.0)
    p.add_argument("--plate-km", type=float, default=5000.0)
    p.add_argument("--sub-km", type=float, default=1250.0, help="sub-plate size (capped by --plate-km)")
    p.add_argument("--activity", type=float, default=1.0)
    p.add_argument("--hscale", type=float, default=1.0)
    p.add_argument("--vscale", type=float, default=1.0)
    p.add_argument("--procedural", action="store_true", help="procedural-only world (no lake)")
    p.add_argument("--span-km", type=float, default=6000.0, help="width of the tectonic preview")
    p.add_argument("--model", action="store_true", help="also run the networks (coarse map, latents around the lake)")
    p.add_argument("--coarse-cells", type=int, default=96, help="coarse preview size in cells (7.68 km x scale each)")
    p.add_argument("--blocks", type=int, default=0, help="low-res preview radius in blocks (0 = fit the lake)")
    p.add_argument("--at-km", type=float, nargs=2, metavar=("X", "Z"), help="centre of the low-res preview (game km)")
    p.add_argument("--relief", type=float, help="ReliefFromTectonics (default: the world's / 1)")
    p.add_argument("--elev-noise", type=float, help="ElevationConditioningNoise (default: the world's / 0.5)")
    p.add_argument("--climate-geo", type=float, help="climate from the geography, 0..2 (default: the world's / 1)")
    p.add_argument("--zones-km", type=float, help="latitude zones: km from the equator to 60 degrees (0 = off)")
    p.add_argument("--start-lat", type=float, help="latitude at the origin with --zones-km")
    p.add_argument("--out", default=".")
    a = p.parse_args(argv)
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    seed, s = settings_from_args(a)
    layout = Layout(seed, s)
    print(f"seed {seed}: {s.describe()}")

    # 1. tectonics, far view
    n = 600
    span = a.span_km
    xs = np.linspace(-span / 2, span / 2, n)
    X, Z = np.meshgrid(xs, -xs)
    t = time.perf_counter()
    e = layout.tect.elevation(X, Z)
    print(f"tectonics {n}x{n} in {time.perf_counter() - t:.1f}s: land {np.mean(e > 0) * 100:.0f}%, "
          f"max {e.max():.0f} m")
    save(colour(e), out / "layout_tectonics.png",
         note=f"tectonics {span:.0f} km, plates {s.plate_size_km:g}/{s.sub_plate_km:g} km, water {s.water_bias:+g}")

    # 2. the lakes, close view (conditioning-level relief + final cap on a flat 300 m ground)
    rects = [z.to_json() for z in s.zones]
    if s.zones:
        for k, z in enumerate(s.zones):
            r = 1000.0 * (2.4 * z.size_km + 10.0)
            x0, x1, z0, z1 = z.min_x - r, z.max_x + r, z.min_z - r, z.max_z + r
            m = 700
            step = max(x1 - x0, z1 - z0) / m
            gx = np.arange(x0, x1, step)
            gz = np.arange(z1, z0, -step)
            GX, GZ = np.meshgrid(gx, gz)
            sh = layout.lake.shore(GX, GZ)
            relief = np.maximum(layout.tect.elevation(GX / 1000.0, GZ / 1000.0), 40.0)
            capped = layout.lake.soft_min(relief, layout.lake.cap(sh, layout.lake.feather_m(GX, GZ)))
            to_px = lambda x, zz: ((x - x0) / step, (z1 - zz) / step)
            save(colour(capped), out / f"layout_lake_{k}_{z.name.replace(' ', '_')}.png", rects, to_px,
                 note=f"{z.kind} '{z.name}' size {z.size_km:g} km (red: reserved rectangle)")

    if not a.model:
        return

    # 3. the networks
    from sp2td import server as S
    import torch

    torch.set_grad_enabled(False)
    srv = S.Server(types.SimpleNamespace(profile="auto", memory_cache_mb=1024, block_timeout=180, parent_pid=0))
    srv._load_networks()
    w = types.SimpleNamespace(seed=seed, layout=layout, spacing=s.spacing)
    pipe = srv._make_pipeline(w)
    c = a.coarse_cells
    t = time.perf_counter()
    cm = pipe.coarse[:, -c // 2:c // 2, -c // 2:c // 2]
    cm = (cm[:-1] / cm[-1:]).numpy()
    el = np.sign(cm[0]) * cm[0] ** 2
    print(f"coarse {c}x{c} cells in {time.perf_counter() - t:.1f}s: land {np.mean(el > 0) * 100:.0f}%")
    big = np.kron(colour(el), np.ones((6, 6, 1), dtype=np.uint8))
    cs = CELL_PX * s.spacing
    to_px = lambda x, zz: ((x / cs + c // 2) * 6, (-zz / cs + c // 2) * 6)
    save(big, out / "coarse.png", rects, to_px, note=f"coarse map {c * cs / 1000:.0f} km, {cs / 1000:.2f} km/cell")

    # 4. low-res heights (latents) around the lake
    if s.zones or a.blocks:
        z = s.zones[0] if s.zones and not a.at_km else None
        span_m = blocks.BLOCK * s.spacing
        rad = a.blocks or int(np.ceil((2.4 * z.size_km * 1000 + 30000) / span_m))
        cbi = 0 if z is None else int(round(-(z.min_z + z.max_z) / 2 / span_m))
        cbj = 0 if z is None else int(round((z.min_x + z.max_x) / 2 / span_m))
        if a.at_km:
            cbi = int(round(-a.at_km[1] * 1000.0 / span_m))
            cbj = int(round(a.at_km[0] * 1000.0 / span_m))
        L = blocks.LOWRES - 1
        size = (2 * rad + 1) * L + 1
        mosaic = np.zeros((size, size), dtype=np.float32)
        t = time.perf_counter()
        for bi in range(cbi - rad, cbi + rad + 1):
            for bj in range(cbj - rad, cbj + rad + 1):
                low = srv._lowres(w if hasattr(w, "pipeline") else _w(w, pipe), bi, bj)
                r0 = (bi - cbi + rad) * L
                c0 = (bj - cbj + rad) * L
                mosaic[r0:r0 + L + 1, c0:c0 + L + 1] = low
        print(f"low-res {2 * rad + 1}^2 blocks in {time.perf_counter() - t:.1f}s: land {np.mean(mosaic > 0) * 100:.0f}%")
        step = blocks.LOW_STEP * s.spacing
        gy, gx = np.gradient(mosaic, step / 1000.0)
        slope = np.hypot(gx, gy)[mosaic > 0]
        if slope.size:
            print(f"land slope (m/km at {step:.0f} m) p50/p90/p99 {np.percentile(slope, 50):.0f}/"
                  f"{np.percentile(slope, 90):.0f}/{np.percentile(slope, 99):.0f}; land heights p50/p95 "
                  f"{np.percentile(mosaic[mosaic > 0], 50):.0f}/{np.percentile(mosaic[mosaic > 0], 95):.0f} m")
            np.save(out / "lowres.npy", mosaic)
        i_top, j_left = blocks.origin(cbi - rad, cbj - rad)
        to_px = lambda x, zz: (x / step - j_left / blocks.LOW_STEP, -zz / step - i_top / blocks.LOW_STEP)
        save(colour(mosaic), out / "lowres_lake.png", rects, to_px,
             note=f"model heights (latents) {(2 * rad + 1) * span_m / 1000:.0f} km, {step:.0f} m/px")


def _w(w, pipe):
    w.pipeline = pipe
    return w


if __name__ == "__main__":
    main()
