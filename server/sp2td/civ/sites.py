"""What stands outside the villages and towns (stage C6e): power plants, wind and solar farms, dams, oil fields, a refinery, open pits, ports, petrol stations,
lookouts, lighthouses, masts and the power lines.

choose() picks the places on the plan's 240 m cells, more than are wanted: the first ones a survey has room for are built. lay() does that when the region's
roads and villages are laid; every one becomes a place like a village (villages.py), of the tier "site", whose rows are pieces (yards.py) and whose ground is
level under the large ones. The dams come before the roads (dams.py).
"""
from __future__ import annotations

import numpy as np
from scipy import ndimage, sparse
from scipy.sparse.csgraph import dijkstra
from scipy.spatial import cKDTree

from .. import drainage as D, geology
from ..fastnoise import fbm
from ..noise import smoothstep, u01
from . import dams, names, yards

SITE = "site"  # the tier
FUNCTIONS = ("hydro", "nuclear", "coal", "refinery", "port", "pit", "oil", "wind", "solar", "dish", "lighthouse", "lookout", "mast", "fuel", "power", "freight", "rail")
SEDIMENT = [geology.CLASSES.index(c) for c in ("su", "ss", "sm", "sc", "ev")]
# How many a region of land only gets at density 1 (a part: the chance of one); km between two; km that the farms and small roads leave free around it.
Rule = dict
RULES = {
    "nuclear": Rule(n=0.7, apart=60.0, room=0.5), "coal": Rule(n=1.4, apart=35.0, room=0.5), "refinery": Rule(n=0.6, apart=60.0, room=0.6), "port": Rule(n=2.0, apart=20.0, room=0.0),
    "pit": Rule(n=2.0, apart=18.0, room=0.8), "oil": Rule(n=1.8, apart=16.0, room=0.0), "wind": Rule(n=2.6, apart=16.0, room=0.0), "solar": Rule(n=2.2, apart=16.0, room=0.7),
    "dish": Rule(n=0.4, apart=60.0, room=0.3), "lighthouse": Rule(n=5.0, apart=14.0, room=0.0), "lookout": Rule(n=4.0, apart=14.0, room=0.0), "mast": Rule(n=6.0, apart=9.0, room=0.0),
}
LARGE, LARGE_APART = ("nuclear", "coal", "refinery", "pit", "solar"), (5.0, 14.0)  # km between two of these of whatever kind: none, no matter
HYDRO = 1.6  # dams in a region of land only, at density 1
SPARE = 4  # times as many places as are wanted
TITLE = {"hydro": "{} Dam", "nuclear": "{} Nuclear Power Station", "coal": "{} Power Station", "refinery": "{} Refinery", "port": "Port of {}", "pit": "{} Mine", "oil": "{} Oil Field",
         "wind": "{} Wind Farm", "solar": "{} Solar Farm", "dish": "{} Observatory", "lighthouse": "{} Lighthouse", "lookout": "{} Lookout", "mast": "{} Mast", "fuel": "{} Services", "power": "{} Line",
         "freight": "{} Freight Yard", "rail": "{} Railway"}
HIGH = {"nuclear": 180.0, "coal": 152.0, "refinery": 97.0, "port": 124.0, "dish": 126.0, "wind": 186.0, "oil": 18.0, "solar": 12.0, "pit": 38.0, "mast": 74.0, "lookout": 22.0, "lighthouse": 38.0, "fuel": 14.0}


def counts(v) -> int:
    """How many of what a place is known for: turbines, pumps, fields of panels; megawatts of a dam."""
    kinds = v["houses"][:, 8]
    if v["function"] in ("wind", "oil"):
        return int((kinds == yards.THING + yards.NAMES.index("Wind turbine" if v["function"] == "wind" else "Oil pump")).sum())
    if v["function"] == "solar":
        return int((kinds == yards.SOLAR).sum())
    if v["function"] == "hydro":
        r = v["houses"][0]
        return int(round(0.0085 * float(r[11]) * (float(r[5]) - float(r[6]) - dams.OVER)))
    return 0


# --- the places --------------------------------------------------------------------------------------------------------------

def before(R) -> None:
    """The dams of a region (settle.Region) that has its cities and nothing else yet: their valleys are closed to what comes later."""
    f, R.sites = R.f, []
    n = HYDRO * R.o.industry * R.area * float(f["land"].mean())
    r0, c0 = D.region_start(R.u), D.region_start(R.v)
    luck = float(u01(R.layout.seed, 1100, R.u, R.v))
    most = int(n + luck)
    if most <= 0:
        return
    found = dams.choose(R, SPARE * most)
    for d in found:
        shut = dams.closed(d["cells"], d["cell"])
        f["lake"] |= shut
        f["land"] &= ~shut
        f["site"][shut] = 0.0
        R.sites.append({"function": "hydro", "want": most, "at": [[d["cell"][0] + r0, d["cell"][1] + c0]], "level": d["level"], "flow": d["flow"], "cells": [[a + r0, b + c0] for a, b in d["cells"]]})


def choose(R) -> None:
    """The other places, once the settlements and the larger roads are there."""
    f, d, seed, km = R.f, R.o.industry, R.layout.seed, R.km
    if d <= 0.0:
        return
    N = D.N
    land = float(f["land"].mean())
    cell = R.cell / 1000.0
    dist = lambda mask: ndimage.distance_transform_edt(~mask) * cell if mask.any() else np.full((N, N), 1e3)
    wide = lambda a, k: ndimage.uniform_filter(np.asarray(a, dtype=np.float64), max(int(round(k * km)) | 1, 3), mode="nearest")
    point = lambda p: (p["cell"][0], p["cell"][1])
    at = np.zeros((N, N), dtype=bool)
    towns = at.copy()
    for p in R.places:
        at[point(p)] = True
        towns[point(p)] |= p["tier"] != "village"
    i, j = np.ogrid[:N, :N]
    city = np.full((N, N), 1e3)
    for si, sj, _ in R.cities:
        own = next((p for p in R.places if p["tier"] == "city" and p["square"] == [int(si), int(sj)]), None)
        a, b = point(own) if own else ((si - R.first[0] + 0.5) * 32, (sj - R.first[1] + 0.5) * 32)
        city = np.minimum(city, np.hypot(i - a, j - b) * cell)
    lived, town, road = dist(at), dist(towns), dist(R.road) if R.road.any() else np.zeros((N, N))
    g, slope = f["g"], f["slope"]
    free = f["land"] & ~f["river"] & ~R.block & (g > 4.0)
    free[:10], free[-10:], free[:, :10], free[:, -10:] = False, False, False, False
    flat = 1.0 - smoothstep(1.2, 4.0, wide(slope, 1.2))
    very = 1.0 - smoothstep(0.7, 2.2, wide(slope, 1.6))
    still = f["sea"] | f["lake"]
    large = dist(still | (f["river"] & (f["q"] >= 40.0)))
    cool = 1.0 - smoothstep(0.6, 3.0, large)
    sea = dist(f["sea"]) if f["sea"].any() else np.full((N, N), 1e3)
    by_road = 1.0 - smoothstep(3.0, 9.0, road)
    up = g - wide(g, 6.0)
    near = lambda lo, hi, a: smoothstep(lo[0], lo[1], a) * (1.0 - smoothstep(hi[0], hi[1], a))
    r0, c0 = D.region_start(R.u), D.region_start(R.v)
    x, z = np.meshgrid((np.arange(N) + c0) * cell, -(np.arange(N) + r0) * cell)
    noise = lambda size, k: fbm(x / size, z / size, seed, k, 2) * 0.5 + 0.5
    ocean = wide(f["sea"], 6.0)
    mine = np.zeros((N, N), dtype=bool)
    for p in R.places:
        mine[point(p)] |= p["function"] == "mining"
    quay = np.zeros((N, N))
    for p in R.places:
        if p["tier"] == "city" or p["tier"] == "town" and p["function"] in ("fishing", "trade"):
            quay = np.maximum(quay, (1.0 - smoothstep(3.0, 7.0, np.hypot(i - p["cell"][0], j - p["cell"][1]) * cell)) * (1.0 if p["tier"] == "city" else 0.5))
    open_ = smoothstep(0.8, 1.6, lived)
    score = {
        "nuclear": flat * cool * near((9.0, 14.0), (45.0, 75.0), city) * smoothstep(3.0, 5.0, lived) * by_road,
        "coal": flat * (0.35 + 0.65 * cool) * near((4.0, 7.0), (35.0, 60.0), city) * smoothstep(1.8, 3.0, lived) * by_road * (0.4 + 0.6 * (1.0 - smoothstep(10.0, 40.0, dist(mine)))),
        "refinery": flat * (1.0 - smoothstep(0.7, 2.5, np.minimum(sea, np.where(f["q"] >= 60.0, 0.0, large)))) * near((3.0, 6.0), (20.0, 45.0), city) * smoothstep(1.5, 2.5, lived) * by_road,
        "port": quay * (1.0 - smoothstep(0.35, 0.8, sea)) * (1.0 - smoothstep(3.0, 8.0, slope)) * (g < 30.0),
        "pit": near((2.0, 3.0), (7.0, 11.0), dist(mine)) * smoothstep(1.6, 2.4, lived) * smoothstep(60.0, 130.0, g) * (0.4 + 0.6 * f["value"][3]) * near((0.5, 2.5), (9.0, 16.0), slope) * smoothstep(0.7, 1.4, dist(f["river"])),
        "oil": smoothstep(0.5, 0.85, wide(f["sediment"], 8.0)) * very * smoothstep(0.5, 0.62, noise(45.0, 971)) * smoothstep(1.5, 3.0, lived) * (1.0 - smoothstep(6.0, 14.0, road)) * smoothstep(3.0, 8.0, city),
        "wind": np.maximum(smoothstep(40.0, 170.0, up), 0.7 * very * smoothstep(0.02, 0.2, ocean)) * (1.0 - smoothstep(5.0, 11.0, slope)) * smoothstep(1.6, 2.6, lived) * (1.0 - smoothstep(4.0, 9.0, road)) * smoothstep(3.0, 7.0, city),
        "solar": very * smoothstep(0.35, 1.1, f["arid"]) * smoothstep(3.0, 12.0, f["temp"]) * smoothstep(1.2, 2.0, lived) * by_road * smoothstep(2.0, 5.0, city),
        "dish": flat * smoothstep(6.0, 12.0, lived) * by_road * smoothstep(-20.0, 40.0, up),
        "lighthouse": near((0.0, 0.05), (0.35, 0.8), sea) * smoothstep(0.45, 0.8, ocean) * (0.4 + 0.6 * smoothstep(4.0, 30.0, g)) * (1.0 - smoothstep(9.0, 16.0, slope)),
        "lookout": smoothstep(60.0, 220.0, up) * smoothstep(0.2, 0.6, f["value"][1]) * smoothstep(1.5, 3.0, lived),
        "mast": smoothstep(15.0, 120.0, up) * near((0.8, 1.5), (5.0, 9.0), town) * open_ * (1.0 - smoothstep(8.0, 15.0, slope)),
    }
    if not R.road.any():
        for k in ("nuclear", "coal", "refinery", "pit", "oil", "solar"):
            score[k] = np.zeros((N, N))
    taken, alone = np.zeros((N, N), dtype=bool), np.ones((N, N))
    for order, function in enumerate(("port", "nuclear", "refinery", "coal", "pit", "solar", "oil", "wind", "dish", "lighthouse", "lookout", "mast")):
        rule = RULES[function]
        n = rule["n"] * d * (R.area * land if function not in ("port", "lighthouse") else min(1.0, 8.0 * ocean.mean() * land + 0.2))
        want = int(n + float(u01(seed, 1101 + order, R.u, R.v)))
        if want <= 0:
            continue
        s = np.where(free & ~taken, score[function], 0.0) * (alone if function in LARGE else 1.0) * (0.75 + 0.25 * u01(seed, 1120 + order, np.arange(r0, r0 + N)[:, None], np.arange(c0, c0 + N)[None]))
        spots, close = [], np.zeros((N, N), dtype=bool)
        while len(spots) < want * SPARE:
            k = int(s.argmax())
            a, b = divmod(k, N)
            if s[a, b] < 0.08:
                break
            spots.append([a, b])
            far = rule["apart"] * km / (max(d, 0.5) ** 0.5 if len(spots) <= want else 2.0)
            s[(i - a) ** 2 + (j - b) ** 2 < far * far] = 0.0
            if len(spots) <= want and function in LARGE:
                alone *= smoothstep(LARGE_APART[0] * km, LARGE_APART[1] * km, np.hypot(i - a, j - b))
            if len(spots) <= want and rule["room"]:
                close |= (i - a) ** 2 + (j - b) ** 2 < (rule["room"] * km + 1.0) ** 2
        taken |= close
        if spots:
            R.sites.append({"function": function, "want": want, "at": [[a + r0, b + c0] for a, b in spots]})
    R.taken = taken


