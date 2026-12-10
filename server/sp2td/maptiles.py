"""Tiles of the in-game map (key M): a satellite-style picture of the world at any zoom, a tectonic plates view, the
model input view (the elevation channel the coarse model is conditioned on, one colour per coarse cell), a geological
map (the rock classes of geology.py over the terrain's shading) and a water map (runoff, rivers, lakes).

Rivers and lakes are drawn on the terrain and water layers: from the blocks' own water where a block is generated, else
from the region's plan (drainage.py, 240 m; made at the lowest priority for levels up to PLAN_LEVELS), else, zoomed out,
the large rivers of the coarse hydrology (hydrology.py tiles, for levels up to WATER_LEVELS).

Levels: at level L one map pixel is 2**L native pixels (30 m x horizontal scale at L 0); a tile is TILE x TILE map
pixels, tile (tx, ty) starting at native pixel (ty * TILE * 2**L, tx * TILE * 2**L), rows going south.

Each pixel takes the best data there is, and only the data the zoom needs is generated (on the GPU worker, at the
lowest priority, newest request first, a few seconds of work per job so a flight never waits long):

    level 0       full blocks (30 m)          kind "block"
    levels 1-3    low-resolution grids (240 m) kind "lowres" (or full blocks already on disk)
    levels 4-8    the coarse map (7.68 km)     kind "mapcoarse": 48 x 48 coarse cells
    levels 9+     the tectonic outline (the layout the model is conditioned on, computed on the CPU)

Missing pixels show the next coarser source; the answer says whether the tile is final, and the client asks again
when the world's map version has moved. Nothing here touches the flight: generated blocks and grids go to the
world's normal cache (the flight would have made the same ones).
"""
from __future__ import annotations

import json
import shutil
import threading
import time
from collections import OrderedDict
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw
from scipy import ndimage

from . import blocks, drainage, geology, hydrology, valleys
from .fastnoise import fbm
from .noise import smoothstep
from .pipeline import CELL_PX

TILE = 256
MAX_LEVEL = 12
FULL_LEVELS = 0
LOWRES_LEVELS = 3
COARSE_LEVELS = 8
UNIT = 48  # coarse cells per side of a "mapcoarse" job
QUALITY = ("outline", "coarse", "lowres", "full")
LAYERS = ("terrain", "plates", "input", "geology", "water")
WATER_LEVELS = 6  # the map asks for hydrology tiles up to this level (one tile = 48 x 48 coarse cells)
PLAN_LEVELS = 3  # the map asks for the regions' plans up to this level (a region is 123 km and costs ~10 s of GPU)
PLAN_DRAW = 8  # and draws those there are up to this one
RIVER_DRAW_Q = 10.0  # m3/s: smallest coarse river drawn at level 4, x3 per level above (cell-to-cell lines of small rivers
                     # run in parallel down smooth slopes and hide the network)
RIVER_RGB = np.array([38.0, 92.0, 200.0])
INTERMITTENT_RGB = np.array([125.0, 168.0, 222.0])
KARST_RGB = np.array([150.0, 120.0, 190.0])
LAKE_RGB = {hydrology.OPEN: (44.0, 98.0, 192.0), hydrology.CLOSED: (58.0, 150.0, 168.0),
            hydrology.DRY: (226.0, 224.0, 206.0)}
# "water" layer: runoff (mm/yr) colour stops; the plugin's legend lists the same.
RUNOFF_STOPS = ((0.0, (214, 196, 150)), (20.0, (206, 190, 128)), (100.0, (172, 186, 112)), (300.0, (112, 168, 104)),
                (700.0, (74, 150, 132)), (1500.0, (64, 118, 172)), (3000.0, (52, 80, 160)))

# "input" layer: colour bands of the conditioning elevation (m). The plugin's legend lists the same bands.
INPUT_BANDS = (
    (-99999.0, (12, 18, 58)), (-7000.0, (20, 32, 92)), (-6000.0, (28, 52, 128)), (-5000.0, (34, 78, 160)),
    (-4000.0, (44, 108, 186)), (-3000.0, (62, 140, 206)), (-2000.0, (92, 170, 222)), (-1000.0, (130, 198, 234)),
    (-200.0, (178, 224, 242)),
    (0.0, (52, 120, 66)), (100.0, (86, 150, 74)), (250.0, (138, 176, 88)), (500.0, (196, 196, 104)),
    (1000.0, (220, 170, 86)), (1500.0, (198, 128, 70)), (2000.0, (166, 92, 62)), (3000.0, (132, 74, 70)),
    (4000.0, (168, 150, 150)), (5000.0, (240, 240, 244)),
)
INPUT_SAMPLES = 64  # cells per tile side computed when a tile holds more cells than that


def target_quality(level: int) -> int:
    if level <= FULL_LEVELS:
        return 3
    if level <= LOWRES_LEVELS:
        return 2
    if level <= COARSE_LEVELS:
        return 1
    return 0


