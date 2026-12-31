"""Farmland (stage C6c): where the soil and the climate are good, not only around the villages.

choose() works on the 240 m fields of settle.py: how well the best crop would grow, times how near the land is to who eats it or ships it (cities, towns,
villages, large rivers, the coast, a road). Most estates are giant and grow one thing, or keep animals
where the ground is too poor, dry or hilly for crops; only around the villages and towns are there small ones that grow
some of everything for them. Land far from everything is mostly left alone, but in some parts of the world it holds giant estates too, each on a road of its own
that ends there. lay() draws an estate on the survey when the roads and villages of the region are laid: rows of fields along the road,
with a strip of grass and trees between them, smaller and more broken where the ground is; the farmstead by the road. A field is a convex polygon or, in
dry land with a river near, the circle of a sprinkler. The ground stays as it is, so farms change no block; what a river, a road or a house takes out of a
field the plugin sees better and cuts out itself.
"""
from __future__ import annotations

import base64
import heapq
import bisect
import struct
from collections import namedtuple
from math import hypot

import numpy as np
from scipy import ndimage
from scipy.spatial import cKDTree
from scipy.special import erfinv

from .. import drainage as D, geology
from ..fastnoise import fbm, njit
from ..noise import smoothstep, u01
from . import yards
from .yards import ROW as HOUSE_COLUMNS

VERSION = 3  # goes up when a rule changes: the farms are laid again (with the roads and villages of the region)

# Where a crop grows: yearly mean temperature and dryness (Holdridge's ratio, as biomes.py) as trapezoids, days of season at least, the steepest ground (m per
# m), how common it is. The order is the plugin's (Civil/Farms.cs, Crop).
Crop = namedtuple("Crop", "name temp dry season slope weight")
CROPS = (
    Crop("ploughed", (0, 0, 0, 0), (0, 0, 0, 0), 0.0, 0.09, 0.0),
    Crop("wheat", (3, 7, 16, 21), (0.2, 0.5, 1.6, 2.4), 110.0, 0.10, 1.2),
    Crop("maize", (7, 11, 24, 28), (0.1, 0.3, 1.2, 1.7), 130.0, 0.09, 1.1),
    Crop("soy", (11, 16, 26, 30), (0.1, 0.3, 1.1, 1.6), 130.0, 0.08, 1.0),
    Crop("rapeseed", (1, 4, 11, 14), (0.1, 0.4, 1.0, 1.4), 110.0, 0.10, 0.9),
    Crop("sunflowers", (8, 11, 18, 22), (0.5, 0.8, 1.6, 2.3), 130.0, 0.10, 0.8),
    Crop("vegetables", (2, 6, 16, 20), (0.1, 0.3, 1.0, 1.5), 95.0, 0.07, 0.7),
    Crop("rice", (14, 18, 30, 33), (0.0, 0.05, 0.9, 1.3), 150.0, 0.025, 1.3),
    Crop("cotton", (15, 19, 28, 32), (0.7, 1.1, 2.4, 3.2), 170.0, 0.08, 1.0),
    Crop("sugar cane", (18, 21, 30, 33), (0.05, 0.2, 1.0, 1.5), 250.0, 0.10, 1.1),
    Crop("hay", (-1, 2, 15, 21), (0.1, 0.3, 1.2, 1.8), 80.0, 0.18, 0.7),
    Crop("pasture", (-3, 0, 30, 33), (0.0, 0.2, 2.6, 4.0), 65.0, 0.25, 0.4),
    Crop("vines", (9, 11, 18, 21), (0.6, 0.9, 2.0, 2.8), 170.0, 0.22, 0.8),
    Crop("orchard", (5, 8, 17, 21), (0.2, 0.4, 1.4, 2.0), 135.0, 0.18, 0.6),
    Crop("olives", (12, 15, 20, 23), (1.0, 1.4, 2.6, 3.4), 200.0, 0.25, 0.9),
    Crop("bananas", (19, 22, 30, 33), (0.0, 0.1, 0.9, 1.3), 300.0, 0.20, 0.7),
    Crop("oil palms", (20, 23, 30, 33), (0.0, 0.1, 0.9, 1.3), 300.0, 0.20, 1.0),
)
NAMES = tuple(c.name for c in CROPS)
PLOUGHED, WHEAT, MAIZE, SOY, RAPE, SUNFLOWERS, VEGETABLES, RICE, COTTON, CANE, HAY, PASTURE, VINES, ORCHARD, OLIVES, BANANAS, PALMS = range(len(CROPS))
SOWN = (WHEAT, MAIZE, SOY, RAPE, SUNFLOWERS, VEGETABLES, COTTON)  # ploughed some of the time; under sprinklers in dry land
# How good the soil on a rock is (geology.CLASSES; the rest OTHER).
SOIL = {"su": 1.0, "vb": 1.0, "vi": 0.95, "sm": 0.9, "pb": 0.9, "sc": 0.85, "va": 0.8, "ss": 0.7, "mt": 0.7, "pa": 0.65, "ev": 0.35}
OTHER = 0.7
GRAZING = 0.5  # what the best land for animals only is worth against the best for crops

MIDDLE = 5.0, 0.5  # km2 the middle estate wants; right beside a village
SIZES = 0.12, 45.0
GIANT = 2.5  # km2 from which an estate grows one thing only
FRONTIER_KM = 55.0  # how large the parts of the world are in which the far land is farmed or not
ROAD_NEAR = 500.0  # m from its place in the plan to the road an estate lies at
IRRIGATED = 1.2  # the dryness left beside fresh water
WET_KM = 2.5
SPRINKLERS = 1.8  # dryness from which fields are circles
LOT = 800.0  # m: the plains divided by the ruler are owned in such squares
PURE = 0.93  # of a field's ground that is the estate's own and good: less, and it is divided along the border
FINE = 3  # the borders are drawn on samples this many times finer than the survey
LEFT = 0.05, 0.5  # of an estate's land is left to the wood; on the plains divided by the ruler a third of that
CORNERS = 6
COLUMNS = 4 + 2 * CORNERS  # of a field: crop, corners (1: a circle, its middle and (radius, 0)), direction of its rows (radians, clockwise from north),
#                            luck (0..1), then x, z of each corner (from the estate's middle)


def suits(crop: Crop, temp, dry, season):
    """0..1: how well a crop grows there."""
    a, b = crop.temp, crop.dry
    return (smoothstep(a[0], a[1], temp) * (1.0 - smoothstep(a[2], a[3], temp)) * smoothstep(b[0], b[1], dry) * (1.0 - smoothstep(b[2], b[3], dry))
            * smoothstep(0.8 * crop.season, crop.season, season))


# --- where -------------------------------------------------------------------------------------------------------------

