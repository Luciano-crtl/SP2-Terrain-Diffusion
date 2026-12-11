"""Hydrology on the coarse map (P7): runoff from the climate, routing, lakes by water balance, discharge.

A long-term equilibrium, not a simulation: where the water runs and pools on average. Every value belongs to one tile
(its core), computed from a fixed window, so it is a function of the world alone. Since 0.11 (P8) the rivers and lakes
of the ground come from the regions (drainage.py), routed on the 240 m ground: this map gives them the runoff, the
evaporation and the large rivers that enter a region, and draws the zoomed-out map.

Per coarse cell (7.68 km x horizontal scale), from the coarse map (maptiles units: mean and p5 elevation, temperature,
its seasonality, rain and its variability):
- potential evaporation PET: Thornthwaite on a sine year (mean temperature +- sqrt(2) x its standard deviation);
- runoff: rain minus the actual evaporation of the Budyko curve in Fu's form, E/P = 1 + PET/P - (1 + (PET/P)^w)^(1/w),
  w from the rock (geology.py classes; permeable rock keeps more water for the plants);
- routing: priority-flood (Barnes et al. 2014) with a small slope across flats, on the mean elevation, from the sea and the
  window's edge; every cell drains to one of its 8 neighbours. (On the low ground of the cells, p5, the rivers went
  through the ridges inside a cell: against the routing on 430 x 307 km of 240 m ground, p5 found 42 % of the rivers over
  200 m3/s and a third of its own were wrong; the mean found 78 %, none wrong.)
- lakes: a depression fills to its spill height when its inflow covers the evaporation of the lake at that height
  (open lake: the rest flows on); otherwise the level sits where inflow = evaporation (closed, salty lake), and a
  closed lake smaller than PLAYA_KM2 dries to a salt flat. The lake's area at a height comes from each cell's spread of
  elevation (normal, from its mean and p5);
- discharge: the runoff accumulated downstream (m3/s, mean annual), through the lakes;
- intermittent rivers: little runoff upstream for the rain's variability and the rock's baseflow; karst: smaller rivers
  on limestone and evaporites sink (dry valleys);
- G: a water level per cell that never rises downstream: the p5 lowered toward the valley floor (FLOOR x (mean - p5)),
  at least the level downstream; lakes at their level, the sea at 0. Only a rough level: it misses the fine valley
  floor by tens to hundreds of metres.

Tiles: a tile's core is UNIT x UNIT coarse cells, rows [UNIT u - HALF, UNIT u + HALF) (so the world's origin sits in
the middle of tile (0, 0) and a new world needs one tile), computed on a window MARGIN cells wider on every side, of
which only the core is kept. Rivers longer than the margin (~740 km) get their discharge from inside the window only.
"""
from __future__ import annotations

import heapq
import json
import shutil
import threading
from collections import OrderedDict
from pathlib import Path

import numpy as np
from scipy import ndimage
from scipy.special import ndtr

from . import geology
from .noise import smoothstep

UNIT = 48                 # cells per tile side (maptiles.UNIT)
HALF = UNIT // 2          # tile (u, v) starts at cell UNIT u - HALF
MARGIN = 2 * UNIT         # cells of context on every side of the core
YEAR_S = 365.25 * 86400.0
CELL_PX = 256             # native px per coarse cell (pipeline.CELL_PX)
EPS = 0.005               # m: slope given to filled flats, per cell step
DEP_MIN = 3.0             # m: shallowest depression that can hold a lake
CUT, CUT_MOST = 15.0, 200.0  # m: the outlet of a depression is cut down by CUT sqrt(m3/s), at most CUT_MOST
SEA_EDGE_KM2 = 5000.0     # the same where it touches the window's edge (it may go on there)
SEA_MIN_KM2 = 20000.0     # a connected area below sea level at least this big is sea (smaller: an inland basin)
PLAYA_KM2 = 4.0           # a closed lake smaller than this dries out (salt flat)
Q_RIVER = 2.0             # m3/s: rivers on the coarse map
Q_KARST = 15.0            # m3/s: smaller rivers sink on soluble rock
FLOOR = 0.1               # G: the valley floor below p5, as a share of (mean - p5)
FILLED = 1.0              # m: a cell filled less than this is a flat, not part of a depression
LAKE_EVAP = 1.25          # open-water evaporation / Thornthwaite PET (Thornthwaite is low over water and in dry air)
SIGMA_MIN = 2.0           # m: spread of the fine elevation in the flattest cell