class MapState:
    """A world's map data: coarse units (memory + disk), small caches of rendered tiles and read blocks."""

    def __init__(self, world_folder: Path, digest: str):
        root = Path(world_folder) / "map"
        self.folder = root / digest
        if root.exists():
            for old in root.iterdir():
                if old.is_dir() and old.name != digest:
                    shutil.rmtree(old, ignore_errors=True)
        self.folder.mkdir(parents=True, exist_ok=True)
        self.data_root = Path(world_folder).parent.parent
        self.lock = threading.Lock()
        self.version = 0
        self.units: dict = {}
        self.missing_units: set = set()
        self.tiles: OrderedDict = OrderedDict()
        self.fields: OrderedDict = OrderedDict()
        self.blocks: OrderedDict = OrderedDict()
        self._vanilla = None
        self._vanilla_checked = -1e9

    def bump(self):
        with self.lock:
            self.version += 1

    # --- coarse units ---------------------------------------------------------------------------------------------

    def unit_path(self, u: int, v: int) -> Path:
        return self.folder / f"c_{u}_{v}.npy"

    def unit(self, u: int, v: int):
        key = (u, v)
        with self.lock:
            if key in self.units:
                return self.units[key]
            if key in self.missing_units:
                return None
        arr = None
        p = self.unit_path(u, v)
        if p.exists():
            try:
                arr = np.load(p)
            except Exception:
                arr = None
        with self.lock:
            if arr is not None:
                self.units[key] = arr
            else:
                self.missing_units.add(key)
        return arr

    def put_unit(self, u: int, v: int, arr: np.ndarray):
        arr = arr.astype(np.float32)
        tmp = self.unit_path(u, v).with_suffix(".tmp.npy")
        np.save(tmp, arr)
        tmp.replace(self.unit_path(u, v))
        with self.lock:
            self.units[(u, v)] = arr
            self.missing_units.discard((u, v))

    # --- caches -----------------------------------------------------------------------------------------------------

    def _lru_get(self, cache: OrderedDict, key):
        with self.lock:
            val = cache.get(key)
            if val is not None:
                cache.move_to_end(key)
            return val

    def _lru_put(self, cache: OrderedDict, key, val, limit: int):
        with self.lock:
            cache[key] = val
            cache.move_to_end(key)
            while len(cache) > limit:
                cache.popitem(last=False)

    def block(self, store, kind: str, bi: int, bj: int):
        key = (kind, bi, bj)
        arr = self._lru_get(self.blocks, key)
        if arr is not None:
            return arr
        if kind == "full":
            arr = store.read(bi, bj)
        elif kind == "water":
            arr = store.read_water(bi, bj)
        else:
            try:
                data = store.lowres_path(bi, bj).read_bytes()
            except FileNotFoundError:
                data = None
            arr = None if data is None or len(data) != blocks.LOWRES * blocks.LOWRES * 4 else \
                np.frombuffer(data, "<f4").reshape(blocks.LOWRES, blocks.LOWRES)
        if arr is not None:
            self._lru_put(self.blocks, key, arr, 40)
        return arr

    def rivers(self, store, bi: int, bj: int) -> np.ndarray | None:
        """The segments of a block's rivers: (row0, col0, row1, col1 in block px, width m), n x 5."""
        key = ("rivers", bi, bj)
        arr = self._lru_get(self.blocks, key)
        if arr is None and store.has(bi, bj):
            data = store.read_rivers_bytes(bi, bj)
            seg = [np.column_stack([a[:-1, :2], a[1:, :2], a[:-1, 3]]) for a in valleys.unpack_lines(data)] if data else []
            arr = np.concatenate(seg) if seg else np.zeros((0, 5), np.float32)
            self._lru_put(self.blocks, key, arr, 40)
        return arr

    # --- the vanilla islands (Vanilla + procedural) -----------------------------------------------------------------

    def vanilla(self):
        """(heights m, row 0 north; minX, minZ, maxX, maxZ) of the vanilla islands, recorded by the plugin, or None."""
        now = time.monotonic()
        if self._vanilla is not None or now - self._vanilla_checked < 10.0:
            return self._vanilla  # the plugin writes it at the start of a flight: look again now and then
        self._vanilla_checked = now
        try:
            meta = json.loads((self.data_root / "vanilla_footprint.json").read_text(encoding="utf-8")).get("heightmap")
            if meta:
                w, h = int(meta["width"]), int(meta["height"])
                data = np.fromfile(self.data_root / meta["file"], dtype="<f4")
                if data.size == w * h:
                    self._vanilla = (data.reshape(h, w), float(meta["minX"]), float(meta["minZ"]), float(meta["maxX"]),
                                     float(meta["maxZ"]))
        except Exception:
            self._vanilla = None
        return self._vanilla


# --- rendering ---------------------------------------------------------------------------------------------------------

def render(server, w, layer: str, level: int, tx: int, ty: int) -> dict:
    """Renders one tile. Returns {rgb (bytes, rows south to north), quality, final, queued}."""
    level = int(np.clip(level, 0, MAX_LEVEL))
    key = (layer, level, tx, ty)
    cached = w.map._lru_get(w.map.tiles, key)
    if cached is not None:
        return cached
    if layer == "input":
        img = input_image(w, level, tx, ty)
        out = {"rgb": np.ascontiguousarray(img[::-1]).tobytes(), "quality": "input", "final": True, "queued": 0}
        w.map._lru_put(w.map.tiles, key, out, 160)
        return out

    p = 2 ** level
    s = w.spacing
    i0 = ty * TILE * p
    j0 = tx * TILE * p
    r = np.arange(TILE, dtype=np.float64)
    ii = (i0 + (r + 0.5) * p)[:, None] * np.ones((1, TILE))
    jj = (j0 + (r + 0.5) * p)[None, :] * np.ones((TILE, 1))
    elev = np.full((TILE, TILE), np.nan)
    quality = np.zeros((TILE, TILE), dtype=np.int8)
    queued = 0

    # 1. blocks and low grids
    if level <= LOWRES_LEVELS:
        queued += _from_blocks(server, w, level, ii, jj, elev, quality)

    # 2. the coarse map (also the climate everywhere it exists)
    cel, ctemp, cprec, q = _from_coarse(server, w, level, ii, jj)
    queued += q
    finish = np.zeros((TILE, TILE), dtype=bool)  # pixels that still need exaggeration and the lake cap
    use = np.isnan(elev) & ~np.isnan(cel)
    elev[use] = cel[use]
    quality[use] = 1
    finish |= use

    # 3. the tectonic outline where nothing else is there (and its climate)
    otemp = oprec = None
    if np.isnan(elev).any() or np.isnan(ctemp).any():
        oel, otemp, oprec = _outline(w, level, tx, ty)
        use = np.isnan(elev)
        elev[use] = oel[use]
        quality[use] = 0
        finish |= use
    if finish.any():
        elev = _finish(w, elev, finish, i0, j0, p)

    # 4. the vanilla islands themselves
    _vanilla(w, ii, jj, elev, quality)

    temp = ctemp
    prec = cprec
    if otemp is not None:
        temp = np.where(np.isnan(temp), otemp, temp)
        prec = np.where(np.isnan(prec), oprec, prec)
        celev = np.where(np.isnan(cel), elev, cel)
    else:
        celev = cel
    temp = temp - 0.0065 * (np.maximum(elev, 0.0) - np.maximum(celev, 0.0))  # lapse rate from the coarse height

    pixel_m = p * s
    if layer == "plates":
        img = _plates_image(w, level, tx, ty, elev, pixel_m)
    elif layer == "geology":
        img = geology_image(w, level, tx, ty, ii, jj, elev, pixel_m)
    elif layer == "water":
        img = satellite(elev, temp, prec, pixel_m, level)  # replaced below where the hydrology is known
    else:
        img = satellite(elev, temp, prec, pixel_m, level)
    water_q = 0
    if layer in ("terrain", "water") and getattr(w, "hydro", None) is not None and level <= COARSE_LEVELS:
        img, water_q = water_overlay(server, w, layer, level, tx, ty, ii, jj, img, elev, quality, pixel_m)
        queued += water_q

    worst = int(quality.min())
    final = (worst >= target_quality(level) or (queued == 0 and level > COARSE_LEVELS)) and water_q == 0
    out = {"rgb": np.ascontiguousarray(img[::-1]).tobytes(), "quality": QUALITY[worst], "final": bool(final),
           "queued": queued}
    if final:
        w.map._lru_put(w.map.tiles, key, out, 160)
    return out