def land(f: dict, layout, u: int, v: int) -> tuple:
    """(how good each cell of a region is for farming, 0..1; the dryness its crops feel; whether it is better left to animals)."""
    dry = np.where(f["to_fresh"] < WET_KM, np.minimum(f["arid"], IRRIGATED + f["to_fresh"] * (f["arid"] - IRRIGATED).clip(0.0) / WET_KM), f["arid"])
    best = np.zeros_like(dry)
    for c in CROPS[1:]:
        if c.name == "pasture":
            continue
        best = np.maximum(best, suits(c, f["temp"], dry, f["season"]) * min(c.weight, 1.0))
    at = (np.arange(0, D.N, 4) + 2.0) * D.CELL * layout.spacing / 1000.0
    x0, z0 = (D.region_start(k) * D.CELL * layout.spacing / 1000.0 for k in (v, u))
    x, z = np.meshgrid(x0 + at, -(z0 + at))
    rock = layout.geology.classes(x, z).reshape(x.shape)
    soil = np.array([SOIL.get(k, OTHER) for k in geology.CLASSES])[rock]
    soil = np.repeat(np.repeat(soil, 4, 0), 4, 1)
    flat = 1.0 - smoothstep(2.0, 6.5, f["slope"])
    solid = f["land"] * smoothstep(1.0, 4.0, f["g"])
    good = best * soil * flat * solid
    graze = GRAZING * suits(CROPS[PASTURE], f["temp"], f["arid"], f["season"]) * (1.0 - smoothstep(6.0, 12.0, f["slope"])) * solid
    plain = 1.0 + 0.15 * (1.0 - smoothstep(0.5, 4.0, f["to_fresh"]))  # what the rivers left
    k = max(int(round(1400.0 / f["cell"])) | 1, 3)
    good, graze = (ndimage.uniform_filter(a, k) for a in (good * plain, graze))
    return np.minimum(np.maximum(good, graze), 1.0), dry, graze > good


def access(f: dict, places: list, cities: list, first, road: np.ndarray, square: int, main: np.ndarray) -> tuple:
    """0..1: how near a cell is to those who buy its crops, or to a way out for them; and to where the people live only. cities: of the regions
    around too (squares)."""
    km = f["cell"] / 1000.0
    N = D.N
    left = np.ones((N, N))

    def near(mask, share, reach):
        if mask.any():
            left[...] *= 1.0 - share * np.exp(-ndimage.distance_transform_edt(~mask) * km / reach)

    i, j = np.meshgrid(np.arange(N), np.arange(N), indexing="ij")
    for si, sj, _ in cities:
        a, b = (si - first[0] + 0.5) * square, (sj - first[1] + 0.5) * square
        left *= 1.0 - 0.95 * np.exp(-np.hypot(i - a, j - b) * km / 16.0)
    for tier, share, reach in (("town", 0.85, 8.0), ("village", 0.7, 3.5)):
        mask = np.zeros((N, N), dtype=bool)
        for p in places:
            if p["tier"] == tier and p["function"] != "roadside":
                mask[p["cell"][0], p["cell"][1]] = True
        near(mask, share, reach)
    home = np.zeros((N, N), dtype=bool)
    for p in places:
        if p["function"] != "roadside":
            home[p["cell"][0], p["cell"][1]] = True
    home = np.exp(-ndimage.distance_transform_edt(~home) * km / 5.0) if home.any() else np.zeros((N, N))
    port = np.zeros((N, N), dtype=bool)
    for p in places:
        if p["function"] in ("fishing", "trade") and f["sea"][max(p["cell"][0] - 8, 0):p["cell"][0] + 9, max(p["cell"][1] - 8, 0):p["cell"][1] + 9].any():
            port[p["cell"][0], p["cell"][1]] = True
    near(port, 0.6, 14.0)
    near(f["river"] & (f["q"] >= 40.0), 0.4, 4.0)
    near(f["sea"], 0.25, 5.0)
    near(road, 0.35, 3.0)
    near(main, 0.6, 9.0)  # what a highway opens up
    return 1.0 - left, home


def choose(R) -> list:
    """The estates of a region (R: settle.Region, its places and roads made): each has its front on a road and wants so much land; lay() lets them grow."""
    if R.o.farms <= 0.0:
        return []
    f, layout, N = R.f, R.layout, D.N
    m = D.CELL * layout.spacing
    r0, c0 = D.region_start(R.u), D.region_start(R.v)
    worth = np.maximum(R.good, 0.0) * np.maximum(R.reach, 0.8 * R.frontier if R.o.roads > 0.0 else 0.0)
    chance = np.minimum(np.where(R.square, 2.2, 1.15) * worth ** 0.8, 0.92) * min(R.o.farms, 1.6)
    room = R.clear & ~R.block & (R.good > 0.08)
    lines = [(r["kind"], np.array(r["cells"])) for r in R.roads + R.minor]
    if not lines:  # a world without roads: here and there
        i, j = np.meshgrid(np.arange(20, N - 20, 24), np.arange(20, N - 20, 24), indexing="ij")
        lines = [("none", np.array([[a, b]])) for a, b in zip(i.ravel().tolist(), j.ravel().tolist())]
    out = []
    for kind, c in lines:
        s = np.r_[0.0, np.cumsum(np.hypot(*np.diff(c, axis=0).T))] * m
        for side in (1, 0) if kind != "none" else (0,):
            at = 0.0
            while at <= s[-1]:
                k = int(np.searchsorted(s, at))
                i, j = (int(t) for t in c[min(k, len(c) - 1)])
                key = (i + r0, (j + c0) * 2 + side)
                luck, size, wide = (float(u01(layout.seed, 960 + n, *key)) for n in range(3))
                # Many small ones near the villages, giants between them.
                near = float(smoothstep(0.35, 0.75, R.home[i, j]))
                z = np.sqrt(2.0) * float(erfinv(2.0 * min(max(size, 0.01), 0.99) - 1.0))
                km2 = float(np.clip(MIDDLE[0] ** (1.0 - near) * MIDDLE[1] ** near * np.exp((0.95 - 0.25 * near) * z), *SIZES))
                front = np.sqrt(km2 * 1e6) * (0.45 + 0.5 * wide)
                at += max(front, m)
                if not room[i, j] or luck >= chance[i, j]:
                    continue
                e = {"row": i + r0, "col": j + c0, "side": side, "km2": round(km2, 2), "front": round(front), "giant": km2 >= GIANT, "good": round(float(R.good[i, j]), 3), "block": [int(t) for t in key]}
                e["x"], e["z"] = round((j + c0 + 0.5) * m, 1), round(-(i + r0 + 0.5) * m, 1)
                e["temp"], e["season"] = round(float(f["temp"][i, j]), 1), round(float(f["season"][i, j]))
                e["dry"], e["arid"] = round(float(min(R.farmed_dry[i, j], 99.0)), 2), round(float(min(f["arid"][i, j], 99.0)), 2)
                e["ranch"], e["wet"] = bool(R.graze[i, j]), bool(f["to_fresh"][i, j] < WET_KM)
                e["ruled"] = bool(R.square[i, j])
                out.append(e)
    for e, s in zip(out, _scores(layout.seed, out)):
        e["crops"] = crops_of(layout.seed, e, s)
    return out