# Cell kinds (bits)
RIVER, INTERMITTENT, LAKE, SALT, PLAYA, SEA, KARST, LOW, EDGE_END = (1 << k for k in range(9))
NO_BASIN = -(1 << 62)     # the basin of the sea
# Lake kinds (per cell of a depression: the lake it belongs to)
NO_LAKE, OPEN, CLOSED, DRY = 0, 1, 2, 3
LAKE_KINDS = {"open": OPEN, "closed": CLOSED, "playa": DRY}

# D8 neighbours: codes 0..7, north first, clockwise; -1 = no receiver (the sea, a closed lake, the window's edge)
D8 = ((-1, 0), (-1, 1), (0, 1), (1, 1), (1, 0), (1, -1), (0, -1), (-1, -1))
D8_LEN = tuple(float(np.hypot(a, b)) for a, b in D8)


# --- climate -------------------------------------------------------------------------------------------------------

def pet_thornthwaite(t_mean: np.ndarray, t_std: np.ndarray) -> np.ndarray:
    """Annual potential evaporation (mm) by Thornthwaite (12 h days) on a sine year: monthly temperatures
    t_mean + sqrt(2) t_std cos(2 pi (m + 0.5) / 12); above 26.5 C the usual quadratic."""
    t_mean = np.asarray(t_mean, dtype=np.float64)
    amp = np.sqrt(2.0) * np.maximum(np.asarray(t_std, dtype=np.float64), 0.0)
    m = np.cos(2.0 * np.pi * (np.arange(12) + 0.5) / 12.0)
    tm = t_mean[..., None] + amp[..., None] * m
    tp = np.maximum(tm, 0.0)
    heat = np.sum((tp / 5.0) ** 1.514, axis=-1)
    a = 6.75e-7 * heat ** 3 - 7.71e-5 * heat ** 2 + 1.792e-2 * heat + 0.49239
    hi = np.maximum(heat, 1e-6)[..., None]
    mild = 16.0 * (10.0 * tp / hi) ** a[..., None]
    hot = -415.85 + 32.24 * tm - 0.43 * tm * tm
    month = np.where(tm <= 0.0, 0.0, np.where(tm < 26.5, mild, hot))
    return month.sum(axis=-1) * (30.44 / 30.0)


def budyko_runoff(rain: np.ndarray, pet: np.ndarray, omega: np.ndarray) -> np.ndarray:
    """Mean annual runoff (mm) by Fu's form of the Budyko curve."""
    p = np.maximum(np.asarray(rain, dtype=np.float64), 1e-3)
    phi = np.maximum(np.asarray(pet, dtype=np.float64), 0.0) / p
    ratio = 1.0 + phi - (1.0 + phi ** omega) ** (1.0 / omega)
    return p * np.clip(1.0 - ratio, 0.0, 1.0)


def rock_properties(cls: np.ndarray):
    """Fu's w, baseflow index and solubility of rock classes (geology.CLASSES indices)."""
    logk = np.asarray(geology.LOG_PERMEABILITY, dtype=np.float64)[cls]
    p = smoothstep(-15.5, -11.5, logk)
    return 2.2 + 0.8 * p, 0.2 + 0.6 * p, np.asarray(geology.SOLUBLE, dtype=bool)[cls]


# --- routing -------------------------------------------------------------------------------------------------------