def _from_blocks(server, w, level, ii, jj, elev, quality) -> int:
    """Full blocks, else low grids, where they are on disk; queues what this level needs. Returns jobs queued."""
    bi_px = np.floor((ii + blocks.BLOCK // 2) / blocks.BLOCK).astype(np.int64)
    bj_px = np.floor((jj + blocks.BLOCK // 2) / blocks.BLOCK).astype(np.int64)
    queued = 0
    for bi in np.unique(bi_px):
        for bj in np.unique(bj_px):
            sel = (bi_px == bi) & (bj_px == bj)
            if not sel.any():
                continue
            bi_, bj_ = int(bi), int(bj)
            oi, oj = blocks.origin(bi_, bj_)
            li = ii[sel] - oi
            lj = jj[sel] - oj
            full = w.map.block(w.store, "full", bi_, bj_) if w.store.has(bi_, bj_) else None
            if full is not None:
                elev[sel] = ndimage.map_coordinates(full, [li, lj], order=1, mode="nearest")
                quality[sel] = 3
                continue
            if level <= FULL_LEVELS:
                queued += server.map_job(w, "block", bi_, bj_)
            low = w.map.block(w.store, "low", bi_, bj_) if w.store.has_lowres(bi_, bj_) else None
            if low is not None:
                elev[sel] = ndimage.map_coordinates(low, [li / blocks.LOW_STEP, lj / blocks.LOW_STEP], order=1,
                                                    mode="nearest")
                quality[sel] = 2
            elif level > FULL_LEVELS:
                queued += server.map_job(w, "lowres", bi_, bj_)
    return queued


def _from_coarse(server, w, level, ii, jj):
    """Coarse elevation, temperature and rain at the pixels (NaN where the coarse map is not made yet)."""
    fi = ii / CELL_PX - 0.5
    fj = jj / CELL_PX - 0.5
    c0i, c1i = int(np.floor(fi.min())), int(np.floor(fi.max())) + 2
    c0j, c1j = int(np.floor(fj.min())), int(np.floor(fj.max())) + 2
    nan = np.full(ii.shape, np.nan)
    queued = 0
    u0, u1 = c0i // UNIT, (c1i - 1) // UNIT
    v0, v1 = c0j // UNIT, (c1j - 1) // UNIT
    if (u1 - u0 + 1) * (v1 - v0 + 1) > 400:
        return nan, nan, nan, 0
    mosaic = np.full((3, (u1 - u0 + 1) * UNIT, (v1 - v0 + 1) * UNIT), np.nan, dtype=np.float32)
    any_unit = False
    for u in range(u0, u1 + 1):
        for v in range(v0, v1 + 1):
            arr = w.map.unit(u, v)
            if arr is None:
                if level <= COARSE_LEVELS:
                    queued += server.map_job(w, "mapcoarse", u, v)
                continue
            any_unit = True
            mosaic[:, (u - u0) * UNIT:(u - u0 + 1) * UNIT, (v - v0) * UNIT:(v - v0 + 1) * UNIT] = arr[:3]
    if not any_unit:
        return nan, nan, nan, queued
    ri = fi - u0 * UNIT
    rj = fj - v0 * UNIT
    out = [ndimage.map_coordinates(mosaic[k].astype(np.float64), [ri, rj], order=1, mode="nearest", cval=np.nan)
           for k in range(3)]
    return out[0], out[1], out[2], queued


def _outline(w, level, tx, ty):
    """Tectonic outline (conditioning elevation, m) with a rough climate, computed every 4 px and interpolated."""
    key = ("outline", level, tx, ty)
    cached = w.map._lru_get(w.map.fields, key)
    if cached is not None:
        return cached
    p = 2 ** level
    step = 4
    n = TILE // step + 1
    g = np.arange(n, dtype=np.float64) * step * p
    gi = ty * TILE * p + g[:, None] * np.ones((1, n))
    gj = tx * TILE * p + g[None, :] * np.ones((n, 1))
    xk = gj * w.spacing / 1000.0
    zk = -gi * w.spacing / 1000.0
    tect = w.layout.tect
    e = tect.elevation(xk, zk)
    st = w.settings
    temp = 15.0 + 9.0 * fbm(xk / 1500.0, zk / 1500.0, w.layout.seed, 70, 3)
    prec = 900.0 * (1.0 + 0.8 * fbm(xk / 700.0, zk / 700.0, w.layout.seed, 71, 3))
    if w.layout.climate.active:  # the zones' medians and the geography (climate.py), on cells
        temp, prec = w.layout.climate.outline(gi / 256.0, gj / 256.0, zk, temp, prec)
    temp = temp + st.temperature_offset_c
    prec = np.clip(prec * st.humidity, 50.0, 4000.0)
    out = tuple(_upsample(a, step) for a in (e, temp - 0.0065 * np.maximum(e, 0.0), prec))
    w.map._lru_put(w.map.fields, key, out, 256)
    return out


def _upsample(g: np.ndarray, step: int) -> np.ndarray:
    """Grid sampled at pixel corners every `step` px -> TILE x TILE pixel centres."""
    c = (np.arange(TILE, dtype=np.float64) + 0.5) / step
    rr, cc = np.meshgrid(c, c, indexing="ij")
    return ndimage.map_coordinates(g, [rr, cc], order=1, mode="nearest")


def _finish(w, elev, mask, i0, j0, p):
    """Vertical exaggeration and the lake cap on pixels that did not come from finished blocks."""
    out = elev.copy()
    out[mask] *= w.settings.vertical_exaggeration
    lake = w.layout.lake
    if lake.empty:
        return out
    s = w.spacing
    x0, x1 = j0 * s, (j0 + TILE * p) * s
    z1, z0 = -i0 * s, -(i0 + TILE * p) * s
    if not lake.touches(x0, x1, z0, z1):
        return out
    step = 4
    n = TILE // step + 1
    g = np.arange(n, dtype=np.float64) * step * p
    X = (j0 + g)[None, :] * s * np.ones((n, 1))
    Z = -(i0 + g)[:, None] * s * np.ones((1, n))
    shore = _upsample(lake.shore(X, Z), step)
    feather = _upsample(lake.feather_m(X, Z), step)
    capped = lake.soft_min(out, lake.cap(shore, feather))
    capped = np.where(shore > 3.0 * feather, out, capped)
    out[mask] = capped[mask]
    return out


def _vanilla(w, ii, jj, elev, quality):
    v = w.map.vanilla() if any(z.kind == "lake" for z in w.settings.zones) else None
    if v is None:
        return
    heights, x0, z0, x1, z1 = v
    X = jj * w.spacing
    Z = -ii * w.spacing
    inside = (X >= x0) & (X <= x1) & (Z >= z0) & (Z <= z1)
    if not inside.any():
        return
    h, wd = heights.shape
    col = (X[inside] - x0) / (x1 - x0) * (wd - 1)
    row = (z1 - Z[inside]) / (z1 - z0) * (h - 1)
    hv = ndimage.map_coordinates(heights.astype(np.float64), [row, col], order=1, mode="nearest")
    land = hv > 0.5
    idx = np.nonzero(inside)
    elev[idx[0][land], idx[1][land]] = hv[land]
    quality[idx[0][land], idx[1][land]] = 3


def input_cells(w, level: int, tx: int, ty: int):
    """Conditioning elevation (m) of the coarse cells of a tile, and how many map pixels one value covers.
    A tile at level L spans 2**L cells per side (tiles start on cell borders): up to INPUT_SAMPLES of them every cell
    is computed; beyond, one cell in every 2**L / INPUT_SAMPLES (the cell under the middle of each block of pixels)."""
    cells = 2 ** level  # cells per tile side
    n = min(cells, INPUT_SAMPLES)
    stride = cells // n
    r = np.arange(n, dtype=np.int64) * stride + stride // 2
    ci = ty * cells + r[:, None] * np.ones((1, n), dtype=np.int64)
    cj = tx * cells + r[None, :] * np.ones((n, 1), dtype=np.int64)
    return w.layout.conditioning_elevation(ci, cj), TILE // n


def input_colours(elev: np.ndarray) -> np.ndarray:
    bounds = np.array([b for b, _ in INPUT_BANDS[1:]])
    cols = np.array([c for _, c in INPUT_BANDS], dtype=np.uint8)
    return cols[np.searchsorted(bounds, elev, side="right")]


def input_image(w, level: int, tx: int, ty: int) -> np.ndarray:
    """One flat colour per coarse cell (the resolution the model sees), with the 0 m line and, when cells are big
    enough, a faint grid of the cells."""
    key = ("input", level, tx, ty)
    cached = w.map._lru_get(w.map.fields, key)
    if cached is None:
        cached = input_cells(w, level, tx, ty)
        w.map._lru_put(w.map.fields, key, cached, 256)
    elev, px = cached
    img = np.repeat(np.repeat(input_colours(elev), px, axis=0), px, axis=1).astype(np.float64)
    if px >= 16:
        edge = np.zeros(TILE, dtype=bool)
        edge[::px] = True
        grid = edge[:, None] | edge[None, :]
        img[grid] = img[grid] * 0.78
    if 2 ** level <= INPUT_SAMPLES:  # every cell computed: the 0 m line between cells
        land = np.repeat(np.repeat(elev > 0.0, px, axis=0), px, axis=1)
        coast = np.zeros_like(land)
        coast[:-1] |= land[:-1] != land[1:]
        coast[:, :-1] |= land[:, :-1] != land[:, 1:]
        img[coast] = (20, 20, 20)
    return np.clip(img, 0, 255).astype(np.uint8)


def probe(w, x: float, z: float) -> dict:
    """What the model input view shows at game position (x, z) metres: the cell and its conditioning elevation; the
    rock there (every unit level); and the cell's hydrology when its tile is computed."""
    cs = CELL_PX * w.spacing
    ci, cj = int(np.floor(-z / cs)), int(np.floor(x / cs))
    e = float(w.layout.conditioning_elevation(np.array([ci]), np.array([cj]))[0])
    rock = int(w.layout.geology.classes(np.array([x / 1000.0]), np.array([z / 1000.0]))[0])
    out = {"cell": [ci, cj], "cellKm": cs / 1000.0, "inputM": round(e, 1),
           "modelValue": round(float(np.sign(e) * np.sqrt(abs(e))), 3), "rock": geology.NAMES[rock],
           "rockIndex": rock}
    if getattr(w, "hydro", None) is not None:
        t = w.hydro.tile(hydrology.tile_of(ci), hydrology.tile_of(cj))
        if t is not None:
            a, b = ci - hydrology.core_start(t["u"]), cj - hydrology.core_start(t["v"])
            kind = int(t["kind"][a, b])
            lk = int(t["lkind"][a, b])
            out["water"] = {
                "runoffMm": round(float(t["runoff"][a, b]), 1), "rainMm": round(float(t["rain"][a, b]), 1),
                "petMm": round(float(t["pet"][a, b]), 1), "dischargeM3s": round(float(t["q"][a, b]), 2),
                "river": bool(kind & hydrology.RIVER), "intermittent": bool(kind & hydrology.INTERMITTENT),
                "karst": bool(kind & hydrology.KARST), "sea": bool(kind & hydrology.SEA),
                "lake": ("", "open", "salt", "dry")[lk] if lk in (0, 1, 2, 3) else "",
                "lakeLevelM": None if lk == 0 else round(float(t["level"][a, b]) * w.settings.vertical_exaggeration, 1),
            }
            _probe_plan(w, x, z, out["water"])
    return out


def _probe_plan(w, x: float, z: float, water: dict):
    """The river (the largest within 500 m) or lake of the region's plan at a position, in place of the coarse cell's."""
    if getattr(w, "plans", None) is None:
        return
    r, c = int(np.floor(-z / w.spacing / drainage.CELL)), int(np.floor(x / w.spacing / drainage.CELL))
    u, v = (r - drainage.region_start(0)) // drainage.N, (c - drainage.region_start(0)) // drainage.N
    plan = w.plans.region(u, v)
    if plan is None:
        return
    a, b = r - drainage.region_start(u), c - drainage.region_start(v)
    near = (slice(max(a - 2, 0), a + 3), slice(max(b - 2, 0), b + 3))
    q = float(np.where(plan["sea"][near], 0.0, plan["q"][near]).max())
    kind = int(plan["kind"][a, b])
    water.update(river=q >= drainage.Q_MIN and kind == 0, intermittent=False, karst=False, sea=bool(plan["sea"][a, b]),
                 dischargeM3s=round(q, 2), lake=("", "open", "salt", "frozen")[kind],
                 lakeLevelM=None if kind == 0 else round(float(plan["level"][a, b]) * w.settings.vertical_exaggeration, 1))


def geology_classes(w, level: int, tx: int, ty: int, ii: np.ndarray, jj: np.ndarray):
    """Rock class of each map pixel (at its centre), leaving out units smaller than four pixels; computed every other
    pixel at the two finest levels (units there are hundreds of metres at least), where the bedrock under the cover
    comes too (the image takes the cover off steep ground, as the blocks do). Returns (class, bedrock or None)."""
    key = ("geology", level, tx, ty)
    cached = w.map._lru_get(w.map.fields, key)
    if cached is not None:
        return cached
    geo = w.layout.geology
    st = 2 if level <= 1 else 1
    s = w.spacing / 1000.0
    p = 2 ** level
    pixel_km = p * s
    logp = None
    if 4 * p >= CELL_PX:  # zoomed out: the shares at the cells under every 4th pixel, interpolated (like _outline)
        step = 4
        n = TILE // step + 1
        g = np.arange(n, dtype=np.float64) * step * p
        gi = ty * TILE * p + g[:, None] * np.ones((1, n))
        gj = tx * TILE * p + g[None, :] * np.ones((n, 1))
        f = geo.fields_on_grid(gj * s, -gi * s)
        logp = np.stack([_upsample(f[..., c], step) for c in range(geology.NK)], axis=-1)
    got = geo.classes(jj[::st, ::st] * s, -ii[::st, ::st] * s, min_km=4.0 * pixel_km,
                      logp=None if logp is None else logp[::st, ::st], bedrock=level <= 1)
    out = tuple(np.repeat(np.repeat(c, st, axis=0), st, axis=1)[:TILE, :TILE] for c in got) if level <= 1 else (got, None)
    w.map._lru_put(w.map.fields, key, out, 256)
    return out


def geology_image(w, level, tx, ty, ii, jj, elev, pixel_m) -> np.ndarray:
    """The rock classes over the terrain's shading; the sea in blues by depth."""
    cls, bed = geology_classes(w, level, tx, ty, ii, jj)
    if bed is not None:
        gy, gx = np.gradient(elev, pixel_m)
        slope = ndimage.uniform_filter(np.hypot(gx, gy), 5, mode="nearest")
        cls = np.where((cls == geology.COVER) & (slope > geology.COVER_SLOPE), bed, cls)
    shade = hillshade(elev, pixel_m, level)[..., None]
    img = geology.COLOURS[cls].astype(np.float64) * (0.5 + 0.6 * shade)
    depth = smoothstep(0.0, 4000.0, -elev)
    sea = _mix(np.array([70.0, 120.0, 170.0]), np.array([18.0, 40.0, 84.0]), depth) * (0.85 + 0.15 * shade)
    img = np.where((elev <= 0.0)[..., None], sea, img)
    return np.clip(img, 0, 255).astype(np.uint8)


# --- water -------------------------------------------------------------------------------------------------------------

def water_overlay(server, w, layer, level, tx, ty, ii, jj, img, elev, quality, pixel_m):
    """Rivers and lakes over a terrain or water image: the blocks' own water where the pixel comes from a block, the
    region's plan where there is one, the coarse hydrology's large rivers elsewhere (from cell centre to cell centre). The water
    layer's ground shows the runoff. Returns (image, jobs queued)."""
    p = 2 ** level
    i0, j0 = ty * TILE * p, tx * TILE * p
    ci0 = int(np.floor(i0 / CELL_PX)) - 1
    ci1 = int(np.floor((i0 + TILE * p - 1) / CELL_PX)) + 2
    cj0 = int(np.floor(j0 / CELL_PX)) - 1
    cj1 = int(np.floor((j0 + TILE * p - 1) / CELL_PX)) + 2
    names = ["q", "rcv", "kind", "lkind", "frac", "level", "runoff"]
    f, have, missing = w.hydro.cells_partial(ci0, ci1, cj0, cj1, names)
    queued = 0
    if level <= WATER_LEVELS:
        for u, v in missing:
            queued += server.map_job(w, "hydro", u, v)
    img = img.astype(np.float64)
    fi = ii / CELL_PX - 0.5 - ci0
    fj = jj / CELL_PX - 0.5 - cj0
    if layer == "water":
        run = np.where(have, f["runoff"], np.nan).astype(np.float64)
        r = ndimage.map_coordinates(np.nan_to_num(run, nan=-1.0), [fi, fj], order=1, mode="nearest")
        known = ndimage.map_coordinates(have.astype(np.float64), [fi, fj], order=1, mode="nearest") > 0.5
        base = _ramp(np.maximum(r, 0.0), RUNOFF_STOPS)
        shade = hillshade(elev, pixel_m, level)[..., None]
        ground = base * (0.55 + 0.55 * shade)
        grey = np.full_like(ground, 150.0) * (0.55 + 0.55 * shade)
        land = (elev > 0.0)[..., None]
        img = np.where(land, np.where(known[..., None], ground, grey), img)
    fine = quality >= 3
    planned, q_jobs = _plan_water(server, w, level, i0, j0, p, ii, jj, elev, fine, img)
    queued += q_jobs
    # rivers from the coarse cells
    kind = f["kind"]
    q_draw = RIVER_DRAW_Q * 3.0 ** max(level - 4, 0)  # zoomed out, only the larger rivers
    sel = (((kind & hydrology.RIVER) > 0) & ((kind & hydrology.SEA) == 0) & (f["rcv"] >= 0) & have
           & (np.nan_to_num(f["q"]) >= q_draw))
    if level <= LOWRES_LEVELS:
        sel[:] = False  # cell-to-cell lines are too coarse this close: only the blocks' own rivers
    if sel.any():
        a, b = np.nonzero(sel)
        code = f["rcv"][a, b].astype(np.int64)
        di = np.array([d[0] for d in hydrology.D8])[code]
        dj = np.array([d[1] for d in hydrology.D8])[code]
        q = f["q"][a, b].astype(np.float64)
        y0 = ((ci0 + a + 0.5) * CELL_PX - i0) / p - 0.5
        x0 = ((cj0 + b + 0.5) * CELL_PX - j0) / p - 0.5
        y1 = y0 + di * CELL_PX / p
        x1 = x0 + dj * CELL_PX / p
        cell_px = CELL_PX / p
        width = np.where(q >= 1000.0, 2, np.where(q >= 50.0, 1, 0)) if cell_px >= 8 else np.where(q >= 1000.0, 1, 0)
        k = kind[a, b]
        karst = KARST_RGB if layer == "water" else INTERMITTENT_RGB
        rgb = np.where(((k & hydrology.KARST) > 0)[:, None], karst,
                       np.where(((k & hydrology.INTERMITTENT) > 0)[:, None], INTERMITTENT_RGB, RIVER_RGB))
        dashed = (k & (hydrology.INTERMITTENT | hydrology.KARST)) > 0
        steps = int(np.ceil(cell_px * 1.5)) * 2 + 2
        t = np.linspace(0.0, 1.0, steps)
        py = y0[:, None] + (y1 - y0)[:, None] * t[None, :]
        px = x0[:, None] + (x1 - x0)[:, None] * t[None, :]
        keep = ~(dashed[:, None] & ((np.floor(t * cell_px * 1.5 / 3.0) % 2) == 1)[None, :])
        for r in (0, 1, 2):
            m = (width >= r)[:, None] & keep
            for dy in range(-r, r + 1):
                for dx in range(-r, r + 1):
                    if max(abs(dy), abs(dx)) != r:
                        continue
                    yy = np.round(py + dy).astype(np.int64)
                    xx = np.round(px + dx).astype(np.int64)
                    ok = m & (yy >= 0) & (yy < TILE) & (xx >= 0) & (xx < TILE)
                    if not ok.any():
                        continue
                    seg = np.broadcast_to(np.arange(len(a))[:, None], ok.shape)[ok]
                    Y, X = yy[ok], xx[ok]
                    on = ~fine[Y, X] & ~planned[Y, X] & (elev[Y, X] > 0.0)
                    img[Y[on], X[on]] = rgb[seg[on]]
    # the blocks' own water
    if fine.any() and level <= LOWRES_LEVELS:
        _block_water(w, ii, jj, elev, fine, img)
    return np.clip(img, 0, 255).astype(np.uint8), queued


PLAN_LAKE_RGB = {drainage.OPEN: LAKE_RGB[hydrology.OPEN], drainage.CLOSED: LAKE_RGB[hydrology.CLOSED],
                 drainage.FROZEN: (206.0, 224.0, 238.0)}


def _draw_rivers(img, mask, y0, x0, y1, x1, q, width_px, rgb=RIVER_RGB):
    """River segments (tile px) over the image where mask allows: lines of their own width, at least one pixel."""
    layer = Image.new("L", (TILE, TILE), 0)
    d = ImageDraw.Draw(layer)
    wd = np.clip(np.round(width_px), 1, 40).astype(int)
    for a, b, c, e, t in zip(x0.tolist(), y0.tolist(), x1.tolist(), y1.tolist(), wd.tolist()):
        d.line((a, b, c, e), fill=255, width=t)
    m = (np.asarray(layer) > 0) & mask
    img[m] = rgb


def _plan_water(server, w, level, i0, j0, p, ii, jj, elev, fine, img):
    """Lakes and rivers of the regions' plans where the pixels do not come from a block. Returns (pixels of the tile with
    a plan, jobs queued)."""
    planned = np.zeros((TILE, TILE), dtype=bool)
    if getattr(w, "plans", None) is None or level > PLAN_DRAW:
        return planned, 0
    C, N = drainage.CELL, drainage.N
    r0, r1 = i0 // C, (i0 + TILE * p - 1) // C
    c0, c1 = j0 // C, (j0 + TILE * p - 1) // C
    s0, queued = drainage.region_start(0), 0
    for u in range((r0 - s0) // N, (r1 - s0) // N + 1):
        for v in range((c0 - s0) // N, (c1 - s0) // N + 1):
            plan = w.plans.region(u, v)
            if plan is None:
                if level <= PLAN_LEVELS:
                    queued += server.map_job(w, "region", u, v)
                continue
            ro, co = drainage.region_start(u), drainage.region_start(v)
            a = np.floor(ii / C).astype(np.int64) - ro
            b = np.floor(jj / C).astype(np.int64) - co
            here = (a >= 0) & (a < N) & (b >= 0) & (b < N)
            planned |= here
            free = here & ~fine
            kind = np.zeros((TILE, TILE), dtype=np.uint8)
            kind[free] = plan["kind"][a[free], b[free]]
            for k, rgb in PLAN_LAKE_RGB.items():
                img[kind == k] = rgb
            q = plan["q"]
            q_min = 0.0 if level <= 1 else 2.0 * 2.5 ** (level - 2)
            x, y = np.nonzero((q >= max(q_min, drainage.Q_MIN)) & (plan["rcv"] >= 0) & ~plan["sea"] & (plan["kind"] == 0))
            near = (x + ro >= r0 - 2) & (x + ro <= r1 + 2) & (y + co >= c0 - 2) & (y + co <= c1 + 2)
            x, y = x[near], y[near]
            if x.size == 0:
                continue
            code = plan["rcv"][x, y].astype(np.int64)
            di = np.array([k[0] for k in hydrology.D8])[code]
            dj = np.array([k[1] for k in hydrology.D8])[code]
            Y = ((x + ro + 0.5) * C - i0) / p - 0.5
            X = ((y + co + 0.5) * C - j0) / p - 0.5
            qs = q[x, y]
            wide = np.maximum(valleys.width_m(qs) / (p * w.spacing), np.log10(np.maximum(qs, 1.0)) * 0.8)
            _draw_rivers(img, free & (elev > 0.0), Y, X, Y + di * C / p, X + dj * C / p, qs, wide)
    return planned, queued


def _block_water(w, ii, jj, elev, fine, img):
    bi_px = np.floor((ii + blocks.BLOCK // 2) / blocks.BLOCK).astype(np.int64)
    bj_px = np.floor((jj + blocks.BLOCK // 2) / blocks.BLOCK).astype(np.int64)
    for bi in np.unique(bi_px[fine]):
        for bj in np.unique(bj_px[fine]):
            sel = fine & (bi_px == bi) & (bj_px == bj)
            if not sel.any():
                continue
            oi, oj = blocks.origin(int(bi), int(bj))
            lines = w.map.rivers(w.store, int(bi), int(bj))
            if lines is not None and len(lines):
                p = float(ii[1, 0] - ii[0, 0])
                _draw_rivers(img, sel, (lines[:, 0] + oi - ii[0, 0]) / p, (lines[:, 1] + oj - jj[0, 0]) / p,
                             (lines[:, 2] + oi - ii[0, 0]) / p, (lines[:, 3] + oj - jj[0, 0]) / p, None,
                             lines[:, 4] / (p * w.spacing))
            lv = w.map.block(w.store, "water", int(bi), int(bj))
            if lv is None:
                continue
            v = ndimage.map_coordinates(lv, [ii[sel] - oi, jj[sel] - oj], order=0, mode="nearest")
            wet = (v > elev[sel] + 0.05) & (v != 0.0)  # 0: the sea, drawn by its depth
            if wet.any():
                Y, X = np.nonzero(sel)
                img[Y[wet], X[wet]] = LAKE_RGB[hydrology.OPEN]


def _ramp(x, stops):
    xs = np.array([s[0] for s in stops])
    cs = np.array([s[1] for s in stops], dtype=np.float64)
    lx = np.log1p(np.maximum(x, 0.0))
    lxs = np.log1p(xs)
    out = np.stack([np.interp(lx, lxs, cs[:, c]) for c in range(3)], axis=-1)
    return out


# --- colours -----------------------------------------------------------------------------------------------------------

def hillshade(elev: np.ndarray, pixel_m: float, level: int) -> np.ndarray:
    """Lambert shade in [0, 1], light from the north-west, relief exaggerated more when zoomed out."""
    zf = 1.0 + 0.55 * level
    gy, gx = np.gradient(np.maximum(elev, 0.0), pixel_m)  # gy: per row (south), gx: per column (east)
    gn = -gy * zf
    ge = gx * zf
    az, alt = np.radians(315.0), np.radians(42.0)
    lx, ly, lz = np.sin(az) * np.cos(alt), np.cos(az) * np.cos(alt), np.sin(alt)
    shade = (-ge * lx - gn * ly + lz) / np.sqrt(1.0 + ge * ge + gn * gn)
    return np.clip(shade / lz, 0.0, 1.6) / 1.6


def _mix(a, b, t):
    t = np.asarray(t)[..., None]
    return np.asarray(a, dtype=np.float64) + (np.asarray(b, dtype=np.float64) - np.asarray(a, dtype=np.float64)) * t


def satellite(elev, temp, prec, pixel_m: float, level: int) -> np.ndarray:
    """Satellite-like colours: biome from temperature and rain, rock on steep ground, snow when cold, water by depth,
    shaded relief."""
    temp = np.where(np.isnan(temp), 12.0, temp)
    prec = np.where(np.isnan(prec), 800.0, prec)
    warm = smoothstep(-5.0, 25.0, temp)
    desert = _mix((175, 165, 150), (214, 190, 146), warm)
    grass = _mix((118, 124, 84), (150, 146, 82), warm)
    forest = _mix((38, 60, 44), (30, 78, 36), warm)
    land = _mix(desert, grass, smoothstep(150.0, 700.0, prec))
    land = _mix(land, forest, smoothstep(550.0, 1500.0, prec) * smoothstep(-8.0, -2.0, temp))
    land = _mix(land, (140, 134, 120), (1.0 - smoothstep(-4.0, 4.0, temp)) * 0.7)
    gy, gx = np.gradient(elev, pixel_m)
    slope = np.hypot(gx, gy)
    land = _mix(land, (126, 118, 108), smoothstep(0.35, 0.8, slope))
    land = _mix(land, (212, 202, 172), smoothstep(5.0, 1.0, elev) * (1.0 - smoothstep(0.05, 0.15, slope)))
    land = _mix(land, (238, 240, 244), 1.0 - smoothstep(-11.0, -3.0, temp))
    depth = np.maximum(-elev, 0.0)
    water = _mix((70, 160, 172), (26, 78, 118), np.sqrt(smoothstep(0.0, 250.0, depth)))  # shelves and inland seas
    water = _mix(water, (8, 28, 66), smoothstep(250.0, 4500.0, depth) ** 0.6)
    shade = hillshade(elev, pixel_m, level)
    land = land * (0.3 + 0.95 * shade[..., None])
    water = water * (0.88 + 0.2 * shade[..., None])
    rgb = np.where((elev > 0.0)[..., None], land, water)
    return np.clip(rgb, 0, 255).astype(np.uint8)


def _plate_rgb(ids: np.ndarray, cont: np.ndarray) -> np.ndarray:
    """Continental plates in warm hues, oceanic ones in cool hues."""
    hue = np.where(cont > 0.5, 20.0 + 50.0 * ids, 185.0 + 70.0 * ids) / 360.0
    sat = np.where(cont > 0.5, 0.55, 0.5)
    val = np.where(cont > 0.5, 0.9, 0.85)
    h6 = hue * 6.0
    k = lambda n: (n + h6) % 6.0
    f = lambda n: val - val * sat * np.clip(np.minimum(k(n), 4.0 - k(n)), 0.0, 1.0)
    return np.stack([f(5.0), f(3.0), f(1.0)], axis=-1) * 255.0


BORDER_COLOURS = {"convergent": (225, 45, 40), "divergent": (40, 205, 235), "transform": (250, 205, 45)}


def _plates_image(w, level, tx, ty, elev, pixel_m) -> np.ndarray:
    key = ("plates", level, tx, ty)
    field = w.map._lru_get(w.map.fields, key)
    p = 2 ** level
    tect = w.layout.tect
    if field is None:
        step = 4
        n = TILE // step + 1
        g = np.arange(n, dtype=np.float64) * step * p
        xk = (tx * TILE * p + g)[None, :] * w.spacing / 1000.0 * np.ones((n, 1))
        zk = -(ty * TILE * p + g)[:, None] * w.spacing / 1000.0 * np.ones((1, n))
        v = tect.plates_view(xk, zk)
        c = (np.arange(TILE, dtype=np.float64) + 0.5) / step
        rr, cc = np.meshgrid(c, c, indexing="ij")
        near = lambda a: ndimage.map_coordinates(a, [rr, cc], order=0, mode="nearest")
        lin = lambda a: ndimage.map_coordinates(a, [rr, cc], order=1, mode="nearest")
        field = {"id": near(v["id"]), "cont": near(v["cont"]), "border": lin(v["border_km"]), "conv": lin(v["conv"])}
        w.map._lru_put(w.map.fields, key, field, 256)
    shade = hillshade(elev, pixel_m, level)
    base = _plate_rgb(field["id"], field["cont"])
    base = base * (0.45 + 0.6 * shade[..., None])
    base = np.where((elev > 0)[..., None], base, base * 0.72 + np.array([10.0, 20.0, 45.0]) * 0.28)
    pixel_km = pixel_m / 1000.0
    conv = field["conv"]
    kind = np.where(conv > 0.2, 0, np.where(conv < -0.2, 1, 2))
    cols = np.array([BORDER_COLOURS["convergent"], BORDER_COLOURS["divergent"], BORDER_COLOURS["transform"]], float)
    belt = np.exp(-(field["border"] / tect.border_w) ** 2) * 0.35 * min(1.0, tect.activity)
    base = _mix(base, cols[kind], belt)
    line = field["border"] < max(2.2 * pixel_km, 0.05)  # sampled every 4 px: the V of the distance is cut
    base[line] = cols[kind][line]

    img = Image.fromarray(np.clip(base, 0, 255).astype(np.uint8))
    draw = ImageDraw.Draw(img)
    x0 = tx * TILE * p * w.spacing / 1000.0
    z1 = -ty * TILE * p * w.spacing / 1000.0
    span = TILE * pixel_km
    pad = 180.0 * pixel_km  # arrows of plates whose centre is in a neighbouring tile
    for c in tect.plate_centres(x0 - pad, x0 + span + pad, z1 - span - pad, z1 + pad):
        cx = (c["x"] - x0) / pixel_km
        cy = (z1 - c["z"]) / pixel_km
        length = 0.3 * c["size"] * np.hypot(c["vx"], c["vz"]) / pixel_km
        if length < 10:
            continue
        length = min(length, 160.0)
        sp = np.hypot(c["vx"], c["vz"])
        dx, dy = c["vx"] / sp, -c["vz"] / sp
        ex, ey = cx + dx * length, cy + dy * length
        for width, colour in ((7, (20, 20, 20)), (3, (255, 255, 255))):
            draw.line([(cx, cy), (ex, ey)], fill=colour, width=width)
        hx, hy = -dy, dx
        head = [(ex + dx * 9, ey + dy * 9), (ex + hx * 7, ey + hy * 7), (ex - hx * 7, ey - hy * 7)]
        draw.polygon(head, fill=(255, 255, 255), outline=(20, 20, 20))
        r = 5
        draw.ellipse([cx - r, cy - r, cx + r, cy + r], fill=(255, 170, 60) if c["cont"] else (90, 160, 255),
                     outline=(20, 20, 20))
    return np.asarray(img)