def finish(R) -> list:
    """The places as the plan's file has them: with their names and what the climate is there."""
    r0, c0 = D.region_start(R.u), D.region_start(R.v)
    m = D.CELL * R.layout.spacing
    out = []
    for s in getattr(R, "sites", []):
        s["name"], s["temp"], s["dry"] = [], [], []
        for a, b in s["at"]:
            i, j = a - r0, b - c0
            s["temp"].append(round(float(R.f["temp"][i, j]), 1))
            s["dry"].append(round(float(min(R.f["arid"][i, j], 99.0)), 2))
            s["name"].append(title(R.layout.seed, s["function"], (b + 0.5) * m, -(a + 0.5) * m, a, b, [(p["name"], p["x"], p["z"]) for p in R.places] if s["function"] == "port" else []))
        out.append(s)
    return out


def title(seed, function, x, z, a, b, places=()) -> str:
    """Named after the town it belongs to, or with a name of its own out of the country's."""
    near = min(((q[1] - x) ** 2 + (q[2] - z) ** 2, q[0]) for q in places) if places else None
    base = near[1] if near else names.name(seed, a // 2 + 50000 * (1 + FUNCTIONS.index(function)), b // 2)
    return TITLE[function].format(base)


# --- on the survey ---------------------------------------------------------------------------------------------------------

def _unit(turn):
    return np.array([np.sin(turn), np.cos(turn)])


class _Work:
    """One place being built: the lots in the way yards.py wants them."""

    def __init__(self, L, function, name, at, key, temp=12.0, dry=1.0):
        self.L, self.function, self.name, self.at = L, function, name, np.asarray(at, dtype=float)
        self.temp, self.dry = temp, dry
        self.p = {"function": function}
        self.key = [int(key[0]), int(key[1])]
        self.more = np.random.default_rng([L.seed & 0xffffffff, 1140 + FUNCTIONS.index(function), key[0] & 0xffffffff, key[1] & 0xffffffff])
        self.lots: list = []  # with "level": levelled at that height
        self.rows: list = []
        self.grid = None  # (i0, j0, level, far) made by itself

    def lot(self, at, look, w, d, level=None):
        t = {"at": np.asarray(at, dtype=float), "in": np.asarray(look, dtype=float), "w": float(w), "d": float(d), "level": level}
        self.lots.append(t)
        return t

    def row(self, kind, at, look, w, d, floor=None, low=None, floors=0, extra=(0.0, 0.0, 0.0)):
        """A piece by itself, on the ground as it is."""
        at, look = np.asarray(at, dtype=float), np.asarray(look, dtype=float)
        if floor is None:
            side = np.array([look[1], -look[0]])
            y = self.L.height(np.array([at + a * w * side + b * d * look for a in (-0.5, 0.0, 0.5) for b in (-0.5, 0.0, 0.5)]))
            floor, low = float(y.max()) + 0.2, float(y.min())
        self.rows.append((*at, float(np.arctan2(*look)), w, d, floor, low, floors, kind, float(self.more.random()), *extra))

    def piece(self, name, at, look):
        w, d, _ = yards.THINGS[name]
        self.row(yards.THING + yards.NAMES.index(name), at, look, w, d)

    def place(self) -> dict:
        L, m = self.L, self.L.spacing
        rows = [(r[0] - self.at[0], r[1] - self.at[1], *r[2:]) for r in self.rows]
        for t in self.lots:
            for h in t.get("houses", ()):
                level = t["level"]
                if level is None:
                    side = np.array([h["in"][1], -h["in"][0]])
                    y = L.height(np.array([h["at"] + a * h["w"] * side + b * h["d"] * h["in"] for a in (-0.5, 0.0, 0.5) for b in (-0.5, 0.0, 0.5)]))
                    high, low = float(y.max()), float(y.min())
                else:
                    high = low = level
                rows.append((h["at"][0] - self.at[0], h["at"][1] - self.at[1], float(np.arctan2(*h["in"])), h["w"], h["d"], high + 0.2, low, h["floors"], h["kind"], h["seed"], t["w"], t["d"], h.get("setback", 0.0)))
        out = {"name": self.name, "square": self.key, "function": self.function, "tier": SITE, "people": 0, "temp": self.temp, "dry": self.dry, "x": float(self.at[0]), "z": float(self.at[1]),
               "houses": np.array(rows, dtype=np.float32).reshape(-1, yards.ROW)}
        flat = [t for t in self.lots if t["level"] is not None]
        if self.grid is not None:
            i0, j0, level, far = self.grid
        elif flat:
            i0, j0, level, far = _levels(flat, m, L.big)
        else:
            i0, j0, level, far = int(np.floor(-self.at[1] / m)), int(np.floor(self.at[0] / m)), np.zeros((2, 2)), np.full((2, 2), 1e6)
        out.update(i0=int(i0), j0=int(j0), level=np.asarray(level, dtype=np.float32), far=np.asarray(far, dtype=np.float32))
        return out


def _corners(at, look, w, d):
    side = np.array([look[1], -look[0]])
    return np.array([at + a * 0.5 * w * side + b * 0.5 * d * look for a, b in ((-1, -1), (1, -1), (1, 1), (-1, 1))])


def _outside(p, at, look, w, d):
    """m from places to a rectangle."""
    q = p - at
    side = np.array([look[1], -look[0]])
    return np.hypot(np.maximum(np.abs(q @ side) - 0.5 * w, 0.0), np.maximum(np.abs(q @ look) - 0.5 * d, 0.0))


def _levels(lots, m, big):
    """The levelled ground of some lots on the native samples: (first row, first column, heights, m outside them)."""
    from .roads import BANKS
    from .villages import GROW
    c = np.concatenate([_corners(t["at"], t["in"], t["w"], t["d"]) for t in lots])
    pad = GROW * m + BANKS * big + 2.0 * m
    x0, z0, x1, z1 = *(c.min(0) - pad), *(c.max(0) + pad)
    i0, j0 = int(np.floor(-z1 / m)), int(np.floor(x0 / m))
    n = max(int(np.ceil(-z0 / m)) - i0, int(np.ceil(x1 / m)) - j0) + 1
    x, z = np.meshgrid((j0 + np.arange(n)) * m, -(i0 + np.arange(n)) * m)
    p = np.column_stack([x.ravel(), z.ravel()])
    far, level = np.full(len(p), np.inf), np.zeros(len(p))
    for t in lots:
        d = _outside(p, t["at"], t["in"], t["w"], t["d"])
        near = d < far
        far[near], level[near] = d[near], t["level"]
    return i0, j0, level.reshape(n, n), far.reshape(n, n) - GROW * m


def sky(L, p, ground) -> np.ndarray:
    """m that something at places p may rise there and leave the ways in and out of the airfields open (as the plugin's Clearance.cs, for the largest kind)."""
    room = np.full(len(p), 1e9)
    for f in L.fields:
        along = _unit(np.radians(f["heading"]))
        q = p - (f["x"], f["z"])
        u, v = q @ along, np.abs(q @ np.array([along[1], -along[0]]))
        half = 0.5 * f["length"]
        out = np.maximum(np.abs(u) - half - 60.0, 0.0)
        h = f["height"] + f["grade"] * np.clip(u, -half, half) + out / 34.0 + np.maximum(v - 76.0 - 0.15 * out, 0.0) / 7.0 - ground
        room = np.minimum(room, np.where(out > 9000.0, 1e9, h))
    return room


class _Around:
    """The ground within 1950 m of a place: villages._Site, and the roads there."""

    def __init__(self, L, at, built):
        from .villages import CELL, WINDOW, _Site
        near = [v for v in built if len(v["houses"]) and np.hypot(v["x"] - at[0], v["z"] - at[1]) < 12000.0]
        s = self.site = _Site(L, {"x": float(at[0]), "z": float(at[1]), "function": SITE, "tier": SITE}, L.wet, [v["houses"][:, :2] + np.array([v["x"], v["z"]]) for v in near])
        self.L, self.at, self.m = L, np.asarray(at, dtype=float), CELL
        n = len(s.g)
        self.x, self.z = np.meshgrid(s.x0 + np.arange(n) * CELL, s.z0 - np.arange(n) * CELL)
        line = np.ones((n, n), dtype=bool)
        for r in L.roads:
            p = r["p"]
            k = np.nonzero(np.hypot(p[:, 0] - at[0], p[:, 1] - at[1]) < 1.6 * WINDOW)[0]
            if len(k) < 2:
                continue
            t = np.arange(k[0], k[-1], 0.25)
            q = np.column_stack([np.interp(t, np.arange(len(p)), p[:, c]) for c in (0, 1)])
            i, j, inside = s.cell(q)
            line[i[inside], j[inside]] = False
        self.road = ndimage.distance_transform_edt(line) * CELL if not line.all() else np.full((n, n), 1e4)
        i, j = (np.rint(k).astype(int) for k in L.sample(self.x, self.z))
        ok = (i >= 0) & (j >= 0) & (i < L.n) & (j < L.n)
        shut = np.ones((n, n), dtype=bool)
        shut[ok] = L.mult[i[ok], j[ok]] <= 0.0
        self.shut = shut & ~s.water
        self.bad = s.bad | self.shut | (self.road < 24.0)

    def search(self, w, d, high=0.0, most=11.0, mean=4.5, reach=1500.0, bad=None, gap=90.0, turns=12, face=3.0, away=0.004, margin=14.0):
        """The best place for a level lot w x d (m) with things as high: (middle, the way its front looks, height), or None. Its front looks to a road."""
        s, L = self.site, self.L
        bad = self.bad if bad is None else bad
        step = 25.0 if max(w, d) > 120.0 else 10.0
        a = np.linspace(-0.5, 0.5, max(int((w + 2 * margin) / step), 2) + 1) * (w + 2 * margin)
        b = np.linspace(-0.5, 0.5, max(int((d + 2 * margin) / step), 2) + 1) * (d + 2 * margin)
        a, b = (t.ravel() for t in np.meshgrid(a, b))
        t = np.arange(-reach, reach + 1.0, gap)
        c = np.column_stack([k.ravel() for k in np.meshgrid(self.at[0] + t, self.at[1] + t)])
        c = c[np.hypot(*(c - self.at).T) <= reach]
        if high > 0.0:
            c = c[sky(L, c, s.at(s.g, c)) > high + 12.0]
        i, j, inside = s.cell(c)
        c = c[inside & ~bad[i, j]]
        if not len(c):
            return None
        i, j, _ = s.cell(c)
        down = np.stack(np.gradient(self.road, self.m), -1)[i, j]  # the way to the nearest road: rows run south
        down = np.column_stack([-down[:, 1], down[:, 0]])
        down /= np.maximum(np.hypot(*down.T), 1e-9)[:, None]
        best = None
        for turn in np.arange(turns) * 2.0 * np.pi / turns:
            look = _unit(turn)
            side = np.array([look[1], -look[0]])
            p = c[:, None] + (a[:, None] * side + b[:, None] * look)[None]
            i, j, inside = s.cell(p.reshape(-1, 2))
            shape = p.shape[:2]
            ok = (inside & ~bad[i, j]).reshape(shape).all(1)
            if not ok.any():
                continue
            k = np.nonzero(ok)[0]
            g = s.g[i, j].reshape(shape)[k]
            level = g.mean(1)
            off = np.abs(g - level[:, None])
            worst, usual = off.max(1), off.mean(1)
            road = np.minimum(self.road[tuple(t[k] for t in s.cell(c)[:2])], 4000.0)
            score = usual + 0.4 * worst + away * road + 0.0015 * np.hypot(*(c[k] - self.at).T) + face * (1.0 - down[k] @ look)
            score = np.where((worst <= most) & (usual <= mean) & (level > 3.5), score, np.inf)
            n = int(score.argmin())
            if np.isfinite(score[n]) and (best is None or score[n] < best[0]):
                best = float(score[n]), c[k[n]], look, float(level[n])
        return best[1:] if best else None


def _close(L, at, look, w, d, margin=0.0):
    """No later road goes through a lot."""
    c = _corners(np.asarray(at), look, w + 2 * margin, d + 2 * margin)
    i, j = L.sample(c[:, 0], c[:, 1])
    a, b = np.meshgrid(np.arange(max(int(i.min()) - 1, 0), min(int(i.max()) + 3, L.n)), np.arange(max(int(j.min()) - 1, 0), min(int(j.max()) + 3, L.n)), indexing="ij")
    if not a.size:
        return
    x, z = L.place(a, b)
    on = _outside(np.column_stack([x.ravel(), z.ravel()]), np.asarray(at), look, w, d).reshape(a.shape) <= margin + 0.5 * L.m
    L.mult[a[on], b[on]] = 0.0


def _straight(L, a, out, height, kind, most) -> bool:
    """A short road from place a the way `out` to a road that crosses it within `most` m: what spur() would run over."""
    from .roads import CODE, KINDS, STEP, STUB
    side = np.array([out[1], -out[0]])
    best = None
    for k, r in enumerate(L.roads):
        if r["kind"] >= CODE["ramp"] or r["kind"] == CODE["motorway"] or r.get("big"):
            continue
        q = r["p"][:, :2] - a
        near = np.hypot(*q.T) < most + 60.0
        if not near.any():
            continue
        u, v = q @ out, q @ side
        for w in np.nonzero(((v[:-1] <= 0.0) != (v[1:] <= 0.0)) & near[1:])[0]:
            s = u[w] + (u[w + 1] - u[w]) * v[w] / (v[w] - v[w + 1])
            e = w if abs(v[w]) < abs(v[w + 1]) else w + 1
            if 14.0 < s < most and 1 < e < len(q) - 2 and (best is None or s < best[0]):
                best = float(s), k, int(e)
    if best is None:
        return False
    s, k, e = best
    p = L.roads[k]["p"]
    i, j = L.sample(p[e, 0], p[e, 1])
    if min(i, j, L.n - 1 - i, L.n - 1 - j) * L.m < 1.4 * STUB * L.big:
        return False
    b, along = p[e, :2], p[e + 1, :2] - p[e - 1, :2]
    into = np.array([along[1], -along[0]]) / np.hypot(*along)
    into *= np.sign(into @ out)
    if into @ out < 0.6 or abs(p[e, 2] - height) > (KINDS[kind].grade + 0.02) * s:
        return False
    t = np.linspace(0.0, 1.0, max(int(round(s / (0.5 * STEP))), 4) + 1)[:, None]
    long = 0.8 * float(np.hypot(*(b - a)))
    q = (2 * t ** 3 - 3 * t ** 2 + 1) * a + (t ** 3 - 2 * t ** 2 + t) * long * out + (3 * t ** 2 - 2 * t ** 3) * b + (t ** 3 - t ** 2) * long * into
    y = height + (p[e, 2] - height) * smoothstep(0.1, 0.9, t[:, 0])
    if np.abs(y - L.height(q))[2:].max(initial=0.0) > 6.0:
        return False
    L.roads.append({"kind": kind, "p": np.ascontiguousarray(np.column_stack([q, y]))})
    L.info["km"] += s / 1000.0
    return True


def _reach(L, t, kind) -> bool:
    """The road from the front of a level lot."""
    if not L.roads:
        return True
    if _straight(L, t["at"] + t["in"] * (0.5 * t["d"] - 1.0), t["in"], t["level"], kind, 3.6 * L.m):
        return True
    return L.spur(t["at"] + t["in"] * (0.5 * t["d"] - 1.0), t["in"], t["level"], kind, 2.4 * L.m)


def _slabs(v, t, edge=1.0, size=110.0, ground=0):
    """The floor of a plant in squares, one beside the other. ground: 0 concrete, 1 gravel."""
    na, nb = (max(int(np.ceil((t[k] - 2 * edge) / size)), 1) for k in ("w", "d"))
    w, d = (t["w"] - 2 * edge) / na, (t["d"] - 2 * edge) / nb
    for a in range(na):
        for b in range(nb):
            yards.put(v, t, yards.SLAB, w, d, (a + 0.5 - 0.5 * na) * w, edge + b * d)
            t["houses"][-1]["floors"] = ground


def _plant(L, site, spot, name, built, w, d, layout, ground=0, high=None, **search):
    """A plant on one level lot, with its road; None where there is no room."""
    v = _Work(L, site["function"], name, L.middle(spot), spot, *_weather(site, spot))
    around = _Around(L, v.at, built)
    found = around.search(w, d, HIGH[site["function"]] if high is None else high, **search)
    if found is None:
        return None
    at, look, level = found
    v.at = at
    t = v.lot(at, look, w, d, round(level, 2))
    _close(L, at, look, w, d, 20.0)
    if not _reach(L, t, 5 if w * d > 40000.0 else 0):
        return None
    _slabs(v, t, ground=ground)
    yards.put(v, t, yards.FENCE, w - 1.0, d - 1.0, 0.0, 0.5)
    layout(v, t, lambda n, a, b, turn=0.0: yards.thing(v, t, n, a, b, turn), lambda k, kw, kd, a, b, turn=0.0: yards.put(v, t, k, kw, kd, a, b, turn))
    v.power = t  # where its line starts
    return v


def _weather(site, spot):
    k = site["at"].index(list(spot)) if list(spot) in site["at"] else 0
    return site["temp"][k], site["dry"][k]


def _nuclear(v, t, thing, own):
    for a in (-128.0, 128.0):
        thing("Cooling tower", a, 296.0)
    thing("Turbine hall", -128.0, 168.0)
    thing("Power plant dome", 8.0, 150.0)
    thing("Power plant dome", 128.0, 150.0)
    thing("Stack, 95 m", 68.0, 256.0)
    thing("Warehouse, flat", -206.0, 50.0)
    thing("Works, two houses", -130.0, 34.0)
    thing("Works, brick", -86.0, 46.0)
    thing("Guard house", 14.0, 6.0)
    for b in (40.0, 66.0, 92.0):
        thing("Tank, 17 m", 72.0, b)
    own(yards.SUBSTATION, 80.0, 56.0, 160.0, 40.0)
    for a in (-60.0, -50.0, -40.0):
        thing("Shipping container", a, 120.0)


def _coal(v, t, thing, own):
    thing("Turbine hall", -96.0, 40.0)
    for a in (-150.0, -42.0):
        thing("Boiler house", a, 134.0)
        thing("Filters", a, 232.0)
        thing("Stack, 150 m", a + (30.0 if a < -100 else -30.0), 330.0)
    thing("Cooling tower", 100.0, 30.0)
    for a in (28.0, 52.0):
        thing("Coal silo", a, 186.0)
    thing("Coal conveyor", 88.0, 186.0)
    for b in (190.0, 262.0, 334.0):
        for a in (138.0, 210.0):
            own(yards.HEAP, 66.0, 64.0, a, b)
    thing("Guard house", 12.0, 6.0)
    thing("Works, brick", -200.0, 30.0)
    own(yards.SUBSTATION, 80.0, 56.0, 212.0, 40.0)


def _refinery(v, t, thing, own):
    for b in (24.0, 116.0, 208.0):
        thing("Tank, 90 m", -262.0, b)
    for b in (20.0, 80.0, 140.0, 200.0):
        thing("Tank, 49 m", -186.0, b)
    for a in (-282.0, -240.0, -198.0, -156.0):
        thing("Gas sphere", a, 318.0)
    thing("Refinery hall C", -88.0, 34.0)
    thing("Refinery hall D", -98.0, 142.0)
    thing("Columns", -96.0, 214.0)
    thing("Columns", -96.0, 246.0)
    thing("Process plant", -112.0, 282.0)
    thing("Furnace", -66.0, 284.0)
    thing("Pipe rack", -28.0, 150.0)
    thing("Pipes", 0.0, 156.0)
    thing("Refinery hall A", 54.0, 34.0)
    thing("Refinery hall B", 54.0, 140.0)
    thing("Refinery hall F", 132.0, 34.0)
    thing("Chimney with vessels", 106.0, 124.0)
    thing("Storage tank", 168.0, 122.0)
    thing("Gas sphere, large", 118.0, 200.0)
    thing("Chimney with vessels", 178.0, 206.0)
    for a in (42.0, 64.0, 86.0, 108.0):
        thing("Pressure tank", a, 290.0)
    thing("Stack, 95 m", 150.0, 300.0)
    thing("Stack, 59 m", 226.0, 330.0)
    thing("Stack, 59 m", 266.0, 330.0)
    own(yards.SUBSTATION, 80.0, 56.0, 246.0, 40.0)
    thing("Guard house", 2.0, 6.0)
    for b in (130.0, 160.0, 190.0, 220.0):
        thing("Tank, 25 m", 250.0, b)


def _dish(v, t, thing, own):
    thing("Satellite dish", 0.0, 40.0)
    thing("Works, brick", -40.0, 8.0)
    thing("Shipping container", 30.0, 10.0)


# --- those that are spread out --------------------------------------------------------------------------------------------

def _free(L, p, gap, built_tree, roads=30.0, slope=0.18):
    """Which places have dry, gentle ground, no house within gap m and no road within some."""
    p = np.atleast_2d(p)
    i, j = (np.rint(k).astype(int) for k in L.sample(p[:, 0], p[:, 1]))
    ok = (i > 4) & (j > 4) & (i < L.n - 5) & (j < L.n - 5)
    a, b = np.clip(i, 0, L.n - 1), np.clip(j, 0, L.n - 1)
    ok &= (L.mult[a, b] > 0.0) & (np.hypot(L.gi[a + L.around, b + L.around], L.gj[a + L.around, b + L.around]) < slope) & (L.g[a + L.around, b + L.around] > 3.0)
    if built_tree is not None:
        ok &= built_tree.query(p)[0] > gap
    if L.roads and roads > 0.0:
        ok &= L.road_tree.query(p)[0] > roads
    k = np.nonzero(ok)[0]
    if len(k) and L.waters is not None:
        ring = np.array([[0.0, 0.0], [28.0, 0.0], [-28.0, 0.0], [0.0, 28.0], [0.0, -28.0]])
        q = p[k][:, None] + ring[None]
        water, change, known = L.waters.around(q[..., 0], q[..., 1])
        ok[k] &= ~(np.isfinite(water) | (known & (np.abs(change) > 1.0))).any(1)
    return ok


def _tree(built, but=()):
    at = [v["houses"][:, :2] + (v["x"], v["z"]) for v in built if len(v["houses"]) and v["function"] not in but]
    return cKDTree(np.concatenate(at)) if at else None


def _roads_tree(L):
    q = [np.column_stack([np.interp(np.arange(0.0, len(r["p"]) - 0.99, 0.5), np.arange(len(r["p"])), r["p"][:, k]) for k in (0, 1)]) for r in L.roads]
    L.road_tree = cKDTree(np.concatenate(q)) if q else None


def _tracks(L, points, kind, free=20.0):
    """A way to each of the places, the nearest to a road first, each from the roads there are by then."""
    left = [np.asarray(p, dtype=float) for p in points]
    made = 0
    while left and L.roads:
        ends = np.concatenate([r["p"][:, :2] for r in L.roads])
        tree = cKDTree(ends)
        d, k = tree.query(np.array(left))
        n = int(d.argmin())
        p = left.pop(n)
        if d[n] > 5000.0:
            break
        out = ends[k[n]] - p
        out /= max(np.hypot(*out), 1e-9)
        made += L.spur(p + out * free, out, float(L.height(p[None])[0]), kind, 6.0, keep=4.0)
    return made


def _mainland(L, at, p, reach=2700.0):
    """Which places are not cut off by the sea from the ground around `at`."""
    t = np.arange(-reach, reach + 1.0, L.m)
    x, z = np.meshgrid(at[0] + t, at[1] - t)
    label, _ = ndimage.label(L.height(np.column_stack([x.ravel(), z.ravel()])).reshape(x.shape) > 1.0)
    size = np.bincount(label.ravel())
    size[0] = 0
    i, j = np.rint((at[1] - p[:, 1] + reach) / L.m).astype(int), np.rint((p[:, 0] - at[0] + reach) / L.m).astype(int)
    return label[np.clip(i, 0, len(t) - 1), np.clip(j, 0, len(t) - 1)] == int(size.argmax())


def _wind(L, site, spot, name, built):
    v = _Work(L, "wind", name, L.middle(spot), spot, *_weather(site, spot))
    t = np.arange(-2600.0, 2601.0, L.m)
    p = np.column_stack([k.ravel() for k in np.meshgrid(v.at[0] + t, v.at[1] + t)])
    p = p[np.hypot(*(p - v.at).T) < 2600.0]
    y = L.height(p)
    i, j = (np.rint(k).astype(int) + L.around for k in L.sample(p[:, 0], p[:, 1]))
    if not hasattr(L, "smooth"):
        L.smooth = ndimage.uniform_filter(L.g, max(int(1500.0 * L.big / L.m), 3))
    ok = _free(L, p, 560.0, _tree(built), 130.0) & (sky(L, p, y) > HIGH["wind"] + 15.0)
    ok &= _mainland(L, v.at, p)
    score = np.where(ok, y - L.smooth[np.clip(i, 0, len(L.g) - 1), np.clip(j, 0, len(L.g) - 1)] - 0.012 * np.hypot(*(p - v.at).T), -np.inf)
    want, spots = int(v.more.integers(6, 21)), []
    while len(spots) < want:
        k = int(score.argmax())
        if not np.isfinite(score[k]):
            break
        spots.append(p[k])
        score[np.hypot(*(p - p[k]).T) < 430.0] = -np.inf
    if len(spots) < 5:
        return None
    # They all look into the wind that is usual there: from the west, turned a little.
    look = _unit(np.radians(270.0 + 50.0 * (v.more.random() - 0.5)))
    for q in spots:
        v.piece("Wind turbine", q, look)
        v.row(yards.YARD, q + look * 2.0, look, 26.0, 30.0)
        _close(L, q, look, 24.0, 24.0)
    _tracks(L, spots, 6)
    v.at = np.mean(spots, axis=0)
    v.power = np.array(spots[int(np.argmin(np.hypot(*(np.array(spots) - v.at).T)))]) + np.array([70.0, 40.0])
    return v


def _oil(L, site, spot, name, built):
    v = _Work(L, "oil", name, L.middle(spot), spot, *_weather(site, spot))
    turn, gap = v.more.random() * np.pi / 2.0, v.more.uniform(190.0, 270.0)
    a, b = _unit(turn), _unit(turn + np.pi / 2.0)
    want = int(v.more.integers(12, 41))
    n = np.arange(-6, 7)
    p = np.array([v.at + gap * (i * a + (j + 0.5 * (i % 2)) * b) + v.more.normal(0.0, 14.0, 2) for i in n for j in n])
    far = np.hypot(*(p - v.at).T) * v.more.uniform(0.75, 1.25, len(p))
    ok = _free(L, p, 300.0, _tree(built), 40.0, 0.09) & (sky(L, p, L.height(p)) > HIGH["oil"] + 6.0)
    k = [t for t in np.argsort(far) if ok[t]][:want]
    if len(k) < 8:
        return None
    look = [a, b, -a, -b]
    for t in k:
        q = look[int(v.more.integers(4))]
        v.piece("Oil pump", p[t], q)
        v.row(yards.YARD, p[t] + q * 3.0, q, 20.0, 32.0)
        _close(L, p[t], q, 18.0, 30.0)
    v.at = p[k].mean(0)
    around = _Around(L, v.at, [])
    found = around.search(74.0, 54.0, 20.0, 6.0, 2.5, 1400.0, bad=around.bad | (_near(p[k], around) < 70.0))
    if found is not None:
        at, q, level = found
        t = v.lot(at, q, 74.0, 54.0, round(level, 2))
        _close(L, at, q, 74.0, 54.0, 10.0)
        if _reach(L, t, 4):
            _slabs(v, t, ground=1)
            yards.put(v, t, yards.FENCE, 73.0, 53.0, 0.0, 0.5)
            for x in (-24.0, -2.0, 20.0):
                yards.thing(v, t, "Tank, 17 m", x, 30.0)
            yards.thing(v, t, "Pressure tank", 26.0, 5.0, 1.0)
            yards.thing(v, t, "Shipping container", -26.0, 8.0)
            yards.thing(v, t, "Shipping container", -15.0, 8.0)
        else:
            v.lots.pop()
    _tracks(L, p[k], 6, 14.0)
    return v


def _near(p, around):
    return cKDTree(p).query(np.column_stack([around.x.ravel(), around.z.ravel()]))[0].reshape(around.x.shape)


PANELS = 62.0, 41.0  # m of a field of solar panels: along its rows and across them


def _solar(L, site, spot, name, built):
    v = _Work(L, "solar", name, L.middle(spot), spot, *_weather(site, spot))
    around = _Around(L, v.at, built)
    s = around.site
    steep = around.bad | (s.slope > 0.075)
    found = around.search(74.0, 54.0, 14.0, 4.0, 1.8, 1300.0, bad=steep)
    if found is None:
        return None
    at, look, level = found
    v.at = at
    t = v.lot(at, look, 74.0, 54.0, round(level, 2))
    _close(L, at, look, 74.0, 54.0, 12.0)
    if not _reach(L, t, 0):
        return None
    _slabs(v, t, ground=1)
    yards.put(v, t, yards.FENCE, 73.0, 53.0, 0.0, 0.5)
    yards.put(v, t, yards.SUBSTATION, 44.0, 30.0, -10.0, 20.0)
    for x in (18.0, 28.0):
        yards.thing(v, t, "Shipping container", x, 9.0)
    around = _Around(L, at, built)
    steep = around.bad | (s.slope > 0.075) if s.x0 == around.site.x0 and s.z0 == around.site.z0 else around.bad | (around.site.slope > 0.075)
    s = around.site
    # Fields side by side, the rows from west to east and looking south, as many as the plant has: those nearest to its yard.
    w, d = PANELS[0] + 5.0, PANELS[1] + 5.0
    n = np.arange(-14, 15)
    p = np.array([at + (i * w, j * d) for i in n for j in 2 * n] + [at + (i * w, (j + 1) * d) for i in n for j in 2 * n])
    corner = np.array([[a * PANELS[0], b * PANELS[1]] for a in (-0.5, 0.0, 0.5) for b in (-0.5, 0.0, 0.5)])
    i, j, inside = s.cell((p[:, None] + corner[None]).reshape(-1, 2))
    ok = (inside & ~steep[i, j]).reshape(len(p), -1).all(1) & (_outside(p, at, look, 74.0 + 90.0, 54.0 + 90.0) > 0.0)
    far = np.hypot((p[:, 0] - at[0]) * 0.8, p[:, 1] - at[1])
    k = [q for q in np.argsort(far) if ok[q]][:int(v.more.integers(50, 170))]
    if len(k) < 24:
        return None
    for q in k:
        v.row(yards.SOLAR, p[q], (0.0, -1.0), *PANELS)
        _close(L, p[q], np.array([0.0, -1.0]), *PANELS)
    v.power = t
    return v


BENCH, STEP = 12.0, 62.0  # m: the height of a step of an open pit and its breadth


def _pit(L, site, spot, name, built):
    v = _Work(L, "pit", name, L.middle(spot), spot, *_weather(site, spot))
    around = _Around(L, v.at, built)
    s, m = around.site, L.spacing
    r = v.more.uniform(330.0, 520.0)
    bad = s.brook | s.water | around.shut | (around.road < 60.0) | (around.site.g < 40.0)
    room = ndimage.distance_transform_edt(~bad & (np.hypot(around.x - v.at[0], around.z - v.at[1]) < 1700.0)) * around.m
    score = np.where(room > 0.62 * r, np.minimum(room, 1.15 * r) - 0.2 * np.hypot(around.x - v.at[0], around.z - v.at[1]), -np.inf)
    # The rim must lie about level: how much the ground differs within the pit's size.
    lo, hi = ndimage.minimum_filter(s.g, int(2 * r / around.m)), ndimage.maximum_filter(s.g, int(2 * r / around.m))
    score = np.where(hi - lo < 190.0, score - 1.4 * (hi - lo), -np.inf)
    k = int(score.argmax())
    if not np.isfinite(score.ravel()[k]):
        return None
    r = min(r, float(room.ravel()[k]) - 40.0)
    if r < 230.0:
        return None
    v.at = np.array([around.x.ravel()[k], around.z.ravel()[k]])
    n = 2 * int(np.ceil((1.25 * r + 160.0) / m)) + 1
    i0, j0 = int(np.rint(-v.at[1] / m)) - n // 2, int(np.rint(v.at[0] / m)) - n // 2
    x, z = np.meshgrid((j0 + np.arange(n)) * m, -(i0 + np.arange(n)) * m)
    dx, dz = x - v.at[0], z - v.at[1]
    g = L.height(np.column_stack([x.ravel(), z.ravel()])).reshape(n, n)
    turn, away = np.arctan2(dx, dz), np.hypot(dx, dz)
    lean = v.more.random() * 2.0 * np.pi
    outline = r * (1.0 + 0.13 * np.sin(2.0 * turn + lean) + 0.08 * np.sin(3.0 * turn + 2.1 * lean) + 0.05 * np.sin(5.0 * turn + 3.3 * lean))
    # The steps lie level, whatever the hill does: they follow its slope as contour lines, the deeper the farther from the rim. A way winds down along them:
    # each sinks by one step a turn.
    smooth = ndimage.gaussian_filter(g, 130.0 / m, mode="nearest")
    top = float(np.median(smooth[np.abs(away - outline) < 1.5 * m]))
    bottom = max(float(smooth[away < outline].min()) - BENCH * np.floor(0.6 * r / STEP), 12.0)
    t = (smooth - top) / BENCH - (outline - away) / STEP - ((turn - lean) / (2.0 * np.pi)) % 1.0
    step = np.floor(t)
    floor = np.maximum(top + BENCH * (step + np.clip((t - step - 0.6) / 0.4, 0.0, 1.0)), bottom)
    label, _ = ndimage.label((away < outline) & (floor < g - 0.5))
    size = np.bincount(label.ravel())
    size[0] = 0
    pit = (label == int(size.argmax())) & (label > 0)
    level = np.where(pit, floor, g)
    # What was dug out lies beside it in flat heaps.
    heaps = np.zeros((n, n), dtype=bool)
    free = around.bad[s.cell(np.column_stack([x.ravel(), z.ravel()]))[:2]].reshape(n, n)
    for q in range(3):
        a = lean + 1.3 + 1.75 * q
        c = _unit(a) * (float(np.interp(a % (2 * np.pi), np.sort(turn[n // 2] % (2 * np.pi)), outline[n // 2][np.argsort(turn[n // 2] % (2 * np.pi))])) * 0.55 + 0.68 * r)
        h = np.hypot(dx - c[0], dz - c[1]) / (0.30 * r)
        on = (h < 1.0) & (away > outline + 1.2 * m)
        if (free & on).any() or not on.any():
            continue
        level = np.where(on, g + 9.0 * np.clip(np.floor((1.0 - h) * 4.0) + np.clip(((1.0 - h) * 4.0 % 1.0) * 2.5, 0.0, 1.0), 0.0, 3.0), level)
        heaps |= on
    work = pit | heaps
    if pit.sum() * m * m < 90000.0:
        return None
    far = ndimage.distance_transform_edt(~work) * m
    v.grid = i0, j0, np.where(work, level, g), far
    size = float(2.0 * outline[pit].max() if pit.any() else 2.0 * r)
    v.row(yards.PIT, v.at, (0.0, 1.0), min(size, 1400.0), min(size, 1400.0), top, bottom)
    inside = ndimage.map_coordinates(far, [-(around.z) / m - i0, around.x / m - j0], order=1, mode="constant", cval=1e6)
    a, b = L.sample(x[work], z[work])
    a, b = np.rint(a).astype(int), np.rint(b).astype(int)
    ok = (a >= 0) & (b >= 0) & (a < L.n) & (b < L.n)
    L.mult[a[ok], b[ok]] = 0.0
    # The works at its rim.
    found = around.search(150.0, 110.0, HIGH["pit"], 9.0, 4.0, 1700.0, bad=around.bad | (inside < 70.0), away=0.002)
    if found is None:
        return None
    at, look, level = found
    t = v.lot(at, look, 150.0, 110.0, round(level, 2))
    _close(L, at, look, 150.0, 110.0, 16.0)
    if not _reach(L, t, 0):
        return None
    _slabs(v, t, ground=1)
    yards.put(v, t, yards.FENCE, 149.0, 109.0, 0.0, 0.5)
    yards.thing(v, t, "Mine headframe", -44.0, 44.0)
    yards.thing(v, t, "Works, raised roof", 34.0, 12.0)
    yards.thing(v, t, "Sheds in a row", -34.0, 8.0, 1.0)
    for x in (8.0, 34.0, 60.0):
        yards.put(v, t, yards.HEAP, 22.0, 24.0, x, 74.0)
    yards.thing(v, t, "Tank, 17 m", 62.0, 48.0)
    yards.put(v, t, yards.CRATES, 6.0, 3.4, -62.0, 8.0)
    extra = _levels([t], m, L.big)
    v.grid = _join(v.grid, extra, L)
    v.power = t
    return v


def _join(a, b, L):
    """Two grids of levelled ground as one."""
    i0, j0 = min(a[0], b[0]), min(a[1], b[1])
    n = max(max(q[0] + len(q[2]) - i0, q[1] + len(q[2]) - j0) for q in (a, b))
    level, far = np.zeros((n, n)), np.full((n, n), 1e6)
    for q in (a, b):
        k = len(q[2])
        at = np.s_[q[0] - i0:q[0] - i0 + k, q[1] - j0:q[1] - j0 + k]
        near = q[3] < far[at]
        level[at] = np.where(near, q[2], level[at])
        far[at] = np.where(near, q[3], far[at])
    return i0, j0, level, far


DECK = 2.6  # m of a quay over the sea


def _port(L, site, spot, name, built):
    v = _Work(L, "port", name, L.middle(spot), spot, *_weather(site, spot))
    around = _Around(L, v.at, built)
    s = around.site
    wet = s.g < 0.0
    label, n = ndimage.label(wet)
    if n == 0:
        return None
    size = np.bincount(label.ravel())
    size[0] = 0
    wet = label == int(size.argmax())
    if wet.sum() * around.m ** 2 < 6e5:
        return None
    share = ndimage.gaussian_filter(wet.astype(float), 16.0)
    gz, gx = np.gradient(share, around.m)
    shore = wet & ndimage.binary_dilation(~wet)
    i, j = np.nonzero(shore)
    pick = np.arange(0, len(i), max(len(i) // 400, 1))
    houses = _tree(built)
    best = None
    for w in (420.0, 330.0, 250.0):
        d = 190.0
        for a, b in zip(i[pick], j[pick]):
            look = np.array([gx[a, b], -gz[a, b]])
            if np.hypot(*look) < 1e-5:
                continue
            look /= np.hypot(*look)
            c = np.array([around.x[a, b], around.z[a, b]])
            for out in (30.0, 70.0, 110.0):  # m of it in the water
                at = c + look * (out - 0.5 * d)
                side = np.array([look[1], -look[0]])
                u = np.linspace(-0.5, 0.5, 9) * w
                front = s.at(s.g, at + look * (0.5 * d + 12.0) + u[:, None] * side)
                off = s.at(s.g, at + look * (0.5 * d + 160.0) + u[:, None] * side)
                if (front > -1.5).mean() > 0.12 or (off > -2.0).any():
                    continue
                body = (at + (u[:, None, None] * side + (np.linspace(-0.5, 0.5, 6) * d)[None, :, None] * look)).reshape(-1, 2)
                p, q, inside = s.cell(body)
                g = s.g[p, q]
                if not inside.all() or g.max() > 26.0 or (s.brook[p, q] & (g > 0.5)).any() or (around.road[p, q] < 20.0).any() or houses is not None and houses.query(body)[0].min() < 60.0:
                    continue
                if sky(L, at[None], np.zeros(1))[0] < HIGH["port"] + 12.0:
                    continue
                dig = np.maximum(g - DECK, 0.0).mean()
                score = dig + 0.02 * np.maximum(-g - 6.0, 0.0).mean() + np.hypot(*(at - v.at)) / 700.0 - w / 60.0
                if best is None or score < best[0]:
                    best = score, at, look, w, d
        if best is not None:
            break
    if best is None:
        return None
    _, at, look, w, d = best
    v.at = at
    back = -look
    t = v.lot(at, look, w, d, DECK)
    _close(L, at, look, w, d, 25.0)
    # The road comes from behind.
    if L.roads and not L.spur(at + back * (0.5 * d - 1.0), back, DECK, 5, 2.4 * L.m):
        return None
    yards.put(v, t, yards.QUAY, w, d)
    thing = lambda n_, a, b, turn=0.0: yards.thing(v, t, n_, a, b, turn)
    cranes = max(int(w / 140.0), 1)
    for k in range(cranes):
        thing("Port crane", (k + 0.5 - 0.5 * cranes) * 0.62 * w / cranes - 0.16 * w, -24.0)
    # Containers in blocks behind the cranes, a hall and tanks beside them.
    for b, rows, high in ((58.0, 5, 4), (79.0, 5, 4), (100.0, 4, 3)):
        yards.stacks(v, t, -0.5 * w + 8.0, 0.18 * w, rows, b, high)
    for a in np.arange(-0.44 * w, 0.2 * w, 31.0):  # some just off the ship
        if v.more.random() < 0.6:
            thing("Shipping container", float(a), 53.0)
    thing("Warehouse, flat", 0.5 * w - 34.0, 62.0)
    thing("Port barracks", 0.5 * w - 76.0, 100.0)
    if w > 300.0:
        for a in (-0.5 * w + 22.0, -0.5 * w + 52.0, -0.5 * w + 82.0):
            thing("Tank, 25 m", a, 136.0)
        thing("Works, long hall", 0.1 * w, 118.0, 1.0)
    thing("Guard house", -34.0, 170.0, 2.0)
    return v


# --- single things -----------------------------------------------------------------------------------------------------------

def _summit(L, v, reach, gap, built, slope, high, rise=1.0):
    """The highest good place near v.at, not far down the wanted one."""
    t = np.arange(-reach, reach + 1.0, L.m)
    p = np.column_stack([k.ravel() for k in np.meshgrid(v.at[0] + t, v.at[1] + t)])
    y = L.height(p)
    ok = _free(L, p, gap, _tree(built), 24.0, slope) & (sky(L, p, y) > high + 8.0)
    score = np.where(ok, rise * y - 0.03 * np.hypot(*(p - v.at).T), -np.inf)
    k = int(score.argmax())
    return p[k] if np.isfinite(score[k]) else None


def _single(L, site, spot, name, built, thing, reach, gap, slope, track):
    v = _Work(L, site["function"], name, L.middle(spot), spot, *_weather(site, spot))
    at = _summit(L, v, reach, gap, built, slope, HIGH[site["function"]])
    if at is None:
        return None
    v.at = at
    look = _unit(v.more.random() * 2.0 * np.pi)
    if L.roads:
        d, k = L.road_tree.query(at)
        to = L.road_tree.data[k] - at
        look = to / max(np.hypot(*to), 1e-9)
        if track and d < track:
            L.spur(at + look * 9.0, look, float(L.height(at[None])[0]), 6, 6.0, keep=4.0)
    if isinstance(thing, str):
        v.piece(thing, at, look)
    else:
        v.row(thing, at, look, 8.0, 8.0)
    _close(L, at, look, 12.0, 12.0)
    return v


def _lighthouse(L, site, spot, name, built):
    v = _Work(L, "lighthouse", name, L.middle(spot), spot, *_weather(site, spot))
    t = np.arange(-900.0, 901.0, 30.0)
    x, z = np.meshgrid(v.at[0] + t, v.at[1] - t)
    y = L.height(np.column_stack([x.ravel(), z.ravel()])).reshape(x.shape)
    if not (y < 0.0).any():
        return None
    off = ndimage.distance_transform_edt(y > 0.0) * 30.0
    ocean = ndimage.uniform_filter((y < -1.0).astype(float), 21)
    ok = _free(L, np.column_stack([x.ravel(), z.ravel()]), 50.0, _tree(built), 14.0, 0.22).reshape(x.shape) & (off < 220.0) & (y > 3.0)
    ok &= ndimage.minimum_filter(y, 5) > np.maximum(1.5, 0.45 * y)  # not on the edge of a cliff, which the survey's 60 m only hint at
    score = np.where(ok, 2.0 * ocean + 0.015 * np.minimum(y, 40.0) - off / 400.0, -np.inf)
    k = int(score.argmax())
    if not np.isfinite(score.ravel()[k]):
        return None
    v.at = np.array([x.ravel()[k], z.ravel()[k]])
    look = _unit(v.more.random() * 2.0 * np.pi)
    if L.roads:
        d, q = L.road_tree.query(v.at)
        to = L.road_tree.data[q] - v.at
        look = to / max(np.hypot(*to), 1e-9)
        if d < 5000.0:
            L.spur(v.at + look * 10.0, look, float(L.height(v.at[None])[0]), 6, 6.0, keep=4.0)
    v.piece("Lighthouse, tall" if v.more.random() < 0.65 else "Lighthouse, short", v.at, look)
    side = np.array([look[1], -look[0]])
    if _free(L, v.at + 24.0 * side, 0.0, None, 8.0, 0.16)[0]:
        v.row(0, v.at + 24.0 * side, look, 11.0, 8.5, floors=1, extra=(24.0, 24.0, 4.0))  # the keeper's house
    _close(L, v.at, look, 60.0, 14.0)
    return v


FUEL_KM = 32.0, 75.0  # km between two petrol stations out of town
FUEL = 38.0, 44.0


def _stations(L, built) -> list:
    """Petrol stations beside the paved roads between the towns, where they run straight and level."""
    want = min(L.civil.get("industry", 1.0), 2.0)
    if want <= 0.0:
        return []
    from .villages import HALF
    houses, out, at = _tree(built, ("power",)), [], []
    w, d = FUEL
    for n, r in enumerate(list(L.roads)):
        if r["kind"] not in (0, 1, 5) or len(r["p"]) < 60:
            continue
        half = 10.5 if r.get("big") else HALF[r["kind"]]
        p = r["p"]
        s = np.r_[0.0, np.cumsum(np.hypot(*np.diff(p[:, :2], axis=0).T))]
        rng = np.random.default_rng([L.seed & 0xffffffff, 1139, int(abs(p[len(p) // 2, 0])), int(abs(p[len(p) // 2, 1]))])
        next_ = rng.uniform(800.0, 0.6e3 * FUEL_KM[1]) / want
        for k in range(12, len(p) - 12):
            if s[k] < next_:
                continue
            u, v_ = p[k, :2] - p[k - 7, :2], p[k + 7, :2] - p[k, :2]
            u, v_ = u / np.hypot(*u), v_ / np.hypot(*v_)
            if u @ v_ < 0.996 or abs(p[k + 5, 2] - p[k - 5, 2]) > 4.0 or np.abs(np.diff(p[k - 5:k + 6, 2])).max() > 0.7:
                continue
            along = (u + v_) / np.hypot(*(u + v_))
            for side in rng.permutation([1.0, -1.0]):
                out_ = np.array([along[1], -along[0]]) * side
                c = p[k, :2] + out_ * (half + 1.2 + 0.5 * d)
                q = c + np.array([[a * w, b * d] for a in (-0.6, 0.0, 0.6) for b in (-0.45, 0.0, 0.6)]) @ np.array([along, out_])
                if any(np.hypot(*(c - o)) < 1000.0 * FUEL_KM[0] / want for o in at) or houses is not None and houses.query(c)[0] < 2200.0:
                    continue
                y = L.height(q)
                if np.abs(y - p[k, 2]).max() > 3.5 or not _free(L, q, 0.0, None, 0.0, 0.12).all() or sky(L, c[None], y[:1])[0] < HIGH["fuel"] + 5.0:
                    continue
                key = (int(np.floor(-c[1] / 480.0)), int(np.floor(c[0] / 480.0)))
                v = _Work(L, "fuel", title(L.seed, "fuel", *c, *key), c, key)
                t = v.lot(c, -out_, w, d, round(float(p[k, 2]) - 0.15, 2))
                yards.station(v, t)
                _close(L, c, -out_, w, d)
                out.append(v)
                at.append(c)
                next_ = s[k] + 1000.0 * rng.uniform(*FUEL_KM) / want
                break
    return out


# --- the power lines ---------------------------------------------------------------------------------------------------------

SPAN, TALL, HANG = 330.0, 38.0, 21.0  # m between two towers, their height, that of their lowest wires
GRID = 8  # samples of the survey in a cell the ways are looked for on


class _Power:
    """Lines from the plants to the towns, straight where they can be."""

    def __init__(self, L, built):
        self.L = L
        n = L.n // GRID
        g = L.g[L.around:L.around + L.n, L.around:L.around + L.n].reshape(n, GRID, n, GRID)
        self.m = GRID * L.m
        i, j = np.meshgrid((np.arange(n) + 0.5) * GRID - 0.5, (np.arange(n) + 0.5) * GRID - 0.5, indexing="ij")
        x, z = L.place(i, j)
        self.p = np.column_stack([x.ravel(), z.ravel()])
        cost = 1.0 + 0.004 * (g.max((1, 3)) - g.min((1, 3))) / L.big
        sea = (g.mean((1, 3)) < 0.0)
        k = D.N // n
        still = (np.isfinite(L.plan["level"]) & (L.plan["kind"] > 0)).reshape(n, k, n, k).mean((1, 3)) > 0.5
        cost += 25.0 * (sea | still) + 25.0 * (L.flooded.reshape(n, GRID, n, GRID).mean((1, 3)) > 0.3)
        tree = _tree([v for v in built if v["tier"] != SITE])
        self.houses = tree
        if tree is not None:
            far = tree.query(self.p)[0].reshape(n, n)
            cost += 12.0 * (far < 250.0) + 2.0 * (far < 600.0)
        room = sky(L, self.p, L.height(self.p)).reshape(n, n)
        cost += 40.0 * (room < TALL + 10.0)
        plants = _tree([v for v in built if v["tier"] == SITE])
        if plants is not None:
            cost += 15.0 * (plants.query(self.p)[0].reshape(n, n) < 85.0)
        edge = np.minimum(np.minimum(np.arange(n)[:, None], np.arange(n)[None]), n - 1 - np.maximum(np.arange(n)[:, None], np.arange(n)[None])) < 2
        cost[edge] = 200.0
        self.cost, self.n = cost, n
        rows, cols, w = [], [], []
        index = np.arange(n * n).reshape(n, n)
        for a, b in ((0, 1), (1, 0), (1, 1), (1, -1), (1, 2), (2, 1), (1, -2), (2, -1)):
            p, q = index[:n - a, max(-b, 0):n - max(b, 0)], index[a:, max(b, 0):n + min(b, 0)]
            rows.append(p.ravel())
            cols.append(q.ravel())
            w.append(0.5 * (cost.ravel()[p.ravel()] + cost.ravel()[q.ravel()]) * np.hypot(a, b))
        self.graph = sparse.csr_matrix((np.concatenate(w), (np.concatenate(rows), np.concatenate(cols))), shape=(n * n, n * n))
        self.goals = []
        for v in built:
            if v["tier"] in ("city", "town"):
                h = v["houses"][:, :2] + (v["x"], v["z"])
                d = cKDTree(h).query(self.p)[0]
                ok = (d > 350.0) & (d < 1100.0) & (cost.ravel() < 5.0)
                if ok.any():
                    self.goals.append((v["tier"] == "city", v["name"], np.nonzero(ok)[0]))
        self.ended: dict = {}

    def _cell(self, p):
        i, j = self.L.sample(p[0], p[1])
        return int(np.clip(i // GRID, 0, self.n - 1)), int(np.clip(j // GRID, 0, self.n - 1))

    def crosses(self, a, b) -> bool:
        """Whether a line from a to b runs over a plant."""
        k = max(int(np.hypot(*(b - a)) / 25.0), 1)
        q = a + np.linspace(0.0, 1.0, k + 1)[:, None] * (b - a)
        return any((_outside(q, t["at"], t["in"], t["w"], t["d"]) < 25.0).any() for t in self.lots if np.hypot(*(t["at"] - a)) < np.hypot(*(b - a)) + 900.0)

    def _price(self, a, b):
        k = max(int(np.hypot(*(b - a)) / (0.5 * self.m)), 1)
        q = a + np.linspace(0.0, 1.0, k + 1)[:, None] * (b - a)
        i, j = self.L.sample(q[:, 0], q[:, 1])
        return float(self.cost[np.clip(i // GRID, 0, self.n - 1).astype(int), np.clip(j // GRID, 0, self.n - 1).astype(int)].mean() * np.hypot(*(b - a)) / self.m)

    def way(self, start):
        """The corners of a line from a plant (its lot, or a place) to the best town, and that town's name."""
        best = None
        for start in sides(start, 42.0) if isinstance(start, dict) else [np.asarray(start, dtype=float)]:
            a, b = self._cell(start)
            dist, back = dijkstra(self.graph, directed=False, indices=a * self.n + b, return_predecessors=True, limit=300.0)
            for city, name, cells in self.goals:
                k = cells[int(dist[cells].argmin())]
                c = float(dist[k]) * (1.0 if city else 1.6) + (0.0 if city else 25.0)
                if np.isfinite(c):
                    c += 3.0 * self.crosses(start, self.p[k])
                    if best is None or c < best[0]:
                        best = c, int(k), name, start, back
        if best is None or best[0] > 260.0:
            return None
        start, back = best[3:]
        k, line = best[1], []
        while k >= 0 and len(line) < 5000:
            line.append(k)
            k = int(back[k])
        p = np.concatenate([[start], self.p[line[::-1]][1:]]) if len(line) > 1 else np.array([start, self.p[best[1]]])
        price = np.r_[0.0, np.cumsum([self._price(p[k], p[k + 1]) for k in range(len(p) - 1)])]
        out, k = [0], 0
        while k < len(p) - 1:
            n = len(p) - 1
            while n > k + 1 and (self._price(p[k], p[n]) > 1.12 * (price[n] - price[k]) + 0.3 or self.crosses(p[k], p[n])):
                n -= max((n - k) // 12, 1)
            out.append(max(n, k + 1))
            k = out[-1]
        return p[out], best[2]

    def towers(self, corners, others):
        """Where the towers stand along a line of corners."""
        L = self.L
        tree = cKDTree(others) if len(others) else None

        def good(q):
            ok = _free(L, q, 26.0, self.houses, 17.0, 0.6)
            if tree is not None:
                ok &= tree.query(q)[0] > 24.0
            return ok
        ring = [np.zeros((1, 2))] + [r * np.array([_unit(t) for t in np.arange(0.0, 6.2, 0.785)]) for r in (18.0, 36.0, 54.0, 75.0, 95.0)]
        out = []
        for k in range(len(corners)):
            q = corners[k] + np.concatenate(ring)
            ok = np.nonzero(good(q))[0]
            if len(ok):
                out.append((q[ok[0]], k))
        if len(out) < 2:
            return []
        line = [out[0][0]]
        for (a, _), (b, _) in zip(out[:-1], out[1:]):
            length = float(np.hypot(*(b - a)))
            n = max(int(np.ceil(length / SPAN)), 1)
            along = (b - a) / max(length, 1e-9)
            for t in range(1, n):
                c = a + along * (length * t / n)
                q = c + np.array([0.0, 15.0, -15.0, 30.0, -30.0, 45.0, -45.0, 60.0, -60.0, 80.0, -80.0])[:, None] * along
                ok = np.nonzero(good(q))[0]
                if len(ok):
                    line.append(q[ok[0]])
            line.append(b)
        # The wires hang over the ground: another tower where a hill comes too near.
        for _ in range(3):
            more = []
            for a, b in zip(line[:-1], line[1:]):
                more.append(a)
                length = float(np.hypot(*(b - a)))
                if length < 90.0:
                    continue
                t = np.linspace(0.0, 1.0, max(int(length / 20.0), 4))
                q = a + t[:, None] * (b - a)
                y = L.height(q)
                wire = y[0] + HANG + (y[-1] - y[0]) * t - 4.0 * sag(length) * t * (1.0 - t)
                low = np.where(np.minimum(t, 1.0 - t) * length > 40.0, wire - np.maximum(y, 0.0) - 7.0, 1.0)
                if low.min() < 0.0:
                    near = np.argsort(low)[:6]
                    ok = [k for k in near if low[k] < 1.0 and good(q[k:k + 1])[0]]
                    if ok:
                        more.append(q[ok[0]])
            more.append(line[-1])
            if len(more) == len(line):
                break
            line = more
        return line


def sag(length: float) -> float:
    """m a wire hangs through in the middle of a span: as the plugin's YardMesh."""
    return 8.0 * (length / SPAN) ** 2


def sides(t, off):
    """The middles of a lot's sides, `off` m from it: behind it first."""
    side = np.array([t["in"][1], -t["in"][0]])
    return [t["at"] - t["in"] * (0.5 * t["d"] + off), t["at"] + side * (0.5 * t["w"] + off), t["at"] - side * (0.5 * t["w"] + off), t["at"] + t["in"] * (0.5 * t["d"] + off) + side * 0.35 * t["w"]]


def _lines(L, built, sources, lots) -> list:
    """The lines from the plants (place, first tower, name) and a small substation at each town they come to."""
    if not sources:
        return []
    P = _Power(L, built)
    P.lots = lots
    if not P.goals:
        return []
    others = np.concatenate([v["houses"][:, :2] + (v["x"], v["z"]) for v in built if v["tier"] == SITE and len(v["houses"])] or [np.zeros((0, 2))])
    out, km = [], 0.0
    for start, name, key in sources:
        found = P.way(start)
        if found is None:
            continue
        corners, town = found
        line = P.towers(corners, others)
        if len(line) < 3:
            continue
        end = P.ended.get(town)
        if end is None:
            v = _Work(L, "power", f"{town} Substation", line[-1], P._cell(line[-1]))
            around = _Around(L, line[-1], [b for b in built if b["tier"] != SITE])
            around.bad |= around.road < 20.0
            lot = around.search(66.0, 52.0, 20.0, 4.5, 2.0, 700.0, face=1.0)
            if lot is not None:
                at, look, level = lot
                t = v.lot(at, look, 66.0, 52.0, round(level, 2))
                _close(L, at, look, 66.0, 52.0, 10.0)
                _reach(L, t, 0)
                _slabs(v, t, ground=1)
                yards.put(v, t, yards.FENCE, 65.0, 51.0, 0.0, 0.5)
                yards.put(v, t, yards.SUBSTATION, 50.0, 34.0, 0.0, 12.0)
                v.at = at
                end = P.ended[town] = t
                P.lots.append(t)
                out.append(v)
        if end is not None:
            q = [t for t in line if _outside(t[None], end["at"], end["in"], end["w"], end["d"])[0] > 80.0]
            end = min(sides(end, 26.0), key=lambda t: float(np.hypot(*(t - (q[-1] if q else line[0])))))
            line = P.towers(np.array([*q[-1:], end]), others)
            line = q[:-1] + line if len(line) >= 2 else q
        others = np.concatenate([others, np.array(line)])
        p = np.array(line)
        y = L.height(p)
        way = np.diff(p, axis=0)
        km += float(np.hypot(*way.T).sum()) / 1000.0
        way /= np.maximum(np.hypot(*way.T), 1e-9)[:, None]
        look = np.concatenate([way[:1], way[:-1] + way[1:], way[-1:]])
        look /= np.maximum(np.hypot(*look.T), 1e-9)[:, None]
        v = None
        for k in range(len(p)):
            if v is None or np.hypot(*(p[k] - v.at)) > 6000.0:
                v = _Work(L, "power", f"{name}: line to {town}", p[k], P._cell(p[k]))
                out.append(v)
            to = p[k + 1] - p[k] if k < len(p) - 1 else np.zeros(2)
            v.row(yards.PYLON, p[k], look[k], 9.0, 9.0, float(y[k]), float(y[k]) - 3.0, extra=(float(to[0]), float(to[1]), float(y[min(k + 1, len(p) - 1)])))
            _close(L, p[k], look[k], 9.0, 9.0)
    L.info["lineKm"] = round(km, 1)
    return out


# --- all of them ----------------------------------------------------------------------------------------------------------

def dams_of(L) -> list:
    """The dams, before any road is laid: villages' places without their crest's road (roads.Laying)."""
    out = []
    for s in L.civil.get("sites", []):
        if s["function"] != dams.FUNCTION or len(out) >= s["want"]:
            continue
        d = dams.refine(L, {"cell": s["at"][0], "cells": s["cells"], "level": s["level"]})
        if d is None:
            continue
        dx, dz, heading, w, deep, floor, low, floors = d["row"]
        rows = np.array([(dx, dz, heading, w, deep, floor, low, floors, yards.DAM, 0.5, d["crest"], s["flow"], d["river"])], dtype=np.float32)
        out.append({"name": s["name"][0], "square": [int(t) for t in s["at"][0]], "function": dams.FUNCTION, "tier": SITE, "people": 0, "temp": s["temp"][0], "dry": s["dry"][0], "x": d["x"], "z": d["z"],
                    "i0": d["i0"], "j0": d["j0"], "level": d["level"], "far": d["far"], "houses": rows, "made": d})
    return out


def _dam_yard(L, v) -> _Work | None:
    """A dam's road to its crest, the houses at its end and where its line starts."""
    d = v.pop("made")
    out = d["out"]
    axis = np.array([out[1], -out[0]])
    c = np.array([d["x"], d["z"]])
    top = d["water"] + dams.OVER
    for side in (1.0, -1.0):
        if not L.roads:
            break
        a = c + axis * side * (0.5 * d["crest"] + 11.0) + out * 7.0
        if L.spur(a, axis * side, top, 0, 60.0):
            break
    w = _Work(L, "power", v["name"], c, v["square"])
    for far in np.arange(90.0, 420.0, 30.0):
        for across in (0.0, 60.0, -60.0, 120.0, -120.0, 180.0, -180.0):
            q = c + out * (dams.THICK[0] + (top - d["bed"]) + far) + axis * across
            if _free(L, q, 0.0, None, 14.0, 0.45)[0]:
                w.power = q
                return w
    return None


MAKE = {
    "nuclear": lambda L, s, k, n, b: _plant(L, s, k, n, b, 500.0, 450.0, _nuclear),
    "coal": lambda L, s, k, n, b: _plant(L, s, k, n, b, 540.0, 470.0, _coal),
    "refinery": lambda L, s, k, n, b: _plant(L, s, k, n, b, 620.0, 400.0, _refinery),
    "dish": lambda L, s, k, n, b: _plant(L, s, k, n, b, 130.0, 150.0, _dish, ground=1, away=0.002),
    "port": _port, "pit": _pit, "oil": _oil, "wind": _wind, "solar": _solar, "lighthouse": _lighthouse,
    "lookout": lambda L, s, k, n, b: _single(L, s, k, n, b, "Fire lookout, tall", 1500.0, 260.0, 0.3, 4000.0),
    "mast": lambda L, s, k, n, b: _single(L, s, k, n, b, yards.MAST, 900.0, 120.0, 0.3, 2500.0),
}
LINES = ("nuclear", "coal", "wind", "solar", "refinery", "pit")


def lay(L, built, nearest) -> list:
    """The places of a region whose roads and villages are laid (L: roads.Laying); built: those, the dams among them."""
    out, sources, none = [], [], {}
    dams_, lots = [v for v in built if "made" in v], []
    _roads_tree(L)
    for v in dams_:
        w = _dam_yard(L, v)
        if w is not None:
            sources.append((w.power, v["name"], v["square"]))
    sites = {s["function"]: s for s in L.civil.get("sites", []) if s["function"] != dams.FUNCTION}
    count = {}
    for function in ("port", "nuclear", "refinery", "coal", "pit", "solar", "oil", "wind", "dish", "lighthouse", "lookout", "mast"):
        s = sites.get(function)
        if s is None:
            continue
        for spot, name in zip(s["at"], s["name"]):
            if count.get(function, 0) >= s["want"]:
                break
            before_, shut = len(L.roads), L.mult.copy()
            _roads_tree(L)
            v = MAKE[function](L, s, spot, name, built + out)
            if v is None:
                del L.roads[before_:]
                L.mult[:] = shut
                continue
            out.append(v.place())
            count[function] = count.get(function, 0) + 1
            lots += [t for t in v.lots]
            if function in LINES:
                sources.append((v.power, name, spot))
        if count.get(function, 0) < s["want"]:
            none[function] = s["want"] - count.get(function, 0)
    _roads_tree(L)
    more = _stations(L, built + out)
    count["fuel"] = len(more)
    out += [v.place() for v in more]
    _roads_tree(L)
    out += [v.place() for v in _lines(L, built + out, sources, lots)]
    L.info["sites"], L.info["siteless"] = {**({"hydro": len(dams_)} if dams_ else {}), **count}, none
    return out