def priority_flood(z: np.ndarray, seed: np.ndarray, seed_level: np.ndarray, eps: float = EPS):
    """Filled levels F and D8 receivers (codes, -1 for the seeds) by priority-flood from the seed cells (their level
    seed_level): every other cell drains to the neighbour it was reached from, and F rises by eps x step at least."""
    h, w = z.shape
    F = np.full((h, w), np.inf)
    rcv = np.full((h, w), -1, dtype=np.int8)
    seen = np.zeros((h, w), dtype=bool)
    heap = []
    count = 0
    for i, j in zip(*np.nonzero(seed)):
        F[i, j] = seed_level[i, j]
        seen[i, j] = True
        heap.append((float(F[i, j]), count, int(i), int(j)))
        count += 1
    heapq.heapify(heap)
    zl = z.tolist()
    Fl = F.tolist()
    seenl = seen.tolist()
    rl = rcv.tolist()
    back = [(k + 4) % 8 for k in range(8)]
    while heap:
        f, _, i, j = heapq.heappop(heap)
        for k, (di, dj) in enumerate(D8):
            a, b = i + di, j + dj
            if a < 0 or b < 0 or a >= h or b >= w or seenl[a][b]:
                continue
            seenl[a][b] = True
            fa = max(zl[a][b], f + eps * D8_LEN[k])
            Fl[a][b] = fa
            rl[a][b] = back[k]
            heapq.heappush(heap, (fa, count, a, b))
            count += 1
    return np.array(Fl), np.array(rl, dtype=np.int8)


def receiver_index(rcv: np.ndarray) -> np.ndarray:
    """Flat index of each cell's receiver (-1 where none)."""
    h, w = rcv.shape
    di = np.array([d[0] for d in D8] + [0])[rcv]
    dj = np.array([d[1] for d in D8] + [0])[rcv]
    ii, jj = np.indices((h, w))
    out = (ii + di) * w + (jj + dj)
    return np.where(rcv >= 0, out, -1).ravel()


def lake_id(ci: int, cj: int) -> int:
    """A lake's id: its exit cell, packed in 64 bits (the same in every tile that sees it)."""
    return (int(ci) << 32) | (int(cj) & 0xFFFFFFFF)


def tile_of(ci: int) -> int:
    """The tile index (u or v) whose core holds cell row (or column) ci."""
    return (int(ci) + HALF) // UNIT


def core_start(u: int) -> int:
    return UNIT * int(u) - HALF


def window_of(u: int, v: int) -> tuple[int, int, int, int]:
    """Cells [ci0, ci1) x [cj0, cj1) tile (u, v) is computed from."""
    a, b = core_start(u) - MARGIN, core_start(v) - MARGIN
    n = UNIT + 2 * MARGIN
    return a, a + n, b, b + n


# --- one tile ------------------------------------------------------------------------------------------------------

FIELD_TYPES = {"rcv": np.int8, "kind": np.uint16, "lake": np.int64, "lkind": np.int8, "rock": np.int8, "basin": np.int64}  # else float32