def soil(R) -> str:
    """How good the land is, 128 x 128 bytes in base64, for lay()."""
    a = np.where(R.block, 0.0, R.good).reshape(128, D.N // 128, 128, D.N // 128).mean((1, 3))
    return base64.b64encode(np.rint(a * 255.0).clip(0, 255).astype(np.uint8).tobytes()).decode("ascii")


def _scores(seed: int, estates: list) -> np.ndarray:
    """How well each crop (columns) does on each estate (rows)."""
    out = np.zeros((len(estates), len(CROPS)))
    if not estates:
        return out
    x, z, temp, dry, season = (np.array([e[k] for e in estates], dtype=np.float64) for k in ("x", "z", "temp", "dry", "season"))
    a, b = (np.array([e["block"][k] for e in estates], dtype=np.int64) for k in (0, 1))
    for k, c in enumerate(CROPS):
        if c.weight > 0.0:
            fashion = fbm(x / 45000.0, z / 45000.0, seed, 970 + k, 2) * 0.5 + 0.5
            out[:, k] = c.weight * suits(c, temp, dry, season) * np.maximum(0.15 + 3.0 * (fashion - 0.3), 0.1) * (0.5 + u01(seed, 1000 + k, a, b))
    return out


def crops_of(seed: int, e: dict, score=None) -> list:
    """[(crop, share)] of an estate: what grows well there, by what the country around prefers; a giant one grows one thing."""
    score = _scores(seed, [e])[0] if score is None else score
    if not e["wet"]:
        score[RICE] = 0.0
    if e["ranch"] and e["giant"]:
        return [[PASTURE, 1.0]]
    if e["giant"]:
        score[[VEGETABLES, HAY]] *= 0.2
        score[[VINES, ORCHARD, OLIVES]] *= 0.12 if e.get("ruled") else 0.4
    else:
        score[[VEGETABLES, HAY, ORCHARD, PASTURE]] *= 1.8
    order = [k for k in np.argsort(-score, kind="stable") if score[k] > 0.05]
    if not order:
        return [[PASTURE, 1.0]]
    order = order[:1 if e["giant"] else 3 if e["km2"] > 1.0 else 5]
    share = np.sqrt(score[order])
    share = share / share.sum()
    return [[int(k), round(float(s), 3)] for k, s in zip(order, share)]


# --- the fields --------------------------------------------------------------------------------------------------------

@njit(cache=True, nogil=True)
def _grow(free, cross, soil, wild, seeds, form, want, m, own):
    """The estates take land from their seeds on, all at once: whoever reaches a cell first has it, a large one goes faster. free: cells that can be
    farmed; cross: 0, 1 (a small road: dear to cross) or 2 (not crossed); seeds: cells (row, column); form: per estate the place of its front (row, column),
    the unit step away from the road (row, column) and its half front and depth in cells; want: cells; own: the estate of each cell, from 1 on."""
    n = free.shape[0]
    count = np.zeros(len(seeds), np.int64)
    K, I, W, P = [0.0], [0], [0], [0.0]
    K.pop(), I.pop(), W.pop(), P.pop()
    heap = [(0.0, 0, 0, 0.0)]
    heap.pop()
    for e in range(len(seeds)):
        heapq.heappush(heap, (0.0, int(seeds[e, 0] * n + seeds[e, 1]), e, 0.0))
    while heap:
        key, c, e, paid = heapq.heappop(heap)
        i, j = c // n, c % n
        if own[i, j] or count[e] >= want[e]:
            continue
        own[i, j] = e + 1
        count[e] += 1
        for d in range(4):
            a, b = i + (d == 0) - (d == 1), j + (d == 2) - (d == 3)
            if a < 0 or b < 0 or a >= n or b >= n or own[a, b] or not free[a, b] or cross[a, b] == 2:
                continue
            pay = paid + (0.35 if cross[a, b] == 1 and cross[i, j] == 0 else 0.0)
            di, dj = a - form[e, 0], b - form[e, 1]
            v = di * form[e, 2] + dj * form[e, 3]
            u = -di * form[e, 3] + dj * form[e, 2]
            q = ((u / form[e, 4]) ** 4 + (v / form[e, 5]) ** 4) ** 0.25
            k = pay + q * wild[a, b] / np.sqrt(max(soil[a, b], 0.15))
            if k < 5.0:
                heapq.heappush(heap, (max(k, key), a * n + b, e, pay))
    return count


@njit(cache=True, nogil=True)
def _mark(quads, taken, m, x0, z0, room):
    n = taken.shape[0]
    for q in range(quads.shape[0]):
        p = quads[q]
        a, b = int(np.ceil((z0 - p[:, 1].max() - room) / m)), int(np.floor((z0 - p[:, 1].min() + room) / m))
        c, d = int(np.ceil((p[:, 0].min() - room - x0) / m)), int(np.floor((p[:, 0].max() + room - x0) / m))
        area = 0.0
        for k in range(4):
            area += p[k, 0] * p[(k + 1) % 4, 1] - p[(k + 1) % 4, 0] * p[k, 1]
        side = 1.0 if area > 0.0 else -1.0
        for i in range(max(a, 0), min(b, n - 1) + 1):
            for j in range(max(c, 0), min(d, n - 1) + 1):
                x, z = x0 + j * m, z0 - i * m
                inside = True
                for k in range(4):
                    e = (k + 1) % 4
                    ux, uz = p[e, 0] - p[k, 0], p[e, 1] - p[k, 1]
                    if side * (ux * (z - p[k, 1]) - uz * (x - p[k, 0])) < -room * np.sqrt(ux * ux + uz * uz):
                        inside = False
                        break
                if inside:
                    taken[i, j] = 1


@njit(cache=True, nogil=True)
def _clip(p, n, a, b, c, out):
    """The part of a convex polygon where a x + b z <= c; its corners."""
    k = 0
    for i in range(n):
        j = (i + 1) % n
        s, t = a * p[i, 0] + b * p[i, 1] - c, a * p[j, 0] + b * p[j, 1] - c
        if s <= 0.0:
            out[k] = p[i]
            k += 1
        if (s < 0.0 < t) or (t < 0.0 < s):
            f = s / (s - t)
            out[k, 0], out[k, 1] = p[i, 0] + f * (p[j, 0] - p[i, 0]), p[i, 1] + f * (p[j, 1] - p[i, 1])
            k += 1
    return k


@njit(cache=True, nogil=True)
def _size(p, n):
    """Area (positive: the corners run anticlockwise in x, z) of a polygon."""
    s = 0.0
    for i in range(n):
        j = (i + 1) % n
        s += p[i, 0] * p[j, 1] - p[j, 0] * p[i, 1]
    return 0.5 * s


@njit(cache=True, nogil=True)
def _simple(p, n, most):
    """Drops the corners that hardly matter until there are at most `most`: the rest lies within what was."""
    while n > 3:
        worst, at = np.inf, 0
        for i in range(n):
            a, b, c = p[i - 1 if i else n - 1], p[i], p[(i + 1) % n]
            t = 0.5 * abs((b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]))
            if t < worst:
                worst, at = t, i
        if n <= most and worst > 60.0:
            break
        for i in range(at, n - 1):
            p[i] = p[i + 1]
        n -= 1
    return n


@njit(cache=True, nogil=True)
def _narrow(p, n):
    """The least width of a convex polygon (corners anticlockwise)."""
    least = np.inf
    for i in range(n):
        j = (i + 1) % n
        ux, uz = p[j, 0] - p[i, 0], p[j, 1] - p[i, 1]
        q = np.sqrt(ux * ux + uz * uz)
        if q < 1e-6:
            continue
        most = 0.0
        for k in range(n):
            most = max(most, (ux * (p[k, 1] - p[i, 1]) - uz * (p[k, 0] - p[i, 0])) / q)
        least = min(least, most)
    return least


