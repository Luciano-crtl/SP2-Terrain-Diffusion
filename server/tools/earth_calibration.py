"""Calibrates the tectonic conditioning (sp2td/tectonics.py) against the real Earth.

Measures, on Earth and on our synthetic plates, the same statistics at the scale the coarse model was trained on:

- elevation profiles across plate borders by kind (continental collision, subduction under a continent, ocean-ocean
  subduction / island arcs, mid-ocean ridges, continental rifts, transforms), as a function of the signed distance to
  the border (positive = overriding side where the border has one);
- ocean depth against the distance to the nearest spreading ridge (the age-depth curve);
- the elevation distribution of continental and oceanic plate interiors, the land fraction, the share of border
  length by kind and the convergence rates.

Earth data (server/data/earth, not in git):
    ETOPO_2022_v1_60s_N90W180_bed.tif   NOAA NCEI ETOPO 2022, 60 arc-second bedrock elevation
    PB2002_steps.dat.txt                 Bird (2003) plate boundary model: 5819 steps with kind and relative velocity
    crust1/CNtype1-1.txt                 CRUST1.0 crustal types (Laske et al. 2013), 1 x 1 degree

Scale: the 30 m model's coarse cells are 9 ETOPO 30" pixels (configs/diffusion_coarse/diffusion_coarse_30m.cfg,
tile_px=9), ~8.34 km of Earth, while a coarse cell of ours is 256 x 30 m = 7.68 km (x horizontal scale). So one Earth
km is 0.921 game km at horizontal scale 1: Earth distances are compared after that conversion. Elevations are cell
means in the signed-sqrt domain (as the model's conditioning channel 0), turned back to metres.

    server\\.venv\\Scripts\\python.exe -I server\\tools\\earth_calibration.py earth     (once: ~2 min, writes calib/earth.npz)
    server\\.venv\\Scripts\\python.exe -I server\\tools\\earth_calibration.py ours      (our plates with default settings)
    server\\.venv\\Scripts\\python.exe -I server\\tools\\earth_calibration.py compare   (plots + numbers)
"""
from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path
from types import SimpleNamespace

import numpy as np

SERVER = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(SERVER))

DATA = SERVER / "data" / "earth"
OUT = DATA / "calib"
R_EARTH = 6371.0
EARTH_CELL_KM = 9 * (2 * np.pi * R_EARTH / 360.0 / 120.0)  # 9 pixels of 30 arc-seconds at the equator
GAME_CELL_KM = 256 * 0.030
EARTH_TO_GAME = GAME_CELL_KM / EARTH_CELL_KM  # game km per Earth km at horizontal scale 1

BIN_KM = 10.0
MAX_KM = 1500.0
EDGES = np.arange(-MAX_KM, MAX_KM + BIN_KM, BIN_KM)
RIDGE_EDGES = np.arange(0.0, 4000.0 + 25.0, 25.0)
MIN_BIN = 60  # samples a distance bin needs for its median to be drawn (fewer: a plate or two, not a profile)
SIZE_Q = (0.05, 0.1, 0.25, 0.5, 0.75, 0.9)
CATEGORIES = ("collision", "sub_cont", "sub_ocean", "ocb", "ridge", "rift", "otf", "ctf")
OCEANIC_CRUST = {"A0", "A1", "B-", "V1", "Y3"}


# --- helpers -------------------------------------------------------------------------------------------------------

def to_xyz(lat, lon):
    la = np.radians(lat)
    lo = np.radians(lon)
    return np.stack([np.cos(la) * np.cos(lo), np.cos(la) * np.sin(lo), np.sin(la)], axis=-1)


def earth_plate_areas() -> np.ndarray:
    """Areas (km2) of the 52 PB2002 plates, from their outlines (spherical polygons)."""
    plates, cur, pts = [], None, []
    for line in (DATA / "PB2002_plates.dig.txt").read_text().splitlines():
        line = line.strip()
        if not line:
            continue
        if line.startswith("***"):
            plates.append(np.array(pts))
            cur, pts = None, []
        elif cur is None:
            cur = line
        else:
            lo, la = line.split(",")
            pts.append((float(lo), float(la)))
    out = []
    for poly in plates:
        lam = np.radians(poly[:, 0])
        phi = np.radians(poly[:, 1])
        dl = (np.diff(lam) + np.pi) % (2 * np.pi) - np.pi
        a = np.sum(dl * (np.sin(phi[:-1]) + np.sin(phi[1:])) / 2.0)
        wind = np.sum(dl)
        if abs(wind) > np.pi:  # around a pole
            a -= np.sign(wind) * 2.0 * np.pi * (1.0 if np.mean(phi) > 0 else -1.0)
        a = abs(a) % (4 * np.pi)
        out.append(min(a, 4 * np.pi - a) * R_EARTH ** 2)
    return np.array(out)


def size_quantiles(areas: np.ndarray) -> np.ndarray:
    """Area-weighted quantiles of the plates' sqrt(area) (km): the size of the plate a random point is on."""
    sizes = np.sqrt(areas)
    o = np.argsort(sizes)
    w = np.cumsum(areas[o]) / areas.sum()
    return np.array([sizes[o][min(np.searchsorted(w, q), sizes.size - 1)] for q in SIZE_Q])


def binned(dist, value, edges):
    """Median, quartiles and count of value per distance bin."""
    idx = np.digitize(dist, edges) - 1
    n = len(edges) - 1
    ok = (idx >= 0) & (idx < n) & np.isfinite(value)
    idx, value = idx[ok], value[ok]
    order = np.argsort(idx, kind="stable")
    idx, value = idx[order], value[order]
    starts = np.searchsorted(idx, np.arange(n))
    ends = np.searchsorted(idx, np.arange(n), side="right")
    out = np.full((4, n), np.nan)
    for b in range(n):
        v = value[starts[b]:ends[b]]
        out[3, b] = v.size
        if v.size >= MIN_BIN:
            out[0, b], out[1, b], out[2, b] = np.percentile(v, [50, 25, 75])
    return out


# --- Earth ---------------------------------------------------------------------------------------------------------