def compute_tile(layout, u: int, v: int, window: np.ndarray) -> dict:
    """The hydrology of tile (u, v), from the 6 coarse channels (mean m, p5 m, temperature C, seasonality bio4,
    rain mm, rain variability %) of its window (window_of), (6, UNIT + 2 MARGIN, UNIT + 2 MARGIN)."""
    mean, p5, temp, tstd, rain, cv = (np.asarray(c, dtype=np.float64) for c in window)
    n = mean.shape[0]
    ci0, _, cj0, _ = window_of(u, v)
    cs = CELL_PX * layout.spacing
    A = cs * cs

    # The sea: large areas below sea level, smaller ones too where they touch the window's edge, the reserved water zones.
    below = mean < 0.0
    lab, nl = ndimage.label(below, structure=np.ones((3, 3)))
    sea_lab = np.zeros(nl + 1, dtype=bool)
    if nl:
        sizes = ndimage.sum(below, lab, index=np.arange(1, nl + 1)) * A / 1e6
        sea_lab[1:] = sizes >= SEA_MIN_KM2
        for k in np.unique(np.concatenate([lab[0], lab[-1], lab[:, 0], lab[:, -1]])):
            sea_lab[k] = k > 0 and sizes[k - 1] >= SEA_EDGE_KM2
    sea = sea_lab[lab]
    if not layout.lake.empty:
        frac_zone, _ = layout.lake.water_fraction(ci0, ci0 + n, cj0, cj0 + n, CELL_PX)
        sea |= frac_zone > 0.3

    # Runoff
    pet = pet_thornthwaite(temp, tstd / 100.0)
    cls = layout.geology.coarse_classes(ci0, ci0 + n, cj0, cj0 + n)
    omega, bfi, soluble = rock_properties(cls)
    P = np.maximum(rain, 0.0)
    runoff = np.where(sea, 0.0, budyko_runoff(P, pet, omega))
    qloc = runoff / 1000.0 * A / YEAR_S

    # Routing
    edge = np.zeros((n, n), dtype=bool)
    edge[0], edge[-1], edge[:, 0], edge[:, -1] = True, True, True, True
    seed = sea | edge
    z = mean.copy()
    F, rcv = priority_flood(z, seed, np.where(sea, 0.0, z))
    ridx = receiver_index(rcv)

    # Depressions: connected filled cells; each drains through its lowest filled cell (its exit).
    filled = (F > z + FILLED) & ~seed
    dlab, nd = ndimage.label(filled, structure=np.ones((3, 3)))
    Ff = F.ravel()
    exits = {}
    regions = []
    if nd:
        objs = ndimage.find_objects(dlab)
        for k in range(1, nd + 1):
            sl = objs[k - 1]
            sub = dlab[sl] == k
            ii, jj = np.nonzero(sub)
            ii = ii + sl[0].start
            jj = jj + sl[1].start
            flat = ii * n + jj
            e = int(flat[np.argmin(Ff[flat])])
            # the water leaves by the valley of the exit cell, and pools on the low ground: both lie under the cells' means
            spill = float(Ff[e] - (mean.flat[e] - p5.flat[e]))
            bottom = float(p5.ravel()[flat].min())
            if spill - bottom < DEP_MIN or spill <= 0.5:
                continue  # a flat, or coastal low ground at sea level
            regions.append({"cells": flat, "exit": e, "spill": spill, "bottom": bottom})
            exits[e] = len(regions) - 1

    # Accumulation, downstream order (F strictly falls along receivers); lakes at their exits.
    sig = np.maximum((mean - p5) / 1.645, SIGMA_MIN).ravel()
    meanf = mean.ravel()
    e_net = np.maximum(LAKE_EVAP * pet - P, 0.0).ravel()  # mm/yr
    seaf = sea.ravel()
    q = qloc.ravel().copy()
    up_area = np.where(seaf, 0.0, A)
    up_ra = (runoff * A).ravel().copy()
    up_cva = (cv * A).ravel().copy()
    up_bq = (bfi * qloc).ravel().copy()
    up_q = qloc.ravel().copy()
    closed_exit = np.zeros(n * n, dtype=bool)
    order = np.argsort(-Ff, kind="stable")
    for idx in order.tolist():
        if seaf[idx]:
            continue
        frac_out = 1.0
        k = exits.get(idx)
        if k is not None:
            reg = regions[k]
            qin = float(q[idx])
            cells = reg["cells"]
            # the river has cut the outlet down, as the ground's hollows are (drainage.incise)
            reg["spill"] = max(reg["spill"] - min(CUT * qin ** 0.5, CUT_MOST), reg["bottom"] + SIGMA_MIN)
            kind, level, qout = _lake_balance(meanf[cells], sig[cells], e_net[cells], A, qin, reg["spill"],
                                              reg["bottom"])
            reg.update(kind=kind, level=level, inflow=qin, outflow=qout)
            if qin > 0:
                frac_out = qout / qin
            q[idx] = qout
            if kind != "open":
                closed_exit[idx] = True
        r = ridx[idx]
        if r < 0:
            continue
        q[r] += q[idx]
        up_area[r] += up_area[idx] * frac_out
        up_ra[r] += up_ra[idx] * frac_out
        up_cva[r] += up_cva[idx] * frac_out
        up_bq[r] += up_bq[idx] * frac_out
        up_q[r] += up_q[idx] * frac_out

    # Lakes onto the cells
    level = np.full(n * n, np.nan)
    frac = np.zeros(n * n)
    lake = np.zeros(n * n, dtype=np.int64)
    lkind = np.zeros(n * n, dtype=np.int8)
    kind = np.zeros(n * n, dtype=np.uint16)
    lakes = []
    for reg in regions:
        cells = reg["cells"]
        e = reg["exit"]
        lid = lake_id(ci0 + e // n, cj0 + e % n)
        fr = ndtr((reg["level"] - meanf[cells]) / sig[cells])
        level[cells] = reg["level"]
        frac[cells] = fr
        lake[cells] = lid
        lkind[cells] = LAKE_KINDS[reg["kind"]]
        bits = {"open": LAKE, "closed": LAKE | SALT, "playa": PLAYA}[reg["kind"]]
        kind[cells[fr >= 0.02]] |= bits
        reg["id"] = lid
        reg["area_km2"] = float((fr * A).sum() / 1e6)

    # G: lowered p5, lakes at their level, the sea at 0; never below what is downstream (upstream from the sea first).
    G = (p5 - FLOOR * (mean - p5)).ravel()
    basin = ~np.isnan(level)
    G[basin] = np.maximum(G[basin], level[basin])
    G[seaf] = 0.0
    for idx in order[::-1].tolist():
        if seaf[idx] or closed_exit[idx]:
            continue
        r = ridx[idx]
        if r >= 0 and G[r] > G[idx]:
            G[idx] = G[r]

    # Kinds
    under = basin & (frac >= 0.5)
    river = (q >= Q_RIVER) & ~seaf & ~under
    mean_runoff = up_ra / np.maximum(up_area, 1.0)
    mean_cv = up_cva / np.maximum(up_area, 1.0)
    mean_bfi = up_bq / np.maximum(up_q, 1e-9)
    threshold = 20.0 * (1.0 + mean_cv / 60.0) * (1.2 - mean_bfi)
    kind[river] |= RIVER
    kind[river & (mean_runoff < threshold)] |= INTERMITTENT
    kind[river & soluble.ravel() & (q < Q_KARST)] |= KARST
    kind[seaf] |= SEA
    kind[(meanf < 0.0) & ~seaf] |= LOW

    # Basins: where every cell's water ends. basin: that cell's id (the coast, a closed lake; with EDGE_END: the window's edge,
    # the next tile knows more); basin_km2: how much land drains there, as far as the window sees.
    end = np.arange(n * n)
    for idx in order[::-1].tolist():
        r = ridx[idx]
        if r >= 0 and not closed_exit[idx] and not seaf[idx] and not seaf[r]:
            end[idx] = end[r]
    km2 = np.bincount(end[~seaf], minlength=n * n) * A / 1e6
    cut_off = (ridx < 0) & ~seaf & ~closed_exit
    basin_id = ((ci0 + end // n) << 32) | ((cj0 + end % n) & 0xFFFFFFFF)
    basin_id[seaf] = NO_BASIN
    kind[cut_off[end] & ~seaf] |= EDGE_END

    # The core
    core = (slice(MARGIN, MARGIN + UNIT), slice(MARGIN, MARGIN + UNIT))

    def cut(a, dtype=np.float32):
        return np.ascontiguousarray(np.asarray(a).reshape(n, n)[core], dtype=dtype)

    tile = {
        "u": u, "v": v,
        "mean": cut(mean), "p5": cut(p5), "G": cut(G), "F": cut(F), "q": cut(q), "level": cut(level),
        "frac": cut(frac), "runoff": cut(runoff), "pet": cut(pet), "rain": cut(P), "temp": cut(temp), "cv": cut(cv),
        "bfi": cut(bfi), "uparea": cut(up_area / 1e6), "rcv": cut(rcv, np.int8), "kind": cut(kind, np.uint16),
        "basin": cut(basin_id, np.int64), "basinKm2": cut(km2[end]),
        "lake": cut(lake, np.int64), "lkind": cut(lkind, np.int8), "rock": cut(cls, np.int8),
    }
    core_set = set()
    for i in range(MARGIN, MARGIN + UNIT):
        core_set.update(range(i * n + MARGIN, i * n + MARGIN + UNIT))
    table = []
    for reg in regions:
        if not np.isin(reg["cells"], list(core_set)).any():
            continue
        e = reg["exit"]
        table.append({"id": reg["id"], "kind": reg["kind"], "level": round(reg["level"], 3),
                      "spill": round(reg["spill"], 3), "bottom": round(reg["bottom"], 3),
                      "areaKm2": round(reg["area_km2"], 3), "inflow": round(reg["inflow"], 4),
                      "outflow": round(reg["outflow"], 4), "exit": [ci0 + e // n, cj0 + e % n],
                      "owner": e in core_set})
    tile["lakes"] = table
    return tile


def _lake_balance(mean, sig, e_net, A, qin, spill, bottom):
    """(kind, level, outflow) of a depression: "open" at the spill height (outflow = inflow - evaporation), else the
    level where evaporation = inflow ("closed"), "playa" when that lake is tiny."""
    def evap(h):
        return float((ndtr((h - mean) / sig) * A * e_net).sum() / 1000.0 / YEAR_S)

    full = evap(spill)
    if qin >= full:
        return "open", spill, qin - full
    lo, hi = bottom - 3.0 * float(sig.max()), spill
    for _ in range(48):
        mid = 0.5 * (lo + hi)
        if evap(mid) > qin:
            hi = mid
        else:
            lo = mid
    area = float((ndtr((lo - mean) / sig) * A).sum() / 1e6)
    return ("playa" if area < PLAYA_KM2 else "closed"), lo, 0.0


# --- store -----------------------------------------------------------------------------------------------------------

class HydroStore:
    """A world's hydrology tiles: memory (LRU) + disk (worlds/<id>/hydro/<settings digest>/h_u_v.npz)."""

    MAX_TILES = 48

    def __init__(self, world_folder: Path, digest: str):
        root = Path(world_folder) / "hydro"
        self.folder = root / digest
        if root.exists():
            for old in root.iterdir():
                if old.is_dir() and old.name != digest:
                    shutil.rmtree(old, ignore_errors=True)
        self.folder.mkdir(parents=True, exist_ok=True)
        self.lock = threading.Lock()
        self.tiles: OrderedDict = OrderedDict()

    def path(self, u: int, v: int) -> Path:
        return self.folder / f"h_{u}_{v}.npz"

    def has(self, u: int, v: int) -> bool:
        with self.lock:
            if (u, v) in self.tiles:
                return True
        return self.path(u, v).exists()

    def tile(self, u: int, v: int) -> dict | None:
        key = (u, v)
        with self.lock:
            t = self.tiles.get(key)
            if t is not None:
                self.tiles.move_to_end(key)
                return t
        p = self.path(u, v)
        if not p.exists():
            return None
        try:
            with np.load(p) as z:
                t = {k: z[k] for k in z.files if k != "lakes"}
                t["lakes"] = json.loads(str(z["lakes"]))
            t["u"], t["v"] = int(t["u"]), int(t["v"])
        except Exception:
            return None
        self._remember(key, t)
        return t

    def put(self, u: int, v: int, tile: dict) -> None:
        arrays = {k: val for k, val in tile.items() if isinstance(val, np.ndarray)}
        tmp = self.path(u, v).with_suffix(".tmp.npz")
        np.savez_compressed(tmp, u=np.int64(u), v=np.int64(v), lakes=np.array(json.dumps(tile["lakes"])), **arrays)
        tmp.replace(self.path(u, v))
        self._remember((u, v), tile)

    def _remember(self, key, t):
        with self.lock:
            self.tiles[key] = t
            self.tiles.move_to_end(key)
            while len(self.tiles) > self.MAX_TILES:
                self.tiles.popitem(last=False)

    def missing(self, ci0: int, ci1: int, cj0: int, cj1: int) -> list[tuple[int, int]]:
        """Tiles (u, v) still to compute for the cells [ci0, ci1) x [cj0, cj1)."""
        out = []
        for u in range(tile_of(ci0), tile_of(ci1 - 1) + 1):
            for v in range(tile_of(cj0), tile_of(cj1 - 1) + 1):
                if not self.has(u, v):
                    out.append((u, v))
        return out

    def cells(self, ci0: int, ci1: int, cj0: int, cj1: int, names=None) -> dict | None:
        """The fields of cells [ci0, ci1) x [cj0, cj1), each from its own tile; None if a tile is missing."""
        h, w = ci1 - ci0, cj1 - cj0
        out = None
        for u in range(tile_of(ci0), tile_of(ci1 - 1) + 1):
            for v in range(tile_of(cj0), tile_of(cj1 - 1) + 1):
                t = self.tile(u, v)
                if t is None:
                    return None
                if out is None:
                    keys = names or [k for k, val in t.items() if isinstance(val, np.ndarray) and val.ndim == 2]
                    out = {k: np.zeros((h, w), dtype=t[k].dtype) for k in keys}
                    out["lakes"] = {}
                su, sv = core_start(u), core_start(v)
                a0, a1 = max(ci0, su), min(ci1, su + UNIT)
                b0, b1 = max(cj0, sv), min(cj1, sv + UNIT)
                for k in out:
                    if k == "lakes":
                        continue
                    out[k][a0 - ci0:a1 - ci0, b0 - cj0:b1 - cj0] = t[k][a0 - su:a1 - su, b0 - sv:b1 - sv]
                for lk in t["lakes"]:
                    if lk["owner"] or lk["id"] not in out["lakes"]:
                        out["lakes"][lk["id"]] = lk
        return out

    def cells_partial(self, ci0: int, ci1: int, cj0: int, cj1: int, names):
        """Like cells, for the map: tiles not computed yet are left at defaults. Returns (fields, have mask, missing
        tiles (u, v))."""
        h, w = ci1 - ci0, cj1 - cj0
        out = {k: (np.full((h, w), np.nan, np.float32) if FIELD_TYPES.get(k, np.float32) == np.float32
                   else np.zeros((h, w), FIELD_TYPES[k])) for k in names}
        have = np.zeros((h, w), dtype=bool)
        missing = []
        for u in range(tile_of(ci0), tile_of(ci1 - 1) + 1):
            for v in range(tile_of(cj0), tile_of(cj1 - 1) + 1):
                t = self.tile(u, v)
                if t is None:
                    missing.append((u, v))
                    continue
                su, sv = core_start(u), core_start(v)
                a0, a1 = max(ci0, su), min(ci1, su + UNIT)
                b0, b1 = max(cj0, sv), min(cj1, sv + UNIT)
                for k in names:
                    out[k][a0 - ci0:a1 - ci0, b0 - cj0:b1 - cj0] = t[k][a0 - su:a1 - su, b0 - sv:b1 - sv]
                have[a0 - ci0:a1 - ci0, b0 - cj0:b1 - cj0] = True
        return out, have, missing

    def lake(self, lid: int, exit_cell) -> dict | None:
        """A lake's record from the tile owning its exit cell (None if that tile is not computed)."""
        t = self.tile(tile_of(exit_cell[0]), tile_of(exit_cell[1]))
        if t is None:
            return None
        for lk in t["lakes"]:
            if lk["id"] == lid:
                return lk
        return None


class GateStore:
    """Where rivers cross block edges, as the first block to need a gate chose it: the neighbour reads it back, so both
    carve the same straight stub (their edge heights differ by millimetres, which could move an argmin). Append-only
    text log in the hydrology folder: `key t level` per line."""

    def __init__(self, folder: Path):
        self.path = Path(folder) / "gates.txt"
        self.lock = threading.Lock()
        self.gates: dict | None = None

    def _load(self):
        self.gates = {}
        try:
            for line in self.path.read_text(encoding="ascii").splitlines():
                parts = line.split()
                if len(parts) == 3:
                    self.gates.setdefault(parts[0], (int(parts[1]), float(parts[2])))
        except FileNotFoundError:
            pass

    def get(self, key: str):
        with self.lock:
            if self.gates is None:
                self._load()
            return self.gates.get(key)

    def put(self, key: str, t: int, level: float):
        """Stores a gate unless one is there already; returns the stored one."""
        with self.lock:
            if self.gates is None:
                self._load()
            if key in self.gates:
                return self.gates[key]
            self.gates[key] = (int(t), float(level))
            with open(self.path, "a", encoding="ascii") as f:
                f.write(f"{key} {int(t)} {float(level)!r}\n")
            return self.gates[key]