@njit(cache=True, nogil=True)
def _divide(part, x0, z0, m, start, luck, mean, spread, least, wild, out, corners):
    """Divides the land of one estate (part == 1 on samples m apart; 2: where others live; 3: its own beyond a road) into convex fields: along its border as long as that runs through a piece, then by
    size, each line about square to the longest side of what it divides. Returns their count."""
    size, rows, cols = 24, part.shape[0], part.shape[1]
    stack = [(start.copy(), len(start), 0)]
    done, at = 0, 0
    turn = np.empty((2, size, 2))
    px, pz, mine = np.empty(1400), np.empty(1400), np.empty(1400, np.bool_)
    while stack and done < len(out):
        p, n, depth = stack.pop()
        area = _size(p, n)
        if area < 0.3 * least * least or _narrow(p, n) < 0.5 * least:
            continue
        xs, zs = p[:n, 0], p[:n, 1]
        a, b = max(int(np.ceil((z0 - zs.max()) / m)), 0), min(int(np.floor((z0 - zs.min()) / m)), rows - 1)
        c, d = max(int(np.ceil((xs.min() - x0) / m)), 0), min(int(np.floor((xs.max() - x0) / m)), cols - 1)
        step = max(int(np.sqrt(max(b - a + 1, 1) * max(d - c + 1, 1) / 1300.0)) + 1, 1)
        count = good = lived = 0
        for i in range(a, b + 1, step):
            for j in range(c, d + 1, step):
                x, z = x0 + j * m, z0 - i * m
                inside = True
                for k in range(n):
                    e = (k + 1) % n
                    if (p[e, 0] - p[k, 0]) * (z - p[k, 1]) - (p[e, 1] - p[k, 1]) * (x - p[k, 0]) < 0.0:
                        inside = False
                        break
                if inside and count < 1400:
                    px[count], pz[count], mine[count] = x, z, part[i, j] == 1
                    lived += 12 * (part[i, j] == 2) + 2 * (part[i, j] == 3)
                    good += mine[count]
                    count += 1
        if count < 3 or good == 0:
            continue
        share = good / (count + lived)  # no house among the crops
        long, dx, dz = 0.0, 1.0, 0.0
        for k in range(n):
            e = (k + 1) % n
            q = np.hypot(p[e, 0] - p[k, 0], p[e, 1] - p[k, 1])
            if q > long:
                long, dx, dz = q, (p[e, 0] - p[k, 0]) / q, (p[e, 1] - p[k, 1]) / q
        u, v, w = luck[at % len(luck)], luck[(at + 1) % len(luck)], luck[(at + 2) % len(luck)]
        at += 3
        nx, nz, cut, found = dx, dz, 0.0, False
        if share < PURE:
            best = 1e-4
            for t in range(18):
                angle = np.pi * (t + 0.7 * u) / 18.0
                ax, az = dx * np.cos(angle) - dz * np.sin(angle), dx * np.sin(angle) + dz * np.cos(angle)
                lo, hi = np.inf, -np.inf
                for k in range(n):
                    q = ax * p[k, 0] + az * p[k, 1]
                    lo, hi = min(lo, q), max(hi, q)
                bins = np.zeros((26, 2))
                for k in range(count):
                    q = min(max(int((ax * px[k] + az * pz[k] - lo) / (hi - lo) * 26.0), 0), 25)
                    bins[q, int(mine[k])] += 1.0
                l0 = l1 = 0.0
                for q in range(25):
                    l0 += bins[q, 0]
                    l1 += bins[q, 1]
                    r0, r1 = count - good - l0, good - l1
                    if l0 + l1 < 2.0 or r0 + r1 < 2.0:
                        continue
                    gain = share * (1.0 - share) - (l0 * l1 / (l0 + l1) + r0 * r1 / (r0 + r1)) / count
                    if gain > best:
                        best, nx, nz, cut, found = gain, ax, az, lo + (hi - lo) * (q + 1) / 26.0, True
            if not found or area < 1.2 * least * least or depth > 22:
                if share < 0.8:
                    continue
                found = False
        if not found:
            if area <= mean * np.exp(spread * 2.0 * (v - 0.5)) or area < 2.2 * least * least or depth > 22:
                k = _simple(p, n, 6)
                out[done, :k] = p[:k]
                corners[done] = k
                done += 1
                continue
            # across the longest way
            angle = wild * 2.0 * (u - 0.5) * abs(2.0 * (u - 0.5))
            nx, nz = dx * np.cos(angle) - dz * np.sin(angle), dx * np.sin(angle) + dz * np.cos(angle)
            lo, hi = np.inf, -np.inf
            l2, h2 = np.inf, -np.inf
            for k in range(n):
                q, r = nx * p[k, 0] + nz * p[k, 1], -nz * p[k, 0] + nx * p[k, 1]
                lo, hi, l2, h2 = min(lo, q), max(hi, q), min(l2, r), max(h2, r)
            if h2 - l2 > 1.15 * (hi - lo):
                nx, nz, lo, hi = -nz, nx, l2, h2
            cut = lo + (hi - lo) * (0.3 + 0.4 * w)
        a_ = _clip(p, n, nx, nz, cut, turn[0])
        b_ = _clip(p, n, -nx, -nz, -cut, turn[1])
        for side, k in ((0, a_), (1, b_)):
            if k >= 3:
                q = np.empty((size, 2))
                q[:k] = turn[side, :k]
                stack.append((q, _simple(q, k, 14), depth + 1))
    return done


@njit(cache=True, nogil=True)
def _inward(p, n, by, out):
    """A convex polygon with every edge moved inwards; its corners, 0 when nothing is left."""
    a = np.empty((24, 2))
    b = np.empty((24, 2))
    a[:n] = p[:n]
    k = n
    for i in range(n):
        j = (i + 1) % n
        ux, uz = p[j, 0] - p[i, 0], p[j, 1] - p[i, 1]
        q = np.sqrt(ux * ux + uz * uz)
        if q < 1e-6:
            continue
        ax, az = uz / q, -ux / q  # outwards
        k = _clip(a, k, ax, az, ax * p[i, 0] + az * p[i, 1] - by, b)
        if k < 3:
            return 0
        a[:k] = b[:k]
    k = _simple(a, k, 6)
    out[:k] = a[:k]
    return k


@njit(cache=True, nogil=True)
def _apart(p, n, old, corners, near, gap, out):
    """What is left of a field beside those that are there already: where it lies over one, or closer than the gap, it is cut along the edge of that one which takes
    the least. Its corners, 0 when too little is left."""
    a = np.empty((24, 2))
    b = np.empty((24, 2))
    a[:n] = p[:n]
    k = n
    for f in near:
        m = corners[f]
        q = old[f]
        best, bx, bz, bc = np.inf, 0.0, 0.0, 0.0
        for i in range(m):
            j = (i + 1) % m
            ux, uz = q[j, 0] - q[i, 0], q[j, 1] - q[i, 1]
            s = np.sqrt(ux * ux + uz * uz)
            if s < 1e-6:
                continue
            ax, az = -uz / s, ux / s  # into the other one: the field keeps to the side beyond
            c = ax * q[i, 0] + az * q[i, 1] - gap
            deep = -np.inf
            for t in range(k):
                deep = max(deep, ax * a[t, 0] + az * a[t, 1] - c)
            if deep <= 0.0:
                best = 0.0
                break
            left = _size(b, _clip(a, k, ax, az, c, b))
            lost = _size(a, k) - left
            if lost < best:
                best, bx, bz, bc = lost, ax, az, c
        if best > 0.0:
            if not np.isfinite(best):
                return 0
            k = _clip(a, k, bx, bz, bc, b)
            if k < 3:
                return 0
            a[:k] = b[:k]
    k = _simple(a, k, 6)
    out[:k] = a[:k]
    return k


def _circles(part, m, least, most):
    """Circles (row, column, radius in m) in the True samples, the largest first."""
    out = []
    left = np.pad(part, 1)
    i, j = np.ogrid[:left.shape[0], :left.shape[1]]
    for _ in range(80):
        far = np.minimum(ndimage.distance_transform_edt(left) * m, most)
        k = int(far.argmax())
        r = float(far.flat[k])
        if r < least:
            break
        a, b = divmod(k, left.shape[1])
        out.append((a - 1, b - 1, r - 0.5 * m))
        left &= (i - a) ** 2 + (j - b) ** 2 > (r / m) ** 2
    return out