def earth_grid(block: int = 4, lat_max: float = 60.0):
    """ETOPO bed, block means of the signed sqrt over block x block 60" pixels (4' = 7.4 km), |lat| <= lat_max."""
    import rasterio

    path = DATA / "ETOPO_2022_v1_60s_N90W180_bed.tif"
    with rasterio.open(path) as src:
        res = src.res[1]
        r0 = int(round((src.bounds.top - lat_max) / res))
        r1 = int(round((src.bounds.top + lat_max) / res))
        rows = []
        step = block * 150
        for a in range(r0, r1, step):
            b = min(a + step, r1)
            win = rasterio.windows.Window(0, a, src.width, b - a)
            e = src.read(1, window=win).astype(np.float32)
            s = np.sign(e) * np.sqrt(np.abs(e))
            h, w = s.shape[0] // block * block, s.shape[1] // block * block
            m = s[:h, :w].reshape(h // block, block, w // block, block).mean(axis=(1, 3))
            rows.append(m)
        m = np.concatenate(rows)
        top = src.bounds.top - r0 * res
    elev = np.sign(m) * m * m
    d = block * res
    lat = top - (np.arange(elev.shape[0]) + 0.5) * d
    lon = -180.0 + (np.arange(elev.shape[1]) + 0.5) * d
    return elev, lat, lon


def crust_grid():
    codes = (DATA / "crust1" / "CNtype1-1.txt").read_text().split()
    codes = np.array(codes).reshape(180, 360)
    return np.isin(codes, list(OCEANIC_CRUST)) == False  # noqa: E712  continental (shelves and slopes included)


def crust_at(cont, lat, lon):
    i = np.clip(np.floor(90.0 - lat).astype(int), 0, 179)
    j = np.clip(np.floor(lon + 180.0).astype(int), 0, 359)
    return cont[i, j]


def read_steps():
    steps = []
    for line in (DATA / "PB2002_steps.dat.txt").read_text().splitlines():
        t = line.split()
        if len(t) < 15:
            continue
        name = t[1].lstrip(":")
        kind = t[14].strip(":*")
        steps.append({
            "name": name, "lon1": float(t[2]), "lat1": float(t[3]), "lon2": float(t[4]), "lat2": float(t[5]),
            "length": float(t[6]), "div": float(t[10]), "rl": float(t[11]), "kind": kind,
            "orogen": "*" in t[14],
        })
    return steps


def densify(steps, spacing_km=3.0):
    pts, tang, owner = [], [], []
    for k, s in enumerate(steps):
        a = to_xyz(s["lat1"], s["lon1"])
        b = to_xyz(s["lat2"], s["lon2"])
        n = max(2, int(np.ceil(s["length"] / spacing_km)) + 1)
        t = np.linspace(0.0, 1.0, n)[:, None]
        p = a[None] * (1 - t) + b[None] * t
        p /= np.linalg.norm(p, axis=1, keepdims=True)
        d = b - a
        d = d - (d @ ((a + b) / 2)) * (a + b) / 2
        d /= max(np.linalg.norm(d), 1e-12)
        pts.append(p)
        tang.append(np.repeat(d[None], n, axis=0))
        owner.append(np.full(n, k))
    return np.concatenate(pts), np.concatenate(tang), np.concatenate(owner)


def step_categories(steps, cont):
    """Category per step, and the sign that makes the overriding side positive (+1: left plate overrides)."""
    cats, sign = [], []
    for s in steps:
        name, kind = s["name"], s["kind"]
        sep = name[2] if len(name) >= 5 else "-"
        # PB2002: the first plate is on the left of the digitising direction; "/" = the right plate goes down,
        # "\" = the left plate goes down.
        sg = 1 if sep == "/" else (-1 if sep == "\\" else 0)
        if kind == "SUB":
            lat = 0.5 * (s["lat1"] + s["lat2"])
            lon = 0.5 * (s["lon1"] + s["lon2"])
            a = to_xyz(s["lat1"], s["lon1"])
            b = to_xyz(s["lat2"], s["lon2"])
            mid = (a + b) / np.linalg.norm(a + b)
            left = np.cross(mid, (b - a) / max(np.linalg.norm(b - a), 1e-12))
            over_dir = left * (sg if sg != 0 else 1)
            votes = []
            for dist in (150.0, 300.0):
                q = mid + over_dir * dist / R_EARTH
                q /= np.linalg.norm(q)
                qlat = np.degrees(np.arcsin(q[2]))
                qlon = np.degrees(np.arctan2(q[1], q[0]))
                votes.append(crust_at(cont, np.array([qlat]), np.array([qlon]))[0])
            cats.append("sub_cont" if np.mean(votes) >= 0.5 else "sub_ocean")
        else:
            cats.append({"CCB": "collision", "OCB": "ocb", "OSR": "ridge", "CRB": "rift", "OTF": "otf",
                         "CTF": "ctf"}.get(kind, "other"))
        sign.append(sg)
    return np.array(cats), np.array(sign)


def classify(flat_lat, flat_lon, flat_e, cont_grid):
    """Each cell's nearest PB2002 border: its category, the distance (Earth km), signed for convergent borders (> 0
    on the overriding side), and the crust under the cell."""
    from scipy.spatial import cKDTree

    steps = read_steps()
    cats, polarity = step_categories(steps, cont_grid)
    pts, tang, owner = densify(steps)
    tree = cKDTree(pts)
    xyz = to_xyz(flat_lat, flat_lon)
    t0 = time.perf_counter()
    chord, near = tree.query(xyz, workers=-1)
    dist = 2.0 * R_EARTH * np.arcsin(np.clip(chord / 2.0, 0, 1))
    print(f"{xyz.shape[0]} cells matched to {pts.shape[0]} border points in {time.perf_counter() - t0:.0f}s")
    k = owner[near]
    left = np.einsum("ij,ij->i", xyz - pts[near], np.cross(pts[near], tang[near])) > 0
    side = np.where(left, 1.0, -1.0)
    pol = polarity[k].astype(np.float64)
    cat = cats[k]
    # Convergent borders without a polarity in PB2002 (all continental collisions, most oceanic convergent ones):
    # the upper side is the one that stands higher 50-500 km from the border.
    band = (dist > 50.0) & (dist < 500.0)
    up = np.bincount(k[band & left], flat_e[band & left], minlength=len(steps)) /         np.maximum(np.bincount(k[band & left], minlength=len(steps)), 1)
    down = np.bincount(k[band & ~left], flat_e[band & ~left], minlength=len(steps)) /         np.maximum(np.bincount(k[band & ~left], minlength=len(steps)), 1)
    guess = np.where(up >= down, 1.0, -1.0)
    pol = np.where((pol == 0) & np.isin(cat, ["collision", "ocb"]), guess[k], pol)
    signed = np.where(pol != 0, side * pol, side) * dist
    return SimpleNamespace(steps=steps, cats=cats, pts=pts, owner=owner, xyz=xyz, dist=dist, cat=cat, signed=signed,
                           cont=crust_at(cont_grid, flat_lat, flat_lon))


def run_earth(args):
    from scipy.spatial import cKDTree

    OUT.mkdir(parents=True, exist_ok=True)
    t0 = time.perf_counter()
    elev, lat, lon = earth_grid()
    print(f"ETOPO cells {elev.shape} ({EARTH_CELL_KM:.2f} km model cell, 4' grid) in {time.perf_counter() - t0:.0f}s")
    cont_grid = crust_grid()
    LAT, LON = np.meshgrid(lat, lon, indexing="ij")
    flat_lat, flat_lon, flat_e = LAT.ravel(), LON.ravel(), elev.ravel()
    c = classify(flat_lat, flat_lon, flat_e, cont_grid)
    steps, cats, pts, owner, xyz = c.steps, c.cats, c.pts, c.owner, c.xyz
    dist, cat, signed, cell_cont = c.dist, c.cat, c.signed, c.cont

    res = {"earth_cell_km": EARTH_CELL_KM, "edges": EDGES, "ridge_edges": RIDGE_EDGES}
    for c in CATEGORIES:
        sel = cat == c
        d = signed[sel] if c in ("collision", "sub_cont", "sub_ocean", "ocb") else np.abs(signed[sel])
        res["profile_" + c] = binned(d, flat_e[sel], EDGES)
        conv = np.array([-s["div"] for s, cc in zip(steps, cats) if cc == c])
        lens = np.array([s["length"] for s, cc in zip(steps, cats) if cc == c])
        shear = np.array([abs(s["rl"]) for s, cc in zip(steps, cats) if cc == c])
        res["length_" + c] = lens.sum()
        res["conv_" + c] = np.percentile(conv, [10, 50, 90]) if conv.size else np.full(3, np.nan)
        res["shear_" + c] = np.percentile(shear, [10, 50, 90]) if shear.size else np.full(3, np.nan)

    # Ocean depth against the distance to the nearest spreading ridge, on oceanic crust.
    ridge_pts = pts[np.isin(owner, np.nonzero(cats == "ridge")[0])]
    rch, _ = cKDTree(ridge_pts).query(xyz[~cell_cont], workers=-1)
    rdist = 2.0 * R_EARTH * np.arcsin(np.clip(rch / 2.0, 0, 1))
    res["ridge_age_depth"] = binned(rdist, flat_e[~cell_cont], RIDGE_EDGES)

    # Plate interiors (farther than 400 km from any border).
    far = dist > 400.0
    q = [1, 5, 10, 25, 50, 75, 90, 95, 99]
    res["interior_cont"] = np.percentile(flat_e[far & cell_cont], q)
    res["interior_ocean"] = np.percentile(flat_e[far & ~cell_cont], q)
    res["land_fraction"] = float(np.mean(flat_e > 0))
    res["cont_fraction"] = float(np.mean(cell_cont))
    res["land_on_cont"] = float(np.mean(flat_e[cell_cont] > 0))
    res["percentiles"] = np.array(q)
    res["all"] = np.percentile(flat_e, q)
    res["shelf_on_cont"] = float(np.mean((flat_e[cell_cont] < 0) & (flat_e[cell_cont] > -300)))
    np.savez(OUT / "earth.npz", **res)
    print("wrote", OUT / "earth.npz")
    summary(res, "Earth")


# --- relief (the coarse model's second channel) ----------------------------------------------------------------------

# The coarse model's channel 1 is mean - p5 of a cell (signed-sqrt elevation, 5% quantile over the cell's ETOPO pixels):
# how far its low ground sits below its mean, i.e. how rugged it is. These tables give, on the Earth, its median by
# elevation (base) and by the kind of the nearest plate border and the distance to it (Earth km, signed > 0 on the
# overriding side for convergent borders); farther than the last edge counts as "far".
RELIEF_ELEV = np.array([-7000, -5000, -4000, -3000, -2000, -1000, -200, 0, 150, 400, 800, 1500, 2500, 4000, 9000.0])
RELIEF_SIGNED = np.array([-800, -400, -200, -100, -40, 0, 40, 100, 200, 400, 800.0])
RELIEF_ABS = np.array([0, 40, 100, 200, 400, 800.0])
RELIEF_FAR = np.array([800, 30000.0])
RELIEF_GROUPS = {"collision": RELIEF_SIGNED, "sub_cont": RELIEF_SIGNED, "sub_ocean": RELIEF_SIGNED, "ridge": RELIEF_ABS,
                 "rift": RELIEF_ABS, "otf": RELIEF_ABS, "ctf": RELIEF_ABS, "far": RELIEF_FAR}
RELIEF_MIN = 30  # cells a table entry needs (fewer: no entry, the base is used)
RELIEF_SHRINK = 400  # an entry's log ratio counts n / (n + this): a few hundred cells are one mountain range
RELIEF_CLIP = 1.4  # log ratios are kept within +-this (x0.25 .. x4)
RELIEF_TABLE = SERVER / "sp2td" / "relief_table.json"


def earth_relief_cells(rows: int = 4, lat_max: float = 60.0):
    """ETOPO 60" cells of rows x ~rows pixels (wider toward the poles, ~7.4 km square like the training's 9 x 30"):
    latitude, longitude, mean and mean - p5 of the signed sqrt, as the coarse model's training data."""
    import rasterio

    path = DATA / "ETOPO_2022_v1_60s_N90W180_bed.tif"
    out = {"lat": [], "lon": [], "mean": [], "r": []}
    with rasterio.open(path) as src:
        res = src.res[1]
        r0 = int(round((src.bounds.top - lat_max) / res))
        r1 = int(round((src.bounds.top + lat_max) / res))
        step = rows * 150
        for a in range(r0, r1, step):
            b = min(a + step, r1)
            e = src.read(1, window=rasterio.windows.Window(0, a, src.width, b - a)).astype(np.float32)
            s = np.sign(e) * np.sqrt(np.abs(e))
            for i in range(0, s.shape[0] - rows + 1, rows):
                lat = src.bounds.top - (a + i + rows / 2) * res
                w = max(1, int(round(rows / np.cos(np.radians(lat)))))
                n = s.shape[1] // w
                x = s[i:i + rows, :n * w].reshape(rows, n, w).transpose(1, 0, 2).reshape(n, rows * w)
                m = x.mean(axis=1)
                out["lat"].append(np.full(n, lat))
                out["lon"].append(-180.0 + (np.arange(n) + 0.5) * w * res)
                out["mean"].append(m)
                out["r"].append(m - np.quantile(x, 0.05, axis=1))
    return {k: np.concatenate(v) for k, v in out.items()}


def relief_group(cat, signed, dist):
    """Table group and distance of each cell (the categories of the plate profiles, "far" past the last edge)."""
    g = np.where(cat == "ocb", "sub_ocean", cat).astype(object)
    g[~np.isin(g, list(RELIEF_GROUPS))] = "far"
    d = np.where(np.isin(g, ["collision", "sub_cont", "sub_ocean"]), signed, np.abs(signed))
    g[dist > RELIEF_SIGNED[-1]] = "far"
    d = np.where(g == "far", np.maximum(dist, RELIEF_FAR[0]), d)
    return g, d


def run_relief(args):
    t0 = time.perf_counter()
    c = earth_relief_cells()
    elev = np.sign(c["mean"]) * c["mean"] ** 2
    r = c["r"]
    print(f"{r.size} ETOPO cells in {time.perf_counter() - t0:.0f}s; mean - p5 (sqrt m): mean {r.mean():.3f} "
          f"std {r.std():.3f} (the model's training: 2.226 / 3.098)")
    cl = classify(c["lat"], c["lon"], elev, crust_grid())
    g, d = relief_group(cl.cat, cl.signed, cl.dist)
    ne = RELIEF_ELEV.size - 1
    ei = np.clip(np.digitize(elev, RELIEF_ELEV) - 1, 0, ne - 1)
    base = np.array([np.median(r[ei == j]) if (ei == j).sum() >= RELIEF_MIN else np.nan for j in range(ne)])
    tables = {}
    pred = base[ei].copy()
    for name, edges in RELIEF_GROUPS.items():
        nd = edges.size - 1
        sel = g == name
        di = np.digitize(d, edges) - 1
        tab = np.full((nd, ne), np.nan)
        cnt = np.zeros((nd, ne), dtype=np.int64)
        for a in range(nd):
            for j in range(ne):
                m = sel & (di == a) & (ei == j)
                cnt[a, j] = m.sum()
                if cnt[a, j] >= RELIEF_MIN:
                    tab[a, j] = np.median(r[m])
                    pred[m] = tab[a, j]
        tables[name] = (tab, cnt)
    lr = np.log(r + 0.05)
    mad_base = np.median(np.abs(lr - np.log(base[ei] + 0.05)))
    mad_tab = np.median(np.abs(lr - np.log(pred + 0.05)))
    print(f"median |log error| of mean - p5: by elevation only {mad_base:.3f}, by elevation and border {mad_tab:.3f}")
    centres = ["%g..%g" % (RELIEF_ELEV[j], RELIEF_ELEV[j + 1]) for j in range(ne)]
    print("elevation bins:", " | ".join(centres))
    print("base         :", " ".join(f"{x:5.2f}" for x in base))
    ratios = {}
    for name, edges in RELIEF_GROUPS.items():
        tab, cnt = tables[name]
        lrat = np.log(tab / base[None]) * cnt / (cnt + RELIEF_SHRINK)
        ratios[name] = np.clip(np.nan_to_num(lrat, nan=0.0), -RELIEF_CLIP, RELIEF_CLIP)
        for a in range(edges.size - 1):
            row = np.where(np.isfinite(tab[a]), np.exp(ratios[name][a]), np.nan)
            if np.isfinite(row).any():
                print(f"{name:9s}{edges[a]:5.0f}..{edges[a + 1]:<5.0f}" + " ".join(
                    "  -  " if not np.isfinite(x) else f"{x:5.2f}" for x in row))
    out = {
        "about": "Earth (ETOPO 2022 60-arc-second bed, |lat| <= 60, PB2002 borders): log of (median mean - p5 of a "
                 "cell's signed-sqrt elevation, by the nearest border's kind and distance in Earth km, and elevation) "
                 "over (the same by elevation only); shrunk toward 0 by the cell count, clipped. Rows = distance "
                 "bins, columns = elevation bins. Made by tools/earth_calibration.py relief.",
        "elev_edges": RELIEF_ELEV.tolist(),
        "groups": {name: {"edges": edges.tolist(), "signed": bool(edges[0] < 0),
                          "log_ratio": np.round(ratios[name], 4).tolist()}
                   for name, edges in RELIEF_GROUPS.items()},
    }
    RELIEF_TABLE.write_text(json.dumps(out, indent=1), encoding="utf-8")
    print("wrote", RELIEF_TABLE)


# --- climate (the model's climate channels against the geography) --------------------------------------------------

# The model's climate channels come from WorldClim 2.1 at 10' (the same files the pipeline downloaded into the pinned
# clone): sea-level temperature (bio1 plus the model's lapse rate), temperature seasonality (bio4), annual rain (bio12)
# and its coefficient of variation (bio15). Here, on land within 60 degrees of the equator (as in the training), each is
# compared with the median of its 5-degree latitude band, by the distance to the coast and the land fetch upwind (the
# Earth's prevailing winds: from the east below 30 degrees, from the west from 30 to 60), on cells with no high ground
# upwind (rain shadows are a separate rule of ours). Also kept: the latitude bands' medians and spreads.
WC = SERVER / "third_party" / "terrain-diffusion" / "data" / "global"
CLIMATE_TABLE = SERVER / "sp2td" / "climate_table.json"
CLIM_COAST = np.array([0, 50, 150, 400, 1000, 6000.0])
CLIM_FETCH = np.array([0, 100, 300, 800, 2000, 10000.0])
CLIM_VARS = ("temp", "seasonality", "rain", "rain_cv")  # temp additive (degrees C), the others as log ratios
CLIM_MIN = 200
CLIM_SHRINK = 2000


def run_climate(args):
    import rasterio
    from scipy.ndimage import maximum_filter1d
    from scipy.spatial import cKDTree

    def read(name):
        with rasterio.open(WC / name) as src:
            a = src.read(1).astype(np.float64)
        a[(a < -1e4) | ~np.isfinite(a)] = np.nan
        return a

    t1, t4, t12, t15 = (read(f"wc2.1_10m_bio_{i}.tif") for i in (1, 4, 12, 15))
    elev = read("etopo_10m.tif")
    nrow, ncol = t1.shape
    res = 180.0 / nrow
    lat = 90.0 - (np.arange(nrow) + 0.5) * res
    lon = -180.0 + (np.arange(ncol) + 0.5) * res
    land = np.isfinite(t1) & np.isfinite(t12)
    water = ~land & (np.nan_to_num(elev, nan=-1.0) < 0.0)
    # Sea-level temperature, as the model's stats make it.
    lapse = np.clip(-6.5 + 0.0015 * np.nan_to_num(t12), -9.8, -4.0) / 1000.0
    t0 = t1 - lapse * np.maximum(0.0, np.nan_to_num(elev))

    # Distance to the coast (km): nearest water cell next to land.
    LAT, LON = np.meshgrid(lat, lon, indexing="ij")
    near_land = maximum_filter1d(maximum_filter1d(land.astype(np.uint8), 3, axis=0), 3, axis=1, mode="wrap") > 0
    shore = water & near_land
    tree = cKDTree(to_xyz(LAT[shore], LON[shore]))
    rows = np.nonzero(np.abs(lat) <= 60.0)[0]
    sel = land[rows]
    li, lj = np.nonzero(sel)
    li = rows[li]
    chord, _ = tree.query(to_xyz(lat[li], lon[lj]), workers=-1)
    coast = 2.0 * R_EARTH * np.arcsin(np.clip(chord / 2.0, 0, 1))

    # Land fetch upwind (km) and the highest ground upwind within that fetch (up to 1500 km), row by row (wrapping).
    fetch = np.empty(li.size)
    barrier = np.empty(li.size)
    cell_km = res * np.pi / 180.0 * R_EARTH * np.cos(np.radians(lat))
    order = np.argsort(li, kind="stable")
    li_s, lj_s = li[order], lj[order]
    starts = np.searchsorted(li_s, rows)
    ends = np.searchsorted(li_s, rows, side="right")
    e0 = np.nan_to_num(elev, nan=0.0)
    for r, a, b in zip(rows, starts, ends):
        if a == b:
            continue
        east = abs(lat[r]) < 30.0  # trade winds come from the east, westerlies from the west
        wet = water[r] | ~land[r]
        idx = np.arange(ncol)
        wi = np.nonzero(wet)[0]
        js = lj_s[a:b]
        if wi.size == 0:
            steps = np.full(js.size, ncol)
        elif east:
            ext = np.concatenate([wi, wi + ncol])
            nxt = ext[np.searchsorted(ext, js)]
            steps = nxt - js
        else:
            ext = np.concatenate([wi - ncol, wi])
            prv = ext[np.searchsorted(ext, js, side="right") - 1]
            steps = js - prv
        km = steps * cell_km[r]
        k = int(min(ncol - 1, max(1, round(1500.0 / max(cell_km[r], 1e-6)))))
        row = np.concatenate([e0[r], e0[r], e0[r]])
        if east:  # the max over the next k cells to the east
            mx = maximum_filter1d(row, k, origin=-(k // 2))[ncol:2 * ncol]
        else:
            mx = maximum_filter1d(row, k, origin=(k - 1) // 2)[ncol:2 * ncol]
        fetch[order[a:b]] = km
        barrier[order[a:b]] = mx[js] - e0[r, js]

    vals = {"temp": t0[li, lj], "seasonality": t4[li, lj], "rain": t12[li, lj], "rain_cv": t15[li, lj]}
    ok = np.all([np.isfinite(v) for v in vals.values()], axis=0) & (vals["seasonality"] > 0) & (vals["rain"] > 0) \
        & (vals["rain_cv"] > 0)
    vals = {k: v[ok] for k, v in vals.items()}
    alat, coast, fetch, barrier = np.abs(lat[li[ok]]), coast[ok], fetch[ok], barrier[ok]
    band = np.minimum((alat // 5).astype(int), 11)
    print(f"{alat.size} land cells within 60 degrees; coast distance p50/p90 {np.percentile(coast, 50):.0f}/"
          f"{np.percentile(coast, 90):.0f} km, fetch p50/p90 {np.percentile(fetch, 50):.0f}/{np.percentile(fetch, 90):.0f} km")
    out = {"about": "WorldClim 2.1 10' on land within 60 degrees (bio1 at sea level by the model's lapse rate, bio4, "
                    "bio12, bio15): per 5-degree latitude band, medians and quartiles; and the median departure from "
                    "the band median (temp: degrees C; others: log ratio) by distance to the coast (km) and land fetch "
                    "upwind (km), on cells with less than 800 m of higher ground upwind; shrunk by n/(n+2000). "
                    "Made by tools/earth_calibration.py climate.",
           "coast_edges": CLIM_COAST.tolist(), "fetch_edges": CLIM_FETCH.tolist(), "bands_deg": 5, "vars": {}}
    stats = json.loads((WC / "synthetic_map_stats.json").read_text(encoding="utf-8"))
    out["a_temp_std"], out["b_temp_std"] = float(stats["a_temp_std"]), float(stats["b_temp_std"])  # the model's fit
    open_air = barrier < 800.0
    ci = np.clip(np.digitize(coast, CLIM_COAST) - 1, 0, CLIM_COAST.size - 2)
    fi = np.clip(np.digitize(fetch, CLIM_FETCH) - 1, 0, CLIM_FETCH.size - 2)
    # Interpolation nodes: the median distance inside each bin.
    out["coast_nodes"] = [round(float(np.median(coast[open_air & (ci == a)])), 1) for a in range(CLIM_COAST.size - 1)]
    out["fetch_nodes"] = [round(float(np.median(fetch[open_air & (fi == b)])), 1) for b in range(CLIM_FETCH.size - 1)]
    # The distribution the model's climate noise follows (the population of its quantile maps: land within 60 degrees),
    # to read a noise value as so many interquartile ranges from the median.
    resid = t4[li[ok], lj[ok]] - (out["a_temp_std"] * t1[li[ok], lj[ok]] + out["b_temp_std"])
    raw = {"temp": vals["temp"], "seasonality_residual": resid, "rain": np.log(np.maximum(vals["rain"], 1.0)),
           "rain_cv": np.log(np.maximum(vals["rain_cv"], 1.0))}
    out["raw"] = {k: {"median": round(float(np.median(v)), 4),
                      "iqr": round(float(np.percentile(v, 75) - np.percentile(v, 25)), 4)} for k, v in raw.items()}
    print("nodes: coast", out["coast_nodes"], "fetch", out["fetch_nodes"])
    print("raw:", out["raw"])
    for name in CLIM_VARS:
        v = vals[name] if name == "temp" else np.log(vals[name])
        med = np.array([np.median(v[band == b]) for b in range(12)])
        q25 = np.array([np.percentile(v[band == b], 25) for b in range(12)])
        q75 = np.array([np.percentile(v[band == b], 75) for b in range(12)])
        dev = v - med[band]
        tab = np.zeros((CLIM_COAST.size - 1, CLIM_FETCH.size - 1))
        cnt = np.zeros_like(tab, dtype=np.int64)
        for a in range(tab.shape[0]):
            for b in range(tab.shape[1]):
                m = open_air & (ci == a) & (fi == b)
                cnt[a, b] = m.sum()
                if cnt[a, b] >= CLIM_MIN:
                    tab[a, b] = np.median(dev[m]) * cnt[a, b] / (cnt[a, b] + CLIM_SHRINK)
        for a in range(tab.shape[0]):  # combinations that do not occur (a fetch shorter than the coast distance): the
            good = np.nonzero(cnt[a] >= CLIM_MIN)[0]  # nearest one that does, in the same row
            for b in range(tab.shape[1]):
                if cnt[a, b] < CLIM_MIN and good.size:
                    tab[a, b] = tab[a, good[np.argmin(np.abs(good - b) - 0.1 * (good > b))]]
        g = np.median(v)
        out["vars"][name] = {"log": name != "temp", "global_median": round(float(g), 4),
                             "global_iqr": round(float(np.percentile(v, 75) - np.percentile(v, 25)), 4),
                             "band_median": np.round(med, 4).tolist(), "band_iqr": np.round(q75 - q25, 4).tolist(),
                             "coast_fetch": np.round(tab, 4).tolist()}
        unit = "C" if name == "temp" else "x"
        print(f"\n{name}: global median {np.exp(g) if name != 'temp' else g:.2f}; by latitude band (0-5 ... 55-60):")
        print("  " + " ".join(f"{(np.exp(x) if name != 'temp' else x):6.1f}" for x in med))
        print(f"  departure ({unit}) by coast distance (rows) and upwind land fetch (columns {CLIM_FETCH.tolist()}):")
        for a in range(tab.shape[0]):
            print(f"  {CLIM_COAST[a]:5.0f}-{CLIM_COAST[a + 1]:<5.0f}" + " ".join(
                f"{(tab[a, b] if name == 'temp' else np.exp(tab[a, b])):6.2f}({cnt[a, b] // 1000:3d}k)"
                for b in range(tab.shape[1])))
    CLIMATE_TABLE.write_text(json.dumps(out, indent=1), encoding="utf-8")
    print("wrote", CLIMATE_TABLE)


# --- ours ----------------------------------------------------------------------------------------------------------

# --- geology (GLiM lithology against the tectonic setting) ----------------------------------------------------------

# GLiM (Hartmann & Moosdorf 2012, LiMW_GIS 2015.gdb, CC-BY 3.0): 1.24 million polygons in Eckert IV, first-level
# classes in field "xx". Rasterised once at 1 km (data/earth/glim/glim_1km.npz). Each ETOPO relief cell (~7.4 km,
# |lat| <= 60) gets the share of each rock class from 4 x 4 points; the tables give that share by the nearest border's
# kind and distance and the cell's elevation (as the relief table), with a correction by annual rain (WorldClim bio12),
# the relief (mean - p5) each class adds over what the border and elevation predict, and how fast two points stop
# sharing a class with distance (the size of the map units).
GLIM_GDB = DATA / "glim" / "LiMW_GIS 2015.gdb"
GLIM_RASTER = DATA / "glim" / "glim_1km.npz"
GEOLOGY_TABLE = SERVER / "sp2td" / "geology_table.json"
GLIM_CODES = ("su", "ss", "sm", "sc", "ev", "py", "va", "vi", "vb", "pa", "pi", "pb", "mt", "wb", "ig", "nd")
LITHO = GLIM_CODES[:13]  # rock classes; water bodies, ice and "no data" count as unknown
GLIM_RES = 1000.0
GLIM_YMAX = 7.2e6  # Eckert IV northing of ~62.5 degrees (the calibration stays within 60)
R_WGS = 6378137.0
GEO_ELEV = np.array([-500, 0, 150, 400, 800, 1500, 2500, 4000, 9000.0])
GEO_RAIN = np.array([0, 150, 300, 600, 1200, 2400, 20000.0])
GEO_MIN = 30
GEO_SHRINK = 300  # an entry's shares count n / (n + this) against the elevation-only shares
GEO_PAIR_KM = (1, 2, 4, 8, 16, 32, 64, 128, 256)


def eckert4(lat, lon):
    """Eckert IV (ESRI:54012, sphere of the WGS84 semi-major axis), metres."""
    phi = np.radians(lat)
    lam = np.radians(lon)
    k = (2.0 + np.pi / 2.0) * np.sin(phi)
    th = phi / 2.0
    for _ in range(10):
        th = th - (th + np.sin(th) * np.cos(th) + 2.0 * np.sin(th) - k) / np.maximum(
            2.0 * np.cos(th) ** 2 + 2.0 * np.cos(th), 1e-9)
    x = 2.0 / np.sqrt(np.pi * (4.0 + np.pi)) * R_WGS * lam * (1.0 + np.cos(th))
    y = 2.0 * np.sqrt(np.pi / (4.0 + np.pi)) * R_WGS * np.sin(th)
    return x, y


def _wkb_polygons(b: bytes):
    """Rings of a little-endian WKB (Multi)Polygon as (n, 2) arrays: [[outer, hole, ...], ...]."""
    import struct

    order, typ = struct.unpack_from("<BI", b, 0)
    if order != 1 or typ not in (3, 6):
        raise ValueError(f"unexpected WKB geometry (byte order {order}, type {typ})")

    def polygon(off):
        _, _, nr = struct.unpack_from("<BII", b, off)
        off += 9
        rings = []
        for _ in range(nr):
            (m,) = struct.unpack_from("<I", b, off)
            off += 4
            rings.append(np.frombuffer(b, dtype="<f8", count=2 * m, offset=off).reshape(m, 2))
            off += 16 * m
        return rings, off

    if typ == 3:
        return [polygon(0)[0]]
    (n,) = struct.unpack_from("<I", b, 5)
    off = 9
    out = []
    for _ in range(n):
        rings, off = polygon(off)
        out.append(rings)
    return out


def glim_raster():
    """GLiM classes on an Eckert IV grid (GLIM_RES m, |northing| <= GLIM_YMAX): index in GLIM_CODES + 1, 0 = none."""
    if GLIM_RASTER.exists():
        z = np.load(GLIM_RASTER)
        return z["cls"], float(z["x0"]), float(z["y0"]), float(z["res"])
    import warnings

    import pyogrio
    import pyogrio.raw as raw
    from rasterio.features import rasterize
    from rasterio.transform import from_origin

    n = int(pyogrio.read_info(str(GLIM_GDB))["features"])
    x0 = -4.0 * np.pi / np.sqrt(np.pi * (4.0 + np.pi)) * R_WGS
    width = int(np.ceil(-2.0 * x0 / GLIM_RES))
    height = int(round(2.0 * GLIM_YMAX / GLIM_RES))
    cls = np.zeros((height, width), dtype=np.uint8)
    tr = from_origin(x0, GLIM_YMAX, GLIM_RES, GLIM_RES)
    code = {c: i + 1 for i, c in enumerate(GLIM_CODES)}
    t0 = time.perf_counter()
    batch = 50000
    for s in range(0, n, batch):
        with warnings.catch_warnings():
            warnings.simplefilter("ignore")
            _, _, geom, (xx,) = raw.read(str(GLIM_GDB), columns=["xx"], skip_features=s, max_features=batch)
        shapes = (({"type": "MultiPolygon", "coordinates": _wkb_polygons(g)}, code.get(x, len(GLIM_CODES)))
                  for g, x in zip(geom, xx) if g is not None)
        rasterize(shapes, out=cls, transform=tr)
        print(f"  GLiM {min(s + batch, n)}/{n} polygons rasterised ({time.perf_counter() - t0:.0f}s)", flush=True)
    np.savez_compressed(GLIM_RASTER, cls=cls, x0=x0, y0=GLIM_YMAX, res=GLIM_RES)
    return cls, x0, GLIM_YMAX, GLIM_RES


def glim_at(grid, lat, lon):
    cls, x0, y0, res = grid
    x, y = eckert4(lat, lon)
    c = np.floor((x - x0) / res).astype(np.int64)
    r = np.floor((y0 - y) / res).astype(np.int64)
    ok = (r >= 0) & (r < cls.shape[0]) & (c >= 0) & (c < cls.shape[1])
    out = np.zeros(np.shape(lat), dtype=np.uint8)
    out[ok] = cls[r[ok], c[ok]]
    return out


def _destination(lat, lon, bearing, dist_km):
    la, lo, d = np.radians(lat), np.radians(lon), dist_km / R_EARTH
    la2 = np.arcsin(np.sin(la) * np.cos(d) + np.cos(la) * np.sin(d) * np.cos(bearing))
    lo2 = lo + np.arctan2(np.sin(bearing) * np.sin(d) * np.cos(la), np.cos(d) - np.sin(la) * np.sin(la2))
    return np.degrees(la2), (np.degrees(lo2) + 540.0) % 360.0 - 180.0


def run_geology(args):
    t0 = time.perf_counter()
    grid = glim_raster()
    print(f"GLiM grid {grid[0].shape} ready in {time.perf_counter() - t0:.0f}s")
    c = earth_relief_cells()
    nk = len(LITHO)
    # 4 x 4 points per cell (the cell spans 4' of latitude and w' of longitude, w as earth_relief_cells made it).
    w = np.maximum(1, np.round(4 / np.cos(np.radians(c["lat"])))) / 60.0
    frac = np.zeros((c["lat"].size, nk))
    valid = np.zeros(c["lat"].size)
    off = (np.arange(4) + 0.5) / 4.0 - 0.5
    for a in off:
        for b in off:
            k = glim_at(grid, c["lat"] + a * 4.0 / 60.0, c["lon"] + b * w).astype(np.int64) - 1
            ok = (k >= 0) & (k < nk)
            frac[np.nonzero(ok)[0], k[ok]] += 1.0
            valid += ok
    keep = valid >= 4  # a quarter of the cell or more is mapped rock
    frac = frac[keep] / valid[keep, None]
    lat, lon, mean, r = c["lat"][keep], c["lon"][keep], c["mean"][keep], c["r"][keep]
    elev = np.sign(mean) * mean ** 2
    print(f"{keep.sum()} land cells with rock classes ({time.perf_counter() - t0:.0f}s)")
    share = frac.mean(axis=0)
    print("land share:", " ".join(f"{n} {s * 100:.1f}" for n, s in zip(LITHO, share)))

    cl = classify(lat, lon, elev, crust_grid())
    g, d = relief_group(cl.cat, cl.signed, cl.dist)
    ne = GEO_ELEV.size - 1
    ei = np.clip(np.digitize(elev, GEO_ELEV) - 1, 0, ne - 1)
    base = np.zeros((ne, nk))
    bcnt = np.zeros(ne, dtype=np.int64)
    for j in range(ne):
        m = ei == j
        bcnt[j] = m.sum()
        base[j] = frac[m].mean(axis=0) if bcnt[j] else share
    pred = base[ei].copy()
    groups = {}
    for name, edges in RELIEF_GROUPS.items():
        nd = edges.size - 1
        di = np.clip(np.digitize(d, edges) - 1, 0, nd - 1)
        sel = g == name
        tab = np.zeros((nd, ne, nk))
        cnt = np.zeros((nd, ne), dtype=np.int64)
        for a in range(nd):
            for j in range(ne):
                m = sel & (di == a) & (ei == j)
                cnt[a, j] = m.sum()
                t = base[j]
                if cnt[a, j] >= GEO_MIN:
                    t = (frac[m].sum(axis=0) + GEO_SHRINK * base[j]) / (cnt[a, j] + GEO_SHRINK)
                tab[a, j] = t
                pred[m] = t
        groups[name] = (tab, cnt)

    def loglik(p):
        return float(np.mean(np.sum(frac * np.log(np.maximum(p, 1e-4)), axis=1)))

    print(f"mean log-likelihood of the cells' shares: land shares only {loglik(np.broadcast_to(share, frac.shape)):.3f}, "
          f"by elevation {loglik(base[ei]):.3f}, by border and elevation {loglik(pred):.3f}")

    # Rain: a correction on top (log of observed over predicted shares by rain band).
    with __import__("rasterio").open(WC / "wc2.1_10m_bio_12.tif") as src:
        rain_grid = src.read(1).astype(np.float64)
        rres = src.res[1]
    rr = np.clip(np.floor((90.0 - lat) / rres).astype(np.int64), 0, rain_grid.shape[0] - 1)
    rc = np.clip(np.floor((lon + 180.0) / rres).astype(np.int64), 0, rain_grid.shape[1] - 1)
    rain = rain_grid[rr, rc]
    rain[(rain < 0) | ~np.isfinite(rain)] = np.nan
    nb = GEO_RAIN.size - 1
    bi = np.digitize(rain, GEO_RAIN) - 1
    rain_lr = np.zeros((nb, nk))
    for b in range(nb):
        m = bi == b
        n = m.sum()
        if n >= GEO_MIN:
            lr = np.log((frac[m].sum(axis=0) + 1.0) / (pred[m].sum(axis=0) + 1.0))
            rain_lr[b] = np.clip(lr * n / (n + 3000.0), -1.5, 1.5)
    adj = pred * np.exp(rain_lr[np.clip(bi, 0, nb - 1)])
    adj = np.where(np.isfinite(rain)[:, None], adj / adj.sum(axis=1, keepdims=True), pred)
    print(f"  with the rain correction {loglik(adj):.3f}")
    for b in range(nb):
        print(f"rain {GEO_RAIN[b]:5.0f}..{GEO_RAIN[b + 1]:<5.0f}" + " ".join(
            f"{n}x{np.exp(v):4.2f}" for n, v in zip(LITHO, rain_lr[b])))

    # Relief each class adds: median log residual of mean - p5 against border x elevation medians.
    re = np.clip(np.digitize(elev, RELIEF_ELEV) - 1, 0, RELIEF_ELEV.size - 2)
    rbase = np.array([np.median(r[re == j]) if (re == j).sum() >= RELIEF_MIN else np.nan
                      for j in range(RELIEF_ELEV.size - 1)])
    rpred = rbase[re].copy()
    for name, edges in RELIEF_GROUPS.items():
        di = np.digitize(d, edges) - 1
        for a in range(edges.size - 1):
            for j in range(RELIEF_ELEV.size - 1):
                m = (g == name) & (di == a) & (re == j)
                if m.sum() >= RELIEF_MIN:
                    rpred[m] = np.median(r[m])
    res = np.log(r + 0.05) - np.log(np.nan_to_num(rpred, nan=np.nanmedian(rbase)) + 0.05)
    dom = frac.argmax(axis=1)
    pure = frac.max(axis=1) >= 0.6
    relief_lr = np.zeros((nk, ne))
    for k in range(nk):
        for j in range(ne):
            m = pure & (dom == k) & (ei == j)
            n = m.sum()
            if n >= GEO_MIN:
                relief_lr[k, j] = np.clip(np.median(res[m]) * n / (n + 400.0), -1.0, 1.0)
        print(f"relief {LITHO[k]}: " + " ".join(f"{np.exp(v):4.2f}" for v in relief_lr[k]))

    # Unit size: how often two points d km apart are the same class (single points, no shares).
    rng = np.random.default_rng(7)
    pick = rng.choice(lat.size, size=min(400000, lat.size), replace=False)
    la, lo = lat[pick], lon[pick]
    k0 = glim_at(grid, la, lo).astype(np.int64) - 1
    same = []
    for dk in GEO_PAIR_KM:
        la2, lo2 = _destination(la, lo, rng.uniform(0, 2 * np.pi, la.size), float(dk))
        k1 = glim_at(grid, la2, lo2).astype(np.int64) - 1
        ok = (k0 >= 0) & (k0 < nk) & (k1 >= 0) & (k1 < nk)
        same.append(float(np.mean(k0[ok] == k1[ok])))
    chance = float(np.sum(share ** 2))
    print("same class at " + " ".join(f"{dk} km {s:.3f}" for dk, s in zip(GEO_PAIR_KM, same)) + f" (chance {chance:.3f})")

    out = {
        "about": "Earth rock classes (GLiM, Hartmann & Moosdorf 2012, CC-BY 3.0; first level) on land within 60 "
                 "degrees, by ETOPO 60-arc-second cell (~7.4 km): shares by the nearest PB2002 border's kind and "
                 "distance (Earth km) and the cell's elevation, shrunk toward the elevation-only shares; a log "
                 "correction by annual rain (WorldClim bio12); the log factor each class puts on the cell relief "
                 "(mean - p5, signed sqrt) beyond the border and elevation; the chance two points d km apart share a "
                 "class. Made by tools/earth_calibration.py geology.",
        "classes": list(LITHO),
        "land_share": np.round(share, 5).tolist(),
        "elev_edges": GEO_ELEV.tolist(),
        "base": np.round(base, 5).tolist(),
        "groups": {name: {"edges": RELIEF_GROUPS[name].tolist(), "share": np.round(tab, 5).tolist(),
                          "cells": cnt.tolist()} for name, (tab, cnt) in groups.items()},
        "rain_edges": GEO_RAIN.tolist(),
        "rain_log_ratio": np.round(rain_lr, 4).tolist(),
        "relief_log_ratio": np.round(relief_lr, 4).tolist(),
        "pairs_km": list(GEO_PAIR_KM),
        "same_class": np.round(same, 4).tolist(),
        "chance": round(chance, 4),
    }
    GEOLOGY_TABLE.write_text(json.dumps(out, indent=1), encoding="utf-8")
    print("wrote", GEOLOGY_TABLE, f"({time.perf_counter() - t0:.0f}s)")


def run_ours(args):
    from sp2td.settings import WorldSettings
    from sp2td.tectonics import Tectonics

    OUT.mkdir(parents=True, exist_ok=True)
    s = WorldSettings(mode="ProceduralOnly", plate_size_km=args.plate_km, sub_plate_km=args.sub_km, tectonic_activity=args.activity,
                      water_bias=args.water_bias)
    tect = Tectonics(args.seed, s)
    k = EARTH_TO_GAME * s.horizontal_scale  # game km per Earth km
    span = args.span_km
    n = int(span / (EARTH_CELL_KM * k * args.stride))
    xs = (np.arange(n) + 0.5) * span / n - span / 2
    elevs, views = [], []
    t0 = time.perf_counter()
    for row in np.array_split(np.arange(n), max(1, n // 100)):
        X, Z = np.meshgrid(xs, -xs[row])
        elevs.append(tect.elevation(X, Z).ravel())
        views.append(tect.plates_view(X, Z))
    e = np.concatenate(elevs)
    v = {key: np.concatenate([w[key].ravel() for w in views]) for key in views[0]}
    print(f"ours: {n}x{n} cells over {span:.0f} km in {time.perf_counter() - t0:.0f}s")
    # Plate sizes: plates that touch the edge of the area are left out.
    lab = np.concatenate([tect.plate_label(*np.meshgrid(xs[::2], -xs[row])) for row in
                          np.array_split(np.arange(n)[::2], max(1, n // 200))]).reshape(-1, xs[::2].size)
    edge = np.unique(np.concatenate([lab[0], lab[-1], lab[:, 0], lab[:, -1]]))
    labs, counts = np.unique(lab, return_counts=True)
    plate_areas = counts[~np.isin(labs, edge)] * (2.0 * span / n / k) ** 2

    d = v["border_km"] / k  # Earth km
    conv, c1, c2, over = v["conv"], v["cont"], v["cont2"], v["over"]
    closing, opening = conv > 0.25, conv < -0.25
    cat = np.full(e.shape, "other", dtype=object)
    cat[closing & (c1 > 0.5) & (c2 > 0.5)] = "collision"
    cat[closing & ((c1 > 0.5) ^ (c2 > 0.5))] = "sub_cont"
    cat[closing & (c1 < 0.5) & (c2 < 0.5)] = "sub_ocean"
    cat[opening & (c1 < 0.5) & (c2 < 0.5)] = "ridge"
    cat[opening & (c1 > 0.5) & (c2 > 0.5)] = "rift"
    cat[~closing & ~opening & (c1 < 0.5)] = "otf"
    cat[~closing & ~opening & (c1 > 0.5)] = "ctf"
    # Overriding side positive: the continental side of an ocean-continent border, the "over" plate of an
    # ocean-ocean one.
    sign = np.ones(e.shape)
    sign[(cat == "sub_cont") & (c1 < 0.5)] = -1.0
    sign[(cat == "sub_ocean") & (over < 0.5)] = -1.0
    signed = sign * d

    res = {"edges": EDGES, "ridge_edges": RIDGE_EDGES, "earth_to_game": k, "plate_areas": plate_areas}
    for c in CATEGORIES:
        sel = cat == c
        dd = signed[sel] if c in ("collision", "sub_cont", "sub_ocean", "ocb") else np.abs(signed[sel])
        res["profile_" + c] = binned(dd, e[sel], EDGES)
    oce = c1 < 0.5
    res["ridge_age_depth"] = binned(v["ridge_km"][oce] / k, e[oce], RIDGE_EDGES)
    far = d > 400.0
    q = [1, 5, 10, 25, 50, 75, 90, 95, 99]
    res["interior_cont"] = np.percentile(e[far & (c1 > 0.5)], q)
    res["interior_ocean"] = np.percentile(e[far & (c1 < 0.5)], q)
    res["land_fraction"] = float(np.mean(e > 0))
    res["cont_fraction"] = float(np.mean(c1 > 0.5))
    res["land_on_cont"] = float(np.mean(e[c1 > 0.5] > 0))
    res["percentiles"] = np.array(q)
    res["all"] = np.percentile(e, q)
    res["shelf_on_cont"] = float(np.mean((e[c1 > 0.5] < 0) & (e[c1 > 0.5] > -300)))
    np.savez(OUT / f"ours_{args.tag}.npz", **res)
    print("wrote", OUT / f"ours_{args.tag}.npz")
    summary(res, "ours")


# --- comparing -----------------------------------------------------------------------------------------------------

def features(prof, edges, positive_only=False):
    """Peak / trough of a median profile: height, distance, and the half-height width of the peak."""
    mid = 0.5 * (edges[1:] + edges[:-1])
    med = prof[0]
    ok = np.isfinite(med)
    if positive_only:
        ok &= mid >= 0
    if not ok.any():
        return {}
    m, x = med[ok], mid[ok]
    far = np.nanmedian(m[np.abs(x) > 0.8 * np.nanmax(np.abs(x))]) if (np.abs(x) > 0.8 * np.nanmax(np.abs(x))).any() else np.nan
    ip, it = int(np.argmax(m)), int(np.argmin(m))
    base = np.nanmedian(m)
    half = base + 0.5 * (m[ip] - base)
    above = x[m >= half]
    return {"peak_m": float(m[ip]), "peak_at_km": float(x[ip]), "trough_m": float(m[it]), "trough_at_km": float(x[it]),
            "far_m": float(far), "peak_width_km": float(above.max() - above.min()) if above.size else np.nan}


def summary(res, label):
    print(f"\n== {label}: land {res['land_fraction'] * 100:.0f}% of cells, continental crust "
          f"{res['cont_fraction'] * 100:.0f}%, land on continental crust {res['land_on_cont'] * 100:.0f}%")
    if "plate_areas" in res:
        print("  plate size (sqrt area, Earth km) a point is on, p" + "/".join(str(int(x * 100)) for x in SIZE_Q) + ": " +
              " ".join(f"{x:.0f}" for x in size_quantiles(res["plate_areas"])) +
              f"   ({res['plate_areas'].size} plates)")
    q = res["percentiles"]
    print("  interior continental p" + "/".join(str(int(a)) for a in q) + ": " +
          " ".join(f"{x:.0f}" for x in res["interior_cont"]))
    print("  interior oceanic     : " + " ".join(f"{x:.0f}" for x in res["interior_ocean"]))
    if "all" in res:
        print("  all cells            : " + " ".join(f"{x:.0f}" for x in res["all"]) +
              f"   (continental crust between 0 and -300 m: {res['shelf_on_cont'] * 100:.0f}%)")
    for c in CATEGORIES:
        f = features(res["profile_" + c], res["edges"])
        if f:
            print(f"  {c:9s} peak {f['peak_m']:6.0f} m at {f['peak_at_km']:6.0f} km (half-width band {f['peak_width_km']:5.0f} km),"
                  f" trough {f['trough_m']:6.0f} m at {f['trough_at_km']:6.0f} km, far {f['far_m']:6.0f} m")
    rad = res["ridge_age_depth"][0]
    re = res["ridge_edges"]
    pick = [0, 4, 8, 20, 40, 80, 120, 159]
    print("  ocean depth vs ridge distance: " + ", ".join(
        f"{0.5 * (re[i] + re[i + 1]):.0f} km {rad[i]:.0f}" for i in pick if i < rad.size and np.isfinite(rad[i])))


def table(res, label, at=(-300, -150, -80, -40, -20, -5, 5, 20, 40, 80, 120, 160, 200, 300, 400, 600, 800, 1000)):
    mid = 0.5 * (EDGES[1:] + EDGES[:-1])
    print(f"\n{label}: median elevation (m) by signed distance (km)")
    print("  " + " " * 10 + "".join(f"{a:>7d}" for a in at))
    for c in CATEGORIES:
        prof = res["profile_" + c][0]
        vals = [prof[int(np.argmin(np.abs(mid - a)))] for a in at]
        print(f"  {c:10s}" + "".join(f"{v:7.0f}" if np.isfinite(v) else "      ." for v in vals))


def run_compare(args):
    import matplotlib

    matplotlib.use("Agg")
    import matplotlib.pyplot as plt

    earth = dict(np.load(OUT / "earth.npz"))
    ours = dict(np.load(OUT / f"ours_{args.tag}.npz"))
    earth["plate_areas"] = earth_plate_areas()
    summary(earth, "Earth")
    summary(ours, f"ours ({args.tag})")
    table(earth, "Earth")
    table(ours, f"ours ({args.tag})")
    mid = 0.5 * (EDGES[1:] + EDGES[:-1])
    fig, axes = plt.subplots(3, 3, figsize=(16, 12))
    for ax, c in zip(axes.ravel(), CATEGORIES + ("ridge_age_depth",)):
        if c == "ridge_age_depth":
            x = 0.5 * (RIDGE_EDGES[1:] + RIDGE_EDGES[:-1])
            pe, po = earth[c], ours[c]
        else:
            x = mid
            pe, po = earth["profile_" + c], ours["profile_" + c]
        for p, col, lab in ((pe, "tab:blue", "Earth"), (po, "tab:red", "ours")):
            ax.plot(x, p[0], color=col, label=lab)
            ax.fill_between(x, p[1], p[2], color=col, alpha=0.15)
        ax.axhline(0, color="k", lw=0.5)
        ax.axvline(0, color="k", lw=0.5)
        ax.set_title(c.replace("_", " ") + ("" if c == "ridge_age_depth" else " (km, + = overriding side)"))
        ax.legend(loc="lower right", fontsize=8)
    fig.tight_layout()
    path = Path(args.out) / f"calibration_{args.tag}.png"
    fig.savefig(path, dpi=80)
    print("wrote", path)


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("what", choices=["earth", "ours", "compare", "relief", "climate", "geology"])
    p.add_argument("--seed", type=int, default=12345)
    p.add_argument("--plate-km", type=float, default=5000.0)
    p.add_argument("--sub-km", type=float, default=1250.0, help="sub-plate size (capped by --plate-km)")
    p.add_argument("--activity", type=float, default=1.0)
    p.add_argument("--water-bias", type=float, default=0.0)
    p.add_argument("--span-km", type=float, default=12000.0, help="side of the synthetic area (game km)")
    p.add_argument("--stride", type=int, default=1, help="sample every n-th coarse cell (big areas)")
    p.add_argument("--tag", default="current")
    p.add_argument("--out", default=str(OUT))
    a = p.parse_args(argv)
    {"earth": run_earth, "ours": run_ours, "compare": run_compare, "relief": run_relief, "climate": run_climate,
     "geology": run_geology}[a.what](a)


if __name__ == "__main__":
    main()