class _Land:
    """The 60 m ground of a region as the farms see it; what is theirs already."""

    def __init__(self, L, villages):
        from .airfields import _frame
        self.L = L
        a, n = L.around, L.n
        inner = np.s_[a:a + n, a:a + n]
        self.gi, self.gj = np.ascontiguousarray(L.gi[inner]), np.ascontiguousarray(L.gj[inner])
        self.slope = np.hypot(self.gi, self.gj)
        g = L.g[inner]
        bad = (L.mult <= 0.0) | (g < 1.5) | (self.slope > 0.2)
        river = L.river & (L.plan["q"] >= 60.0)
        bad |= np.repeat(np.repeat(river, n // D.N, 0), n // D.N, 1)
        if villages:
            houses = np.ones((n, n), dtype=bool)
            for v in villages:
                h = v["houses"][~np.isin(v["houses"][:, 8], (yards.PYLON, yards.PIT))]  # a field goes on under the wires; a pit's ground is closed by itself
                i, j = L.sample(h[:, 0] + v["x"], h[:, 1] + v["z"])
                i, j = np.rint(i).astype(int), np.rint(j).astype(int)
                ok = (i >= 0) & (j >= 0) & (i < n) & (j < n)
                houses[i[ok], j[ok]] = False
            taken = ndimage.distance_transform_edt(houses) * L.m < 75.0
        else:
            taken = np.zeros((n, n), dtype=bool)
        self.x0, self.z0 = (float(k) for k in L.place(0, 0))
        x, z = self.x0 + L.m * np.arange(n), self.z0 - L.m * np.arange(n)[:, None]
        for f in L.fields:
            s, c = _frame(f)
            u, v = (x - f["x"]) * s + (z - f["z"]) * c, (x - f["x"]) * c - (z - f["z"]) * s
            for u0, u1, v0, v1 in f["rects"]:
                taken |= np.hypot(u - np.clip(u, u0, u1), v - np.clip(v, v0, v1)) < 100.0
        self.bad = np.ascontiguousarray(bad)
        self.taken = np.ascontiguousarray(taken.astype(np.uint8))
        self.lived = taken
        self.yards: list = []  # of the farmsteads: four corners, the inside on the left

    def good(self, p) -> bool:
        i, j = (int(np.rint(k)) for k in self.L.sample(p[0], p[1]))
        return 0 <= i < self.L.n and 0 <= j < self.L.n and not self.bad[i, j] and not self.taken[i, j]

    def steep(self, p) -> float:
        i, j = (int(np.clip(np.rint(k), 0, self.L.n - 1)) for k in self.L.sample(p[0], p[1]))
        return float(self.slope[i, j])

    def take(self, quads, room):
        if len(quads):
            _mark(np.ascontiguousarray(quads), self.taken, self.L.m, self.x0, self.z0, room)


def _farmstead(L, ground, e, c, road, rng, side, near) -> list:
    """The house and the barns by the road, near the estate's middle: rows as in villages.py. near(place, m): the points of the roads
    around a place and half the width of each."""
    from .roads import KINDS
    from .villages import BARN, DROP, HOUSE, WORK
    if L.roads[road]["kind"] >= 7:  # nobody drives out onto a highway
        return []
    p = L.roads[road]["p"]
    half = KINDS[L.roads[road]["kind"]].half
    # (kind, m along the road from the first corner to its middle, m from the road's edge to its front, width, depth, floors)
    plan = [(HOUSE, 9.0, 13.0, rng.uniform(10.0, 14.0), rng.uniform(8.5, 10.5), int(rng.random() < 0.4) + 1), (BARN, 32.0, 24.0, 13.0, 22.0, 1)]
    long = 42.0
    if e["km2"] > 2.5:
        plan.append((BARN, 54.0, 20.0, 15.0, 26.0, 1))
        long = 65.0
    if e["giant"]:
        plan.append((WORK, 86.0, 22.0, 26.0, 14.0, 1))
        long = 104.0
    if e["km2"] > 7.0:
        for k in range(4 + int(rng.integers(5))):
            plan.append((HOUSE, long + 10.0 + 18.0 * k, 11.0, 9.0, 8.0, 1))
        long += 20.0 + 18.0 * (len(plan) - 4)
    deep = 52.0
    s = np.r_[0.0, np.cumsum(np.hypot(*np.diff(p[:, :2], axis=0).T))]
    order = np.argsort(np.hypot(p[:, 0] - c[0], p[:, 1] - c[1]), kind="stable")
    m = L.m
    for k in order[:40:3]:
        if np.hypot(*(p[k, :2] - c)) > 700.0:
            break
        if s[k] < 0.5 * long + 30.0 or s[-1] - s[k] < 0.5 * long + 30.0:
            continue
        q0, q1 = (np.array([np.interp(s[k] + d, s, p[:, 0]), np.interp(s[k] + d, s, p[:, 1])]) for d in (-0.5 * long, 0.5 * long))
        t = (q1 - q0) / np.hypot(*(q1 - q0))
        bend = p[(s > s[k] - 0.6 * long) & (s < s[k] + 0.6 * long), :2]
        if len(bend) and np.abs((bend - q0) @ np.array([t[1], -t[0]])).max() > 6.0:
            continue
        for side in (side, -side)[:1 if L.roads[road]["kind"] in (1, 7) else 2]:
            out = np.array([t[1], -t[0]]) * side
            spots = [q0 + t * a + out * b for a in np.linspace(0.0, long, max(int(long / 40.0), 2) + 1) for b in (12.0, 34.0, 60.0)]
            if not all(ground.good(q) and ground.steep(q) < 0.07 for q in spots):
                continue
            rows = []
            for kind, a, front, w, d, floors in plan:
                at = q0 + t * a + out * (half + front + 0.5 * d)
                x, z = np.meshgrid(np.linspace(-0.5, 0.5, 5) * w, np.linspace(-0.5, 0.5, 5) * d)
                q, wide = near(at, 45.0)
                if len(q) and (np.hypot(*(np.abs((q - at) @ np.column_stack([t, out])) - (0.5 * w, 0.5 * d)).clip(0.0).T) - wide).min() < 3.0:
                    rows = []  # another road comes in here
                    break
                y = L.height(np.column_stack([(at[0] + x * t[0] + z * out[0]).ravel(), (at[1] + x * t[1] + z * out[1]).ravel()]))
                if y.max() - y.min() > DROP or y.min() < 1.5:
                    continue
                rows.append((at[0] - c[0], at[1] - c[1], float(np.arctan2(-out[0], -out[1])), w, d, y.max() + 0.2, y.min(), floors, kind, rng.random(), w + 8.0, d + (24.0 if kind == HOUSE else 14.0), 10.0 if kind == HOUSE else 0.0))
            if len(rows) < 2 or rows[0][8] != HOUSE:
                continue
            a, b = q0 - 12.0 * t + 2.0 * out, q1 + 12.0 * t + 2.0 * out
            yard = np.array([a, b, b + deep * out, a + deep * out])
            ground.take(yard[None], 0.75 * m)
            ground.yards.append(yard if t[0] * out[1] - t[1] * out[0] > 0.0 else yard[::-1])
            return rows
    return []


def _value(grove, x, z) -> float:
    """0..1, evenly spread: the nearest of a few points' numbers."""
    table, off, size = grove
    a, b = x / size + off[0], z / size + off[1]
    i, j = int(np.floor(a)), int(np.floor(b))
    best, got = np.inf, 0.0
    for p in (-1, 0, 1):
        for q in (-1, 0, 1):
            t = table[(i + p) % 8, (j + q) % 8]
            d = (i + p + (t * 97.0) % 1.0 - a) ** 2 + (j + q + (t * 389.0) % 1.0 - b) ** 2
            if d < best:
                best, got = d, t
    return float(got)


def _from(p, x, z) -> float:
    """m from (x, z) to a convex polygon with its inside on the left; 0 inside."""
    s = np.roll(p, -1, 0) - p
    q = np.array([x, z]) - p
    if (s[:, 0] * q[:, 1] - s[:, 1] * q[:, 0] >= 0.0).all():
        return 0.0
    t = np.clip((q * s).sum(1) / (s * s).sum(1), 0.0, 1.0)
    return float(np.hypot(*(q - t[:, None] * s).T).min())


def _dots(seeds, ruled, n):
    out = np.ones((n, n), dtype=bool)
    for (i, j), r in zip(seeds, ruled):
        if r:
            out[i, j] = False
    return out


def _lots(mine, x0, z0, m, round_, giant, rng, least, gap, piece, turned) -> list:
    """The fields of an estate on the plains divided by the ruler: squares, their halves and quarters, or the circle in them; beside a river or
    a winding road what is left of the square."""
    out = []
    rows, cols = mine.shape
    for a in range(int(np.floor(x0 / LOT)), int(np.floor((x0 + (cols - 1) * m) / LOT)) + 1):
        for b in range(int(np.floor((z0 - (rows - 1) * m) / LOT)), int(np.floor(z0 / LOT)) + 1):
            x, z = a * LOT, b * LOT
            i, j = max(int(np.ceil((z0 - z - LOT) / m)), 0), max(int(np.ceil((x - x0) / m)), 0)
            part = mine[i:max(int(np.floor((z0 - z) / m)) + 1, 0), j:max(int(np.floor((x + LOT - x0) / m)) + 1, 0)]
            share = (part == 1).sum() * m * m / LOT ** 2
            if share < 0.08:
                continue
            luck = rng.random(3)
            if share > 0.9 and (part > 1).mean() < 0.002:
                h = 0.5 * LOT
                if round_ and luck[0] < 0.85:
                    if luck[1] < 0.85:
                        out.append((None, x + h, z + h, h - 0.5 * gap))
                    else:
                        out += [(None, x + (k % 2 + 0.5) * h, z + (k // 2 + 0.5) * h, 0.5 * h - 0.5 * gap) for k in range(4)]
                    continue
                k = (0 if luck[1] < 0.45 else 1 if luck[1] < 0.75 else 2) if giant else (1 if luck[1] < 0.35 else 2 if luck[1] < 0.8 else 3)
                nx, nz = ((1, 1), (1, 2), (2, 2), (1, 4))[k]
                if luck[2] < 0.5:
                    nx, nz = nz, nx
                for p in range(nx):
                    for q in range(nz):
                        w, d = LOT / nx, LOT / nz
                        out.append((np.array([[x + p * w, z + q * d], [x + (p + 1) * w, z + q * d], [x + (p + 1) * w, z + (q + 1) * d], [x + p * w, z + (q + 1) * d]]), 0.0, 0.0, 0.0))
                continue
            start = np.array([[x, z], [x + LOT, z], [x + LOT, z + LOT], [x, z + LOT]])
            f = _divide(np.ascontiguousarray(part), x0 + j * m, z0 - i * m, m, start, np.full(97, 0.5), LOT * LOT, 0.0, least, 0.0, piece, turned)
            out += [(piece[k, :turned[k]].copy(), 0.0, 0.0, 0.0) for k in range(f)]
    return out


def lay(L, villages: list) -> list:
    """The estates of a region whose roads and villages are laid (L: roads.Laying). Each starts at its place on a road and takes the land around it as far as
    it wants, until it meets the others, a river, a hill or a main road; what it got is divided into fields."""
    asked = L.civil.get("farms") or []
    if not asked:
        return []
    n, m = L.n, L.m
    ground = _Land(L, villages)
    lines = [(k, r["p"]) for k, r in enumerate(L.roads) if r["kind"] not in (2, 3, 7, 8, 9, 10, 11)]  # no streets, motorways, ramps, roundabouts or railways
    from .roads import KINDS
    if lines:
        points = np.concatenate([p[:, :2] for _, p in lines])
        of = np.concatenate([np.column_stack([np.full(len(p), k), np.arange(len(p))]) for k, p in lines])
        tree = cKDTree(points)
        # every road again, a point each 5 m
        close = [np.column_stack([np.interp(np.arange(0.0, len(r["p"]) - 0.99, 0.25), np.arange(len(r["p"])), r["p"][:, k]) for k in (0, 1)]) for r in L.roads]
        halves = np.concatenate([np.full(len(q), KINDS[r["kind"]].half) for q, r in zip(close, L.roads)])
        close = np.concatenate(close)
        close_tree = cKDTree(close)

    def near_road(place, reach):
        k = close_tree.query_ball_point(place, reach)
        return close[k], halves[k]

    cross = np.zeros((n, n), dtype=np.uint8)
    wide = np.zeros((FINE * n, FINE * n), dtype=bool)  # what the roads take, on the finer samples
    for r in L.roads:
        q = np.column_stack([np.interp(t, np.arange(len(r["p"])), r["p"][:, k]) for t in (np.arange(0.0, len(r["p"]) - 1 + 1e-9, 0.5),) for k in (0, 1)])
        i, j = L.sample(q[:, 0], q[:, 1])
        a, b = np.rint(i).astype(int), np.rint(j).astype(int)
        ok = (a >= 0) & (b >= 0) & (a < n) & (b < n)
        cross[a[ok], b[ok]] = np.maximum(cross[a[ok], b[ok]], 2 if r["kind"] in (1, 2, 3, 7, 8, 9, 11) else 1)
        a, b = np.rint(i * FINE).astype(int), np.rint(j * FINE).astype(int)
        ok = (a >= 0) & (b >= 0) & (a < FINE * n) & (b < FINE * n)
        wide[a[ok], b[ok]] = True

    kept, rngs, seeds, form, want = [], [], [], [], []
    for e in asked:
        rng = np.random.default_rng([L.seed & 0xffffffff, 967, e["block"][0] & 0xffffffff, e["block"][1] & 0xffffffff])
        c = np.array([e["x"], e["z"]])
        if lines:
            far, k = tree.query(c)
            if far > ROAD_NEAR * L.big:
                continue
            road, at = (int(t) for t in of[k])
            p = L.roads[road]["p"][:, :2]
            c = p[at].copy()
            t = p[min(at + 6, len(p) - 1)] - p[max(at - 6, 0)]
            t /= max(np.hypot(*t), 1e-9)
            side = 1.0 if e["side"] else -1.0
        else:
            road, turn, side = None, rng.uniform(0.0, 2.0 * np.pi), 1.0
            t = np.array([np.sin(turn), np.cos(turn)])
        if e.get("ruled"):
            t = np.array([0.0, 1.0]) * np.sign(t[1]) if abs(t[1]) > abs(t[0]) else np.array([1.0, 0.0]) * np.sign(t[0])
        turn = 0.0 if e.get("ruled") else rng.normal(0.0, 0.22)  # few borders are quite square to the road
        t = np.array([t[0] * np.cos(turn) - t[1] * np.sin(turn), t[0] * np.sin(turn) + t[1] * np.cos(turn)])
        out = np.array([t[1], -t[0]]) * side
        first = None
        for s in np.arange(0.9, 6.0, 0.5):
            i, j = (int(np.rint(k)) for k in L.sample(*(c + s * m * out)))
            if 0 <= i < n and 0 <= j < n and not ground.bad[i, j] and not ground.taken[i, j] and not cross[i, j]:
                first = i, j
                break
        if first is None:
            continue
        cells = e["km2"] * 1e6 / (m * m)
        half = 0.5 * min(e["front"] / m, np.sqrt(cells) * 1.1)
        kept.append((e, c, t, road, side))
        rngs.append(rng)
        seeds.append(first)
        i, j = L.sample(*c)
        form.append((i, j, -out[1], out[0], max(half, 1.0), max(cells / (2.0 * half), 1.5)))
        want.append(max(int(cells), 8))
    houses = []
    for (e, c, t, road, side), rng in zip(kept, rngs):
        houses.append(_farmstead(L, ground, e, c, road, rng, side, near_road) if road is not None and (e["km2"] > 0.35 or rng.random() < 0.5) else [])
    if not kept:
        L.info["farms"] = L.info["fields"] = 0
        L.info["farmsLost"], L.info["farmland"] = len(asked), 0.0
        return []

    land_ = np.frombuffer(base64.b64decode(L.civil["soil"]), np.uint8).reshape(128, 128) / 255.0 if L.civil.get("soil") else np.ones((128, 128))
    at = (np.arange(n) + 0.5) * 128.0 / n - 0.5
    land_ = ndimage.map_coordinates(land_, np.meshgrid(at, at, indexing="ij"), order=1, mode="nearest")
    x, z = np.meshgrid(ground.x0 + m * np.arange(n), ground.z0 - m * np.arange(n))
    wild = 1.0 + 0.55 * fbm(x / 1100.0, z / 1100.0, L.seed, 968, 3)  # what no map says about the land
    free = ~ground.bad & (ground.taken == 0) & (land_ > 0.06)
    own = np.zeros((n, n), dtype=np.int32)
    ruled = np.array([bool(e.get("ruled")) for e, *_ in kept])
    if ruled.any():
        near = ndimage.distance_transform_edt(_dots(seeds, ruled, n)) if not ruled.all() else np.zeros((n, n))
        wild = np.where(near < 60, 1.0, wild)
    _grow(free, cross, land_, wild, np.array(seeds), np.array(form), np.array(want), m, own)

    if ruled.any():  # whole squares of the plains go to who has the most of them
        a, b = (np.floor(q / LOT).astype(np.int64) for q in (ground.x0 + m * np.arange(n), ground.z0 - m * np.arange(n)))
        a, b = a - a.min(), b - b.min()
        across, many = int(a.max()) + 1, len(kept) + 1
        lot = b[:, None] * across + a[None]
        mine = (own > 0) & np.r_[False, ruled][own]
        key, times = np.unique(lot[mine] * many + own[mine], return_counts=True)
        order = np.argsort(times, kind="stable")
        most = np.zeros(int(lot.max()) + 1, dtype=np.int32)
        most[key[order] // many] = key[order] % many
        total = np.bincount(lot[mine], minlength=len(most))
        take = (most[lot] > 0) & free & (cross < 3) & (mine | (own == 0)) & (total[lot] * m * m > 0.3 * LOT * LOT)
        own = np.where(take, most[lot], np.where(mine, 0, own)).astype(np.int32)

    # The fields, on finer samples: each estate's land without the roads, piece by piece.
    boxes = ndimage.find_objects(own)
    fm = m / FINE
    size = 1 << 15
    old, corners, count = np.zeros((size, CORNERS, 2)), np.zeros(size, dtype=np.int64), 0
    near_: dict = {}
    out, lost = [], len(asked) - len(kept)
    for yard in ground.yards:
        mid = yard.mean(0)
        old[count, :4], corners[count] = yard, 4
        near_.setdefault((int(np.floor(mid[0] / 2000.0)), int(np.floor(mid[1] / 2000.0))), []).append((count, None, float(mid[0]), float(mid[1]), float(np.hypot(*(yard - mid).T).max())))
        count += 1
    piece = np.empty((4000, 24, 2))
    turned = np.empty(4000, dtype=np.int64)
    for k, (e, c, t, road, side) in enumerate(kept):
        box = boxes[k] if k < len(boxes) else None
        if box is None or (own[box] == k + 1).sum() * m * m < 0.06e6:
            lost += 1
            continue
        rng = rngs[k]
        crops = [q for q, _ in e["crops"]]
        edge = np.cumsum([q for _, q in e["crops"]])
        main, giant = crops[0], e["giant"]
        lo = max(box[0].start - 1, 0), max(box[1].start - 1, 0)
        hi = min(box[0].stop + 1, n), min(box[1].stop + 1, n)
        # round the steps of the survey's samples off
        part = np.kron((own[lo[0]:hi[0], lo[1]:hi[1]] == k + 1).astype(np.float32), np.ones((FINE, FINE), np.float32))
        part = ndimage.uniform_filter(part, 2 * FINE - 1, mode="constant") > 0.5
        a0, b0 = FINE * lo[0] - (FINE - 1) // 2, FINE * lo[1] - (FINE - 1) // 2  # the finer sample part[0, 0]
        i, j = np.arange(part.shape[0]) + a0, np.arange(part.shape[1]) + b0
        part &= ~(wide[np.clip(i, 0, FINE * n - 1)[:, None], np.clip(j, 0, FINE * n - 1)])
        lived = np.kron(ground.lived[lo[0]:hi[0], lo[1]:hi[1]], np.ones((FINE, FINE), bool))
        label, pieces = ndimage.label(part)
        px, pz = ground.x0 + b0 * fm, ground.z0 - a0 * fm
        square = bool(e.get("ruled"))
        round_ = main in SOWN and (e["arid"] > SPRINKLERS or square and e["arid"] > 1.0 and rng.random() < 0.5)
        if main == RICE:
            mean, spread, least, gap = 0.016e6, 0.7, 60.0, 5.0
        elif main == PASTURE:
            mean, spread, least, gap = (0.9e6, 1.0, 200.0, 4.0) if giant else (0.11e6, 0.9, 100.0, 6.0)
        elif giant:
            mean, spread, least, gap = 0.55e6 * rng.uniform(0.5, 1.5), 1.1, 130.0, 14.0
        elif e["km2"] < 0.8:
            mean, spread, least, gap = 0.035e6, 1.0, 65.0, 7.0
        else:
            mean, spread, least, gap = 0.13e6, 1.1, 95.0, 9.0
        shapes, first = [], []
        sizes = np.bincount(label.ravel())
        for q, where in enumerate(ndimage.find_objects(label)):
            if where is None or sizes[q + 1] * fm * fm < 1.2 * least * least:
                continue
            mine = (label[where] == q + 1).astype(np.uint8)
            mine[(label[where] > 0) & (mine == 0)] = 3  # no field on both sides of a road
            mine[lived[where] & (mine != 1)] = 2
            first.append(len(shapes))
            x_, z_ = px + where[1].start * fm, pz - where[0].start * fm
            if square:
                shapes += _lots(mine, x_, z_, fm, round_, giant, rng, max(least, 110.0), gap, piece, turned)
                continue
            if round_:
                for a, b, r in _circles(mine == 1, fm, 120.0, rng.uniform(260.0, 430.0)):
                    shapes.append((None, x_ + b * fm, z_ - a * fm, r - 0.5 * gap))
                continue
            a, b = np.nonzero(mine)
            pts = np.column_stack([x_ + b * fm, z_ - a * fm])
            u, v = pts @ t, pts @ np.array([-t[1], t[0]])
            s = np.array([[u.min(), v.min()], [u.max(), v.min()], [u.max(), v.max()], [u.min(), v.max()]]) + fm * np.array([[-1, -1], [1, -1], [1, 1], [-1, 1]])
            start = np.zeros((24, 2))
            start[:4] = s[:, :1] * t + s[:, 1:] * np.array([-t[1], t[0]])
            f = _divide(mine, x_, z_, fm, start[:4], rng.random(997), mean, spread, least, 0.45, piece, turned)
            shapes += [(piece[a, :turned[a]].copy(), 0.0, 0.0, 0.0) for a in range(f)]
        fields, total = [], 0.0
        mix = rng.random((64,))
        # The wood that is left stands in groves, not in single fields.
        grove = rng.random((8, 8)), rng.uniform(0.0, 8.0, 2), 1500.0 if giant else 500.0
        bare = (LEFT[0] + (LEFT[1] - LEFT[0]) * rng.random() ** 1.5) * (0.33 if square else 1.0)
        for shape, (p, cx, cz, r) in enumerate(shapes):
            who = k, bisect.bisect_right(first, shape)
            if p is None:
                b = r / np.cos(np.pi / 6.0)
                a = np.arange(6) * np.pi / 3.0
                hull = np.column_stack([cx + b * np.cos(a), cz + b * np.sin(a)])
                mid = np.array([cx, cz])
                cell = int(np.floor(cx / 2000.0)), int(np.floor(cz / 2000.0))
                yards = [old[q, :4] for a in (-1, 0, 1) for b in (-1, 0, 1) for q, qk, qx, qz, qr in near_.get((cell[0] + a, cell[1] + b), ()) if qk is None and np.hypot(qx - cx, qz - cz) < r + qr + gap]
                if yards:  # a smaller circle beside a farmstead
                    small = min(_from(y, cx, cz) for y in yards) - gap
                    if small < 0.7 * r:
                        continue
                    r = min(r, small)
                    hull = np.column_stack([cx + r / np.cos(np.pi / 6.0) * np.cos(a), cz + r / np.cos(np.pi / 6.0) * np.sin(a)])
                if _value(grove, mid[0], mid[1]) < bare:
                    continue
            else:
                hull = np.empty((24, 2))
                f = _inward(p, len(p), 0.5 * gap, hull)
                if not f:
                    continue
                mid = hull[:f].mean(0)
                if _value(grove, mid[0], mid[1]) < bare or _narrow(hull, f) < 0.3 * np.sqrt(_size(hull, f)):  # no splinters
                    continue
                hull = hull[:f].copy()
            # those of the neighbours, whose borders are only as good as the samples
            grid = int(np.floor(mid[0] / 2000.0)), int(np.floor(mid[1] / 2000.0))
            reach = np.hypot(*(hull - mid).T).max()
            mx, mz, most = float(mid[0]), float(mid[1]), float(reach + gap)
            near = [q for a in (-1, 0, 1) for b in (-1, 0, 1) for q, qk, qx, qz, qr in near_.get((grid[0] + a, grid[1] + b), ()) if qk != who and hypot(qx - mx, qz - mz) < most + qr]
            if near:
                left = np.empty((24, 2))
                f = _apart(hull, len(hull), old, corners, np.array(near, dtype=np.int64), gap, left)
                if p is None:
                    if f != 6 or abs(_size(left, f) - _size(hull, 6)) > 1.0:
                        continue
                elif not f:
                    continue
                else:
                    hull = left[:f].copy()
            if p is not None and (_narrow(hull, len(hull)) < 0.45 * least or _size(hull, len(hull)) < 0.25 * least * least):
                continue
            i, j = (int(np.clip(np.rint(q), 0, n - 1)) for q in L.sample(*hull.mean(0)))
            slope = float(ground.slope[i, j])
            pick = mix[(int(np.floor(mid[0] / 420.0)) * 7 + int(np.floor(mid[1] / 420.0)) * 13) % 64] if rng.random() < 0.6 else rng.random()
            crop = crops[min(int(np.searchsorted(edge, pick * edge[-1])), len(crops) - 1)]
            if slope > CROPS[crop].slope:
                if giant and slope > 1.3 * CROPS[crop].slope:
                    continue
                crop = crop if giant else ([q for q in crops if CROPS[q].slope >= slope] + [PASTURE])[0]
            if crop in SOWN and rng.random() < (0.07 if giant else 0.13):
                crop = PLOUGHED
            s = np.roll(hull, -1, 0) - hull
            long = s[int(np.argmax(np.hypot(*s.T)))]
            if slope > 0.05:  # along the slope, not up and down
                up = np.array([ground.gj[i, j], -ground.gi[i, j]]) / slope
                long = min(s[np.hypot(*s.T) > 40.0] if (np.hypot(*s.T) > 40.0).any() else s, key=lambda q: abs(float(q @ up)) / np.hypot(*q))
            row = np.zeros(COLUMNS)
            row[0], row[2], row[3] = crop, np.arctan2(long[0], long[1]) % np.pi, rng.random()
            if p is None:
                row[1], row[4:7] = 1.0, (cx - c[0], cz - c[1], r)
                area = np.pi * r * r
            else:
                row[1] = len(hull)
                row[4:4 + 2 * len(hull)] = (hull - c).ravel()
                area = _size(hull, len(hull))
            fields.append(row)
            total += area
            if count == len(old):
                old, corners = np.concatenate([old, np.zeros_like(old)]), np.concatenate([corners, np.zeros_like(corners)])
            old[count, :len(hull)], corners[count] = hull, len(hull)
            near_.setdefault(grid, []).append((count, who, float(mid[0]), float(mid[1]), float(reach)))
            count += 1
        if not fields or total < 0.05e6:
            lost += 1
            continue
        out.append({"x": float(c[0]), "z": float(c[1]), "temp": e["temp"], "dry": e["arid"], "giant": giant, "km2": round(total / 1e6, 2),
                    "fields": np.array(fields, dtype=np.float32), "houses": np.array(houses[k], dtype=np.float32).reshape(-1, HOUSE_COLUMNS)})
    L.info["farms"], L.info["farmsLost"] = len(out), lost
    L.info["farmland"] = round(float(sum(e["km2"] for e in out)), 1)
    L.info["fields"] = sum(len(e["fields"]) for e in out)
    return out


# --- files -------------------------------------------------------------------------------------------------------------

MAGIC = b"SP2F"
_HEAD = struct.Struct("<2d3i3f")


def pack(u: int, v: int, farms: list) -> bytes:
    """MAGIC, int32 version, u, v, estates; per estate its middle x, z (float64), int32 fields, buildings, giant, float32 temperature, dryness and km2, then
    float32 fields x COLUMNS and buildings x HOUSE_COLUMNS (as villages.py)."""
    out = [MAGIC, struct.pack("<4i", VERSION, u, v, len(farms))]
    for e in farms:
        out.append(_HEAD.pack(e["x"], e["z"], len(e["fields"]), len(e["houses"]), int(e["giant"]), e["temp"], e["dry"], e["km2"]))
        out += [np.asarray(e[k], dtype="<f4").tobytes() for k in ("fields", "houses")]
    return b"".join(out)


def unpack(data: bytes) -> list:
    version, _, _, count = struct.unpack_from("<4i", data, 4)
    if data[:4] != MAGIC or version != VERSION:
        raise ValueError("not a file of farms")
    at, out = 20, []
    for _ in range(count):
        x, z, n, h, giant, temp, dry, km2 = _HEAD.unpack_from(data, at)
        at += _HEAD.size
        if n < 0 or h < 0:
            raise ValueError("a damaged file of farms")
        fields = np.frombuffer(data, "<f4", n * COLUMNS, at).reshape(n, COLUMNS)
        at += 4 * n * COLUMNS
        houses = np.frombuffer(data, "<f4", h * HOUSE_COLUMNS, at).reshape(h, HOUSE_COLUMNS)
        at += 4 * h * HOUSE_COLUMNS
        out.append({"x": x, "z": z, "giant": bool(giant), "temp": temp, "dry": dry, "km2": km2, "fields": fields, "houses": houses})
    return out
