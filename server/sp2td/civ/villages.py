"""Villages, small towns and cities on the ground (stage C6a): their streets, the houses' places and the ground levelled for them.

A village stands on the road that reaches it (without one it has a street of its own): lanes leave the road, houses line both, and what it lives
on gives its form. The streets are roads like the others (roads.py lays them out in its own list). The ground under a village becomes one smooth
surface, kept as a grid of the block's own samples: a 30 m ground cannot hold a level place for each house, so a house stands on a foot. lay()
looks at the survey only; shape() depends on the place alone, so blocks, fine units and their neighbours agree. The net of streets of a city: cityplan.py.
"""
from __future__ import annotations

import struct

import numpy as np
from scipy import ndimage
from scipy.spatial import cKDTree

from .. import drainage as D, valleys
from ..blocks import BLOCK as SIDE
from . import airfields, settle, sites, yards

VERSION = 9  # goes up when a rule changes: the villages are laid again and only the ground under them changes

HOUSE, BARN, HALL, WORK, BLOCK, DEPOT = range(6)  # kinds of buildings; HALL: church, school or market, in the middle; WORK: what the place lives
# on; BLOCK, DEPOT: flats, offices and warehouses of cities; the kinds after these: yards.py
FUNCTIONS = (*settle.FUNCTIONS, settle.STOP, *sites.FUNCTIONS)  # indices are written in the files
TIERS = (settle.VILLAGE, settle.TOWN, settle.CITY, sites.SITE)
STREET, HALF = 2, (2.5, 4.0, 2.5, 4.0, 2.2, 3.0, 1.7, 10.5, 3.0, 4.5, 0.0, 2.6)  # as roads.KINDS
# Of the ordinary lots, m: width along the street, the house's own width and depth, from the street's edge to the house, room behind it; share of
# houses with a second floor; metres of a lane at most.
FORM = {
    "farming": ((26.0, 40.0), (9.0, 12.5), (8.0, 10.0), (8.0, 14.0), 24.0, 0.15, 160.0),
    "logging": ((17.0, 25.0), (8.0, 10.5), (7.0, 9.0), (6.0, 9.0), 12.0, 0.1, 140.0),
    "fishing": ((12.0, 17.0), (6.5, 9.5), (7.0, 10.0), (3.0, 5.5), 7.0, 0.25, 220.0),
    "mining": ((13.0, 14.5), (7.5, 8.0), (7.5, 8.0), (5.0, 5.0), 8.0, 0.0, 240.0),
    "quarrying": ((13.5, 16.0), (7.5, 8.5), (7.5, 8.5), (5.0, 6.0), 8.0, 0.0, 200.0),
    "trade": ((13.0, 18.0), (8.5, 12.5), (8.0, 11.0), (2.5, 5.0), 9.0, 0.5, 200.0),
    settle.STOP: ((26.0, 40.0), (9.0, 14.0), (8.0, 10.0), (10.0, 14.0), 14.0, 0.2, 0.0),
}
MOST = {settle.VILLAGE: 60, settle.TOWN: 170}  # houses
NEAR = 1100.0  # m from the place on the map to the middle of the village
WINDOW = 1950.0  # m looked at to each side of it
CELL = 10.0  # m between the samples of that
STEEP, STEEP_MINE = 0.16, 0.22  # ground nobody builds on
DROP = 1.8  # m of foot under a house at most (more for mines)
DROPS = {BLOCK: 3.0, DEPOT: 2.6}  # and under the large ones
OVER_SEA, OVER_WATER = 3.0, 1.5  # m
PLAIN = 2.0  # cells of 240 m from water in which the ground must lie OVER_WATER over it
GORGE, WALL, COURSE = 15.0, 0.35, 360.0  # the blocks cut a river down to its level: no village where the ground lies GORGE m over it, and WALL more for
#                                       each m beyond COURSE m from the middle of its 240 m cell, as far as the valley's walls may come
ROOM, UNTOUCHED = 50.0, 1.0  # m from a river as it will run, and from ground its valley changes by more than UNTOUCHED m
LANES_APART = 75.0  # m
TRIES, ELSEWHERE, ENOUGH = 5, 250.0, 0.7  # middles tried, m apart; the first with this share of its houses is taken, else the one with most
ACCESS = 5000.0  # m from a village that is on no road to the one its own joins, straight
OTHERS = 300.0  # m from another village's houses
GROW = 1.5  # native samples around the lots that lie on the village's surface
BANK = 4.0  # 1:4 beyond that
RIM = 300.0  # m from the region's border


def houses(people: int, tier: str) -> int:
    if tier == settle.CITY:
        from .cityplan import buildings
        return buildings(people)
    return int(np.clip(round(6.0 * (people / 100.0) ** 0.75), 5, MOST[tier]))


def _corners(x, z, sn, cs, w, d):
    """Of a rectangle around (x, z): w across and d along the unit vector (sn, cs)."""
    a, b = 0.5 * w * np.array([1.0, 1.0, -1.0, -1.0]), 0.5 * d * np.array([1.0, -1.0, -1.0, 1.0])
    return np.stack([x + a * cs + b * sn, z - a * sn + b * cs], 1)


def _apart(p, q) -> bool:
    """Whether two rectangles (corners in turn) do not overlap."""
    for r in (p, q):
        for e in (r[1] - r[0], r[2] - r[1]):
            n = np.array([-e[1], e[0]])
            a, b = p @ n, q @ n
            if a.max() <= b.min() or b.max() <= a.min():
                return True
    return False


def _outline(c):
    """Points around a rectangle, a few metres apart, and its middle."""
    out = [c.mean(0)[None]]
    for a, b in zip(c, np.roll(c, -1, 0)):
        n = max(int(np.hypot(*(b - a)) / 5.0), 1)
        out.append(a + (b - a) * (np.arange(n) / n)[:, None])
    return np.concatenate(out)


def _far(places, x, z):
    """m from each of a grid of places to the nearest of a few."""
    return cKDTree(places).query(np.column_stack([x.ravel(), z.ravel()]))[0].reshape(x.shape)


def _along(p):
    return np.r_[0.0, np.cumsum(np.hypot(*np.diff(p[:, :2], axis=0).T))]


class Waters:
    """Where the rivers will run in the blocks of a region. Its plan holds them to the blocks' edges only: inside, each block looks for the course on its
    own 30 m ground, up to a kilometre from the plan's cells. The same is done here on the survey, which finds nearly the same courses."""

    def __init__(self, layout, plans, u: int, v: int, ground, around: int):
        self.layout, self.plans, self.at, self.ground = layout, plans, (u, v), ground
        self.i0, self.j0 = (D.region_start(k) * D.CELL + 0.5 - 2.0 * around for k in (u, v))
        self.rim = around, around + D.N * D.CELL // 2 - 1  # beyond, the survey may not be there
        self.made: dict = {}
        self.gates: dict = {}
        try:
            self.edges = {k: plans.edge(*e) for k, e in D.region_edges(u, v).items()}
        except (AttributeError, OSError, ValueError):
            self.edges = {None: None}

    def get(self, key):
        return self.gates.get(key)

    def put(self, key, t, level):
        return self.gates.setdefault(key, (t, level))

    def block(self, bi: int, bj: int):
        """(water's level per sample, NaN on dry ground; how much the rivers change the ground; where lakes are), final m, or None."""
        if (bi, bj) not in self.made:
            self.made[bi, bj] = self._make(bi, bj)
        return self.made[bi, bj]

    def _make(self, bi, bj):
        m, r, c = valleys.M, D.block_start(bi), D.block_start(bj)
        if any(e is None for e in self.edges.values()) or (D.region_of(bi), D.region_of(bj)) != self.at:
            return None
        cells = self.plans.ground_window(r - m, r + D.SIDE + m, c - m, c + D.SIDE + m)
        if cells is None:
            return None
        s = self.layout.s
        i, j = np.meshgrid((bi * SIDE - SIDE // 2 + np.arange(SIDE + 1.0) - self.i0) / 2.0, (bj * SIDE - SIDE // 2 + np.arange(SIDE + 1.0) - self.j0) / 2.0, indexing="ij")
        i, j = np.clip(i, *self.rim), np.clip(j, *self.rim)
        h = (ndimage.map_coordinates(self.ground, [i, j], order=1, mode="nearest") / s.vertical_exaggeration).astype(np.float32)
        plan = valleys.block_plan(self.plans.region(*self.at), self.edges, cells, bi, bj, s.river_size, self.layout.spacing)
        out = valleys.carve(h, plan, self, self.layout.spacing, self.layout.seed)
        water = np.where(np.isfinite(out["lakes"]), out["lakes"], out["rivers"])
        return (water * s.vertical_exaggeration).astype(np.float32), ((out["height"] - h) * s.vertical_exaggeration).astype(np.float32), np.isfinite(out["lakes"])

    def whole(self):
        """The same for all the region at the survey's samples: (level, NaN on dry ground; how much the ground changes; lakes), or None where it isn't known."""
        first, k = D.region_start(self.at[0]) * D.CELL, SIDE // 2
        bi, bj = ((D.region_start(a) * D.CELL + SIDE // 2) // SIDE for a in self.at)
        n = D.N * D.CELL // SIDE
        level, change, lake = np.full((n * k, n * k), np.nan, np.float32), np.zeros((n * k, n * k), np.float32), np.zeros((n * k, n * k), bool)
        for a in range(n):
            for b in range(n):
                made = self.block(bi + a, bj + b)
                if made is None:
                    return None
                part = np.s_[a * k:a * k + k, b * k:b * k + k]
                fours = lambda q: q[:SIDE, :SIDE].reshape(k, 2, k, 2)
                level[part] = np.fmax.reduce(np.fmax.reduce(fours(made[0]), axis=3), axis=1)
                change[part] = fours(made[1]).mean((1, 3))
                lake[part] = fours(made[2]).any((1, 3))
        return level, change, lake

    def around(self, x, z):
        """The same at a grid of places, and where it is known."""
        i, j = np.rint(-z / self.layout.spacing).astype(int) + SIDE // 2, np.rint(x / self.layout.spacing).astype(int) + SIDE // 2
        bi, bj = i // SIDE, j // SIDE
        water, change, known = np.full(x.shape, np.nan), np.zeros(x.shape), np.zeros(x.shape, bool)
        for a in range(int(bi.min()), int(bi.max()) + 1):
            for b in range(int(bj.min()), int(bj.max()) + 1):
                at = (bi == a) & (bj == b)
                made = self.block(a, b) if at.any() else None
                if made is not None:
                    water[at], change[at], known[at] = made[0][i[at] - a * SIDE, j[at] - b * SIDE], made[1][i[at] - a * SIDE, j[at] - b * SIDE], True
        return water, change, known


class _Site:
    """The ground around one place, every CELL m (rows north to south)."""

    def __init__(self, L, place, wet, others):
        self.L, self.place = L, place
        self.x0, self.z0 = place["x"] - WINDOW, place["z"] + WINDOW
        n = int(2.0 * WINDOW / CELL) + 1
        x, z = np.meshgrid(self.x0 + np.arange(n) * CELL, self.z0 - np.arange(n) * CELL)
        self.g = ndimage.gaussian_filter(L.height(np.column_stack([x.ravel(), z.ravel()])).reshape(n, n), 2.5)
        gz, gx = np.gradient(self.g, CELL)
        self.up = np.stack([gx, -gz])  # uphill, per m of x and z
        self.slope = np.hypot(gx, gz)
        i, j = L.sample(x, z)
        k = L.n // D.N
        ci, cj = np.clip(np.floor((i + 0.5) / k).astype(int), 0, D.N - 1), np.clip(np.floor((j + 0.5) / k).astype(int), 0, D.N - 1)
        river, still, far, level, deep, course = wet
        self.water = (self.g < 0.5) | still[ci, cj]  # sea and lakes
        limit = STEEP_MINE if place["function"] in ("mining", "quarrying") else STEEP
        bad = (self.g < OVER_SEA) | still[ci, cj] | (self.slope > limit)
        by = ndimage.binary_dilation(river[ci, cj], iterations=2) | ((far[ci, cj] <= PLAIN) & (self.g < level[ci, cj] + OVER_WATER))
        by |= self.g > course[ci, cj] + GORGE + WALL * np.maximum(deep[ci, cj] * D.CELL * L.spacing - COURSE * L.big, 0.0)
        if L.waters is not None:
            water, change, known = L.waters.around(x, z)
            wet = np.isfinite(water)
            near = np.zeros(x.shape, bool)
            if wet.any():
                off, (a, b) = ndimage.distance_transform_edt(~wet, return_indices=True)
                near = (off * CELL < ROOM) | ((off * CELL < 240.0) & (self.g < water[a, b] + OVER_WATER))
            if (np.abs(change) > UNTOUCHED).any():
                near |= ndimage.distance_transform_edt(np.abs(change) <= UNTOUCHED) * CELL < 0.6 * ROOM
            by = np.where(known, near, by)
        self.brook = by & ~bad  # only a river is in the way
        bad |= by
        bad |= np.minimum(np.minimum(i, j), L.n - 1 - np.maximum(i, j)) * L.m < RIM * L.big
        for f in L.fields:
            if (f["x"] - place["x"]) ** 2 + (f["z"] - place["z"]) ** 2 > (WINDOW * 1.5 + f["length"]) ** 2:
                continue
            s, c = airfields._frame(f)
            u, v = (x - f["x"]) * s + (z - f["z"]) * c, (x - f["x"]) * c - (z - f["z"]) * s
            bad |= (np.abs(v) < f["half"] + 80.0) & (np.abs(u) < 0.5 * f["length"] + 700.0)  # the way in and out
            for u0, u1, v0, v1 in f["rects"]:
                bad |= np.hypot(u - np.clip(u, u0, u1), v - np.clip(v, v0, v1)) < 90.0
        for o in others:
            bad |= ((o - (place["x"], place["z"])) ** 2).sum(1).min() < (1.5 * WINDOW) ** 2 and _far(o, x, z) < OTHERS
        self.bad = bad
        self.open = ndimage.gaussian_filter((~bad).astype(np.float64), 16.0 if place["tier"] == settle.TOWN else 9.0)

    def cell(self, p):
        p = np.atleast_2d(p)
        i, j = np.rint((self.z0 - p[:, 1]) / CELL).astype(int), np.rint((p[:, 0] - self.x0) / CELL).astype(int)
        n = len(self.g)
        return np.clip(i, 0, n - 1), np.clip(j, 0, n - 1), (i > 0) & (j > 0) & (i < n - 1) & (j < n - 1)

    def good(self, p) -> np.ndarray:
        i, j, inside = self.cell(p)
        return inside & ~self.bad[i, j]

    def at(self, a, p):
        i, j, _ = self.cell(p)
        return a[i, j]

    def nearest(self, mask):
        """Distance to the nearest cell of the mask, and its place."""
        if not mask.any():
            return None
        d, (i, j) = ndimage.distance_transform_edt(~mask, return_indices=True)
        return d * CELL, lambda p: (lambda a, b: np.array([self.x0 + j[a, b] * CELL, self.z0 - i[a, b] * CELL]))(*(int(k[0]) for k in self.cell(p)[:2]))


class _Village:
    def __init__(self, L, place, site, nearest, tried):
        self.apart = ELSEWHERE
        self.L, self.p, self.nearest = L, place, nearest
        self.form = FORM[place["function"]]
        self.rng = np.random.default_rng([L.seed & 0xffffffff, 950, place["square"][0] & 0xffffffff, place["square"][1] & 0xffffffff])
        self.more = np.random.default_rng([L.seed & 0xffffffff, 951, place["square"][0] & 0xffffffff, place["square"][1] & 0xffffffff])  # for yards.py
        self.rows: list = []  # what stands on no lot
        self.site, self.tried = site, tried
        self.want = houses(place["people"], place["tier"])
        self.streets: list = []  # (road's index, m along it nearest to the middle, m from the middle to there, m of it to each side)
        self.lots: list = []  # dicts
        self.own: list = []  # roads made for it
        self.bases = None  # the roads it may stand on (None: any)
        self.joined = True  # to the region's roads
        self.goal = None  # the shore or the hillside it lives on
        self.kept = [k for k, r in enumerate(L.roads) if (np.hypot(r["p"][:, 0] - place["x"], r["p"][:, 1] - place["z"]) < 1.5 * WINDOW).any()]

    def _u(self, lo, hi):
        return lo + (hi - lo) * float(self.rng.random())

    def distance(self, p, roads=None):
        """m from places to the nearest edge of a road."""
        p = np.atleast_2d(np.asarray(p, dtype=np.float64))
        best = np.full(len(p), np.inf)
        for k in self.kept if roads is None else roads:
            q = self.L.roads[k]["p"]
            near = np.hypot(q[:, 0] - p[0, 0], q[:, 1] - p[0, 1]) < 400.0
            if not near.any():
                continue
            a, b = np.nonzero(near)[0][[0, -1]]
            d, _ = self.nearest(p[:, 0].copy(), p[:, 1].copy(), np.ascontiguousarray(q[max(a - 1, 0):b + 2]))
            best = np.minimum(best, d - HALF[self.L.roads[k]["kind"]])
        return best

    def reach(self) -> float:
        """m from the middle along a street that houses may stand."""
        return 800.0 if self.p["tier"] == settle.TOWN else 170.0 + 0.45 * self.want * self.form[0][1] * 0.8

    # --- where

    def anchor(self) -> bool:
        s, here = self.site, np.array([self.p["x"], self.p["z"]])
        function = self.p["function"]
        look = None
        if function == "fishing":
            look = s.nearest(s.water)
        elif function in ("mining", "quarrying"):
            look = s.nearest(s.slope > 0.3)
        best = None
        for k in self.kept if self.bases is None else self.bases:
            q = self.L.roads[k]["p"]
            d = np.hypot(q[:, 0] - here[0], q[:, 1] - here[1])
            ends = np.minimum(_along(q), _along(q)[-1] - _along(q))
            for t in self.tried:
                d = np.where(np.hypot(q[:, 0] - t[0], q[:, 1] - t[1]) < self.apart, np.inf, d)
            ok = (d < NEAR * self.L.big) & s.good(q[:, :2]) & (np.abs(q[:, 2] - s.at(s.g, q[:, :2])) < 3.0)
            if not ok.any():
                continue
            score = 2.0 * s.at(s.open, q[:, :2]) - d / 2500.0 - 0.1 * (ends < 60.0)
            if look is not None:
                score = score - np.minimum(s.at(look[0], q[:, :2]), 900.0) / 1200.0
            score = np.where(ok & (s.at(s.open, q[:, :2]) > 0.3), score, -np.inf)
            at = int(np.argmax(score))
            if np.isfinite(score[at]) and (best is None or score[at] > best[0]):
                best = float(score[at]), k, at
        if best is not None:
            _, k, at = best
            self.at = self.L.roads[k]["p"][at, :2].copy()
            self.streets.append([k, float(_along(self.L.roads[k]["p"])[at]), 0.0, 1e9])
        else:
            n = len(s.g)
            i, j = np.meshgrid(np.arange(n), np.arange(n), indexing="ij")
            d = np.hypot(s.x0 + j * CELL - here[0], s.z0 - i * CELL - here[1])
            x = np.column_stack([(s.x0 + j * CELL).ravel(), (s.z0 - i * CELL).ravel()])
            for t in self.tried:
                d = np.where(np.hypot(s.x0 + j * CELL - t[0], s.z0 - i * CELL - t[1]) < self.apart, np.inf, d)
            score = np.where((d < NEAR * self.L.big) & ~s.bad & (s.open > 0.3), s.open - d / 1500.0, -np.inf)
            if look is not None:
                score = score - np.minimum(look[0], 900.0) / 1200.0
            a = int(np.argmax(score))
            if not np.isfinite(score.ravel()[a]):
                return False
            self.at = x[a]
            up = s.at(np.moveaxis(s.up, 0, -1), self.at)[0]
            turn = self._u(0.0, np.pi)
            way = np.array([-up[1], up[0]]) / max(np.hypot(*up), 1e-9) if np.hypot(*up) > 0.01 else np.array([np.sin(turn), np.cos(turn)])
            half = float(np.clip(self.want * 0.3 * sum(self.form[0]) * 0.5 + 30.0, 70.0, 300.0))
            fore, back = self.walk(self.at, way, half, None), self.walk(self.at, -way, half, None)
            line = np.concatenate([back[:0:-1], fore])
            if (self.kept and self.distance(self.at)[0] < 150.0) or not self.street(line, None, None):
                return True  # nothing here
            q = self.L.roads[-1]["p"]
            k = int(np.argmin(np.hypot(*(q[:, :2] - self.at).T)))
            self.at = q[k, :2].copy()
            self.streets.append([len(self.L.roads) - 1, float(_along(q)[k]), 0.0, 1e9])
            self.joined = self.access(len(self.L.roads) - 1)
        if look is not None and float(self.site.at(look[0], self.at)[0]) < 900.0:
            self.goal = look[1](self.at)
        return True

    def access(self, own) -> bool:
        """The road from the village's own street to the nearest one of the region it can reach."""
        from .roads import KINDS, STUB
        L = self.L
        L.grade = KINDS[STREET].grade
        near = []
        for end in (0, -1):
            a = L.roads[own]["p"][end, :2]
            for k, r in enumerate(L.roads):
                if r["kind"] >= STREET:
                    continue
                q = r["p"]
                i, j = L.sample(q[:, 0], q[:, 1])
                d = np.where(np.minimum(np.minimum(i, j), L.n - 1 - np.maximum(i, j)) * L.m < 1.4 * STUB * L.big, np.inf, np.hypot(q[:, 0] - a[0], q[:, 1] - a[1]))
                at = int(np.argmin(d))
                if d[at] < ACCESS * L.big:
                    near.append((float(d[at]), end, k, at))
        cell = lambda p: (int(np.floor(-p[1] / (D.CELL * L.spacing))), int(np.floor(p[0] / (D.CELL * L.spacing))))
        for far, end, k, at in sorted(near)[:4]:
            q = L.roads[own]["p"]
            a, b = q[end, :2].copy(), L.roads[k]["p"][at, :2].copy()
            way = L._route([cell(a), cell(b)], a, b, k, max(1000.0, 0.5 * far / L.big), 500.0)
            p = None if way is None else L._curves(way, STREET, 1.0)
            if p is None:
                continue
            p = L._beside(p, L.roads[k]["p"], True)
            y = L._heights(p, [(p[0], None, (own, len(q) - 1 if end else 0)), (p[-1], None, (k, at))], STREET)
            L.roads.append({"kind": STREET, "p": np.ascontiguousarray(np.column_stack([p, y]))})
            self.kept.append(len(L.roads) - 1)
            return True
        return False

    # --- streets

    def walk(self, start, way, length, origin):
        """A lane from start: straight on as the ground allows, a little across the slope; it stops before what it cannot pass."""
        s, step = self.site, 10.0
        p, d = [np.asarray(start, dtype=np.float64)], np.asarray(way, dtype=np.float64)
        others = [k for k in self.kept if k != origin]
        for k in range(1, int(length / step) + 1):
            best = None
            for turn in (0.0, -0.12, 0.12, -0.24, 0.24):
                c, n = np.cos(turn), np.sin(turn)
                e = np.array([c * d[0] - n * d[1], n * d[0] + c * d[1]])
                q = p[-1] + step * e
                if k > 2 and not s.good(q + 12.0 * e)[0]:
                    continue
                climb = abs(float(s.at(s.up[0], q)[0] * e[0] + s.at(s.up[1], q)[0] * e[1]))
                cost = max(climb - 0.05, 0.0) * 10.0 + 1.5 * abs(turn) + 0.4 * (1.0 - float(e @ way))
                if climb < 0.13 and (best is None or cost < best[0]):
                    best = cost, q, e
            if best is None:
                break
            _, q, d = best
            if origin is not None and self.distance(q, [origin])[0] < min(0.6 * k * step - 5.0, 40.0):
                break
            if others and self.distance(q, others)[0] < LANES_APART * 0.75:
                break
            p.append(q)
        return np.array(p)

    def street(self, line, start, end) -> bool:
        """A road along the line. start, end: (road, point) it meets there, or None."""
        from .roads import _blur, _resample, STEP
        if len(line) < 2 or _along(line)[-1] < 55.0:
            return False
        p = _resample(_blur(_resample(line, 10.0), 2.0, 6), min(STEP, _along(line)[-1] / 4.0))
        self.L.grade = 0.12
        y = self.L._heights(p, [(p[0], None, start), (p[-1], None, end)], 0)
        if np.abs(y - self.L.height(p)).max() > 4.0:
            return False
        self.L.roads.append({"kind": STREET, "p": np.ascontiguousarray(np.column_stack([p, y]))})
        self.kept.append(len(self.L.roads) - 1)
        self.own.append(len(self.L.roads) - 1)
        return True

    def lanes(self):
        longest = self.form[6]
        town = self.p["tier"] == settle.TOWN
        many = int(np.clip((self.want - 6) // 9, 0, 5)) if not town else int(np.clip(self.want // 14, 3, 10))
        if longest <= 0.0 or not many:
            return
        road, s0 = self.streets[0][:2]
        q = self.L.roads[road]["p"]
        s = _along(q)
        junctions = [e for k in self.kept for e in (self.L.roads[k]["p"][0, :2], self.L.roads[k]["p"][-1, :2])]
        made: list = []  # (m along the road, side, road's index)
        spots = sorted(range(len(s)), key=lambda k: (abs(s[k] - s0), k))
        first = None
        if self.goal is not None:  # the first one leads to what the place lives on
            t = np.array([q[min(k + 1, len(q) - 1), :2] - q[max(k - 1, 0), :2] for k in range(len(q))])
            to = self.goal - q[:, :2]
            square = np.abs(t[:, 0] * to[:, 1] - t[:, 1] * to[:, 0]) / np.maximum(np.hypot(*t.T) * np.hypot(*to.T), 1e-9)
            near = [k for k in spots if abs(s[k] - s0) < 200.0 and square[k] > 0.8]
            first = near[0] if near else None
        if first is not None:
            spots = [first] + spots
        for k in spots:
            if len(made) >= many or abs(s[k] - s0) > (700.0 if town else self.reach()):
                break
            if s[k] < 25.0 or s[-1] - s[k] < 25.0 or abs(q[k, 2] - self.site.at(self.site.g, q[k, :2])[0]) > 3.0:
                continue
            if any(np.hypot(*(e - q[k, :2])) < 45.0 for e in junctions):
                continue
            t = q[min(k + 1, len(q) - 1), :2] - q[max(k - 1, 0), :2]
            t = t / max(np.hypot(*t), 1e-9)
            right = np.array([t[1], -t[0]])
            sides = [1, -1] if self.rng.random() < 0.5 else [-1, 1]
            if self.goal is not None:
                sides = sorted(sides, key=lambda a: -a * float(right @ (self.goal - q[k, :2])))
            for side in sides:
                if any(b == side and abs(a - s[k]) < LANES_APART for a, b, _ in made) or any(abs(a - s[k]) < 45.0 for a, _, _ in made):
                    continue
                length = longest * self._u(0.65, 1.0) * (1.3 if town else 1.0)
                if k == first and side == sides[0]:
                    length = min(max(length, float(np.hypot(*(self.goal - q[k, :2]))) - 25.0), 1.6 * longest)
                line = self.walk(q[k, :2], side * right, length, road)
                if self.street(line, (road, k), None):
                    made.append((float(s[k]), side, len(self.L.roads) - 1))
                    self.streets.append([len(self.L.roads) - 1, 0.0, abs(float(s[k]) - s0), 1e9])
                    junctions.append(q[k, :2])
                    break
        if town:  # behind the houses of the main street: from the end of a lane to the next one's
            for side in (1, -1):
                row = sorted(m for m in made if m[1] == side)
                for (s1, _, a), (s2, _, b) in zip(row, row[1:]):
                    p1, p2 = self.L.roads[a]["p"][-1, :2], self.L.roads[b]["p"][-1, :2]
                    d = np.hypot(*(p2 - p1))
                    if not 60.0 < d < 260.0:
                        continue
                    line = p1 + (p2 - p1) * np.linspace(0.0, 1.0, int(d / 10.0) + 1)[:, None]
                    if not self.site.good(line).all() or self.distance(line, [k for k in self.kept if k not in (a, b)]).min() < 45.0:
                        continue
                    ends = [np.array([1.0, 0.0])] * 2
                    for k, (r, o) in enumerate(((a, p2 - p1), (b, p1 - p2))):
                        e = self.L.roads[r]["p"]
                        ends[k] = (e[-1, :2] - e[-2, :2]) / max(np.hypot(*(e[-1, :2] - e[-2, :2])), 1e-9) @ (o / d)
                    if min(ends) < -0.6:  # nearly back along the lane
                        continue
                    if self.street(line, (a, len(self.L.roads[a]["p"]) - 1), (b, len(self.L.roads[b]["p"]) - 1)):
                        self.L.roads[-1]["link"] = True
                        self.streets.append([len(self.L.roads) - 1, 0.5 * d, abs(0.5 * (s1 + s2) - s0) + 90.0, 1e9])
        # Roads that meet the main one here are streets too.
        for k in self.kept:
            if k == road or k in self.own:
                continue
            e = self.L.roads[k]["p"]
            for end in (0, -1):
                d = np.hypot(*(e[end, :2] - self.at))
                if d < 250.0:
                    self.streets.append([k, 0.0 if end == 0 else float(_along(e)[-1]), float(d), 220.0])

    # --- houses

    def _row(self, street, side, outwards, w_of, deep_of, offset):
        """Lots along one side of a street from its point nearest to the middle, one after the other: (m from the middle, lot)."""
        k, s0, before, most = street
        q = self.L.roads[k]["p"]
        s = _along(q)
        half = HALF[self.L.roads[k]["kind"]]
        t, tries = 0.0, 0
        reach = min(most, self.reach())
        while t < reach and tries < 220:
            tries += 1
            w = w_of()
            m = s0 + outwards * (t + 0.5 * w + (2.0 if s0 > 0.0 else 0.0))
            if m < 0.0 or m > s[-1] + 0.3 * w:
                break
            a, b = np.clip([m - 6.0, m + 6.0], 0.0, s[-1])
            pa, pb = (np.array([np.interp(c, s, q[:, 0]), np.interp(c, s, q[:, 1])]) for c in (a, b))
            tan = (pb - pa) / max(np.hypot(*(pb - pa)), 1e-9)
            mid = np.array([np.interp(m, s, q[:, 0]), np.interp(m, s, q[:, 1])])
            right = np.array([tan[1], -tan[0]]) * side
            d = deep_of()
            c = mid + right * (half + offset + 0.5 * d)
            yield before + t + 0.5 * w, {"road": k, "along": float(m), "at": c, "in": -right, "w": w, "d": d, "half": half}
            t += w

    def _free(self, lot, margin) -> bool:
        c = _corners(*lot["at"], *lot["in"], lot["w"], lot["d"])
        if np.hypot(*(lot["at"] - self.at)) > 850.0:
            return False
        o = _outline(c)
        if not self.site.good(o).all() or self.distance(o).min() < margin:
            return False
        for other in self.lots:
            if np.hypot(*(other["at"] - lot["at"])) < 0.71 * (max(lot["w"], lot["d"]) + max(other["w"], other["d"])) * 1.01 and not _apart(c, other["corners"]):
                return False
        lot["corners"] = c
        return True

    def _put(self, lot, kind, w, d, setback, floors):
        """The building on a lot: w along the street, `setback` behind the lot's front."""
        at = lot["at"] + lot["in"] * (0.5 * lot["d"] - setback - 0.5 * d)
        lot.setdefault("houses", []).append({"kind": kind, "at": at, "in": lot["in"], "w": w, "d": d, "floors": floors, "seed": float(self.rng.random()), "setback": setback})

    def fill(self):
        wide, front, deep, set_, behind, upper, _ = self.form
        town = self.p["tier"] == settle.TOWN

        def rows(w_of, deep_of, offset=1.5):
            out = []
            for street in self.streets:
                for side in (1, -1):
                    for outwards in (1, -1):
                        out += [(cost, n, lot) for n, (cost, lot) in enumerate(self._row(street, side, outwards, w_of, deep_of, offset))]
            return [(cost, lot) for cost, _, lot in sorted(out, key=lambda t: (t[0], t[1], t[2]["at"][0]))]

        if self.want >= 14:
            for _, lot in rows(lambda: 30.0, lambda: 34.0):
                if self._free(lot, 1.2):
                    self._put(lot, HALL, 12.0, 20.0, 7.0, 2)
                    self.lots.append(lot)
                    break
        works = 1 + (self.want >= 30) + 2 * town
        far = lambda c: c[0] if self.p["function"] == settle.STOP else np.hypot(*(c[1]["at"] - self.goal)) if self.goal is not None else abs(c[0] - 6.0 * self.want)
        for c in sorted(rows(lambda: 44.0, lambda: 42.0), key=far):
            if not works:
                break
            if self._free(c[1], 1.2):
                if self.p["function"] == settle.STOP:
                    yards.station(self, c[1])
                else:
                    self._put(c[1], WORK, 24.0, 13.0, 16.0, 1)
                    yards.works(self, c[1], 24.0, 13.0, 16.0)
                self.lots.append(c[1])
                works -= 1
        yards.village(self, rows)
        n = 0
        spare = lambda: self._u(*wide) * (0.8 if town else 1.0)
        for cost, lot in rows(spare, lambda: self._u(*set_) + deep[1] + behind):
            if n >= self.want:
                break
            if not self._free(lot, 1.2):
                continue
            w, d = min(self._u(*front), lot["w"] - 3.0), self._u(*deep)
            setback = max(lot["d"] - behind - deep[1], 2.0)
            tall = upper + (0.45 * (1.0 - min(cost / 350.0, 1.0)) if town else 0.0)
            self._put(lot, HOUSE, w, d, setback, 1 + int(self.rng.random() < tall) + int(town and cost < 160.0 and self.rng.random() < 0.3))
            if self.p["function"] == "farming" and lot["w"] > 30.0 and self.rng.random() < 0.55:
                self._put(lot, BARN, 9.0, 13.0, setback + d + 5.0, 1)
            self.lots.append(lot)
            n += 1
        self.count = n

    def prune(self):
        """Takes away the lanes nobody lives on, and what lies behind the last house of a dead end."""
        roads = self.L.roads
        while True:
            for k in reversed(self.own):
                if self.streets[0][0] == k:
                    continue
                q = roads[k]["p"]
                used = [t["along"] + 0.5 * t["w"] for t in self.lots if t["road"] == k]
                if roads[k].get("link"):
                    if len(used) > 2:
                        continue
                    self.lots = [t for t in self.lots if t["road"] != k]
                    break
                ends = [o for o in self.own if o != k for e in (roads[o]["p"][0], roads[o]["p"][-1])
                        if np.hypot(q[:, 0] - e[0], q[:, 1] - e[1])[1:].min(initial=np.inf) < 1.0]
                if ends:  # others leave from it
                    continue
                if not used:
                    break
                s = _along(q)
                last = int(np.searchsorted(s, max(max(used), 40.0) + 6.0))
                joined = any(np.hypot(roads[o]["p"][:, 0] - q[-1, 0], roads[o]["p"][:, 1] - q[-1, 1]).min() < 1.0 for o in self.kept if o != k)
                if not joined and 3 < last < len(q) - 1:
                    roads[k]["p"] = np.ascontiguousarray(q[:last + 1])
            else:
                return
            del roads[k]
            down = lambda o: o - (o > k)
            self.own = [down(o) for o in self.own if o != k]
            self.kept = [down(o) for o in self.kept if o != k]
            self.streets = [[down(t[0]), *t[1:]] for t in self.streets if t[0] != k]
            for t in self.lots:
                t["road"] = down(t["road"])

    # --- the ground

    def ground(self) -> dict | None:
        """The village's surface on the native samples around it (grid) and how far each lies outside it, then each house's height."""
        from .roads import BANKS, DEEP, shape as roads_shape
        L, m = self.L, self.L.spacing
        c = np.concatenate([t["corners"] for t in self.lots])
        pad = GROW * m + BANKS * L.big + 2.0 * m
        x0, z0, x1, z1 = *(c.min(0) - pad), *(c.max(0) + pad)
        i0, j0 = int(np.floor(-z1 / m)), int(np.floor(x0 / m))
        n = max(int(np.ceil(-z0 / m)) - i0, int(np.ceil(x1 / m)) - j0) + 1
        x, z = np.meshgrid((j0 + np.arange(n)) * m, -(i0 + np.arange(n)) * m)
        p = np.column_stack([x.ravel(), z.ravel()])
        g = L.height(p).reshape(n, n)
        far = np.full(len(p), np.inf)
        for t in self.lots:
            d = p - t["at"]
            a, b = np.abs(d @ np.array([t["in"][1], -t["in"][0]])) - 0.5 * t["w"], np.abs(d @ t["in"]) - 0.5 * t["d"]
            far = np.minimum(far, np.hypot(np.maximum(a, 0.0), np.maximum(b, 0.0)))
        far = far.reshape(n, n) - GROW * m
        # As smooth as it can be between the ground there and the roads it lines; level where something large stands.
        want, pull = g.copy(), np.full((n, n), 0.15)
        for t in self.lots:
            if any(yards.level(h["kind"]) for h in t.get("houses", ())):
                d = p - t["at"]
                on = (np.abs(d @ np.array([t["in"][1], -t["in"][0]])) < 0.5 * t["w"] + 0.6 * m) & (np.abs(d @ t["in"]) < 0.5 * t["d"] + 0.6 * m)
                on = on.reshape(n, n)
                want[on], pull[on] = g[on].mean(), 2.0
        for k in self.kept:
            q = np.ascontiguousarray(L.roads[k]["p"])
            d, y = self.nearest(p[:, 0].copy(), p[:, 1].copy(), q)
            d, y = d.reshape(n, n), y.reshape(n, n)
            on = (d < 1.2 * m + 4.0) & (np.abs(y - g) < 4.0) & (pull < 1.0 / (0.05 + d / m))
            want[on], pull[on] = y[on] - DEEP, 1.0 / (0.05 + d[on] / m)
        s = want.copy()
        for _ in range(250):
            e = np.pad(s, 1, mode="edge")
            s = (pull * want + 0.25 * (e[:-2, 1:-1] + e[2:, 1:-1] + e[1:-1, :-2] + e[1:-1, 2:])) / (pull + 1.0)
        s = s.astype(np.float32)
        s = roads_shape([L.roads[k] for k in self.kept], s, np.zeros_like(s), i0, j0, 1.0, m).astype(np.float32)
        most = DROP * (1.4 if self.p["function"] in ("mining", "quarrying") else 1.0)
        rows = []
        alone = [({"w": h["w"], "d": h["d"]}, h) for h in self.rows]
        for t, h in [(t, h) for t in self.lots for h in t.get("houses", ())] + alone:
            if h["kind"] == yards.PIER:
                rows.append((h["at"][0] - self.at[0], h["at"][1] - self.at[1], float(np.arctan2(*h["in"])), h["w"], h["d"], 0.0, 0.0, 0, h["kind"], h["seed"], h["w"], h["d"], 0.0))
            else:
                a, b = np.meshgrid(np.linspace(-0.5, 0.5, 5) * h["w"], np.linspace(-0.5, 0.5, 5) * h["d"])
                xs = h["at"][0] + a * h["in"][1] + b * h["in"][0]
                zs = h["at"][1] - a * h["in"][0] + b * h["in"][1]
                y = surface(s, -zs / m - i0, xs / m - j0)
                if y.max() - y.min() > (DROPS.get(h["kind"], most) if h["kind"] <= DEPOT else yards.fall(h["kind"])):
                    continue
                rows.append((h["at"][0] - self.at[0], h["at"][1] - self.at[1], float(np.arctan2(*h["in"])), h["w"], h["d"], y.max() + 0.2, y.min(),
                             h["floors"], h["kind"], h["seed"], t["w"], t["d"], h.get("setback", 0.0)))
        if len(rows) < 3 or yards.counts(rows) < 3:
            return None
        return {"name": self.p["name"], "square": list(self.p["square"]), "function": self.p["function"], "tier": self.p["tier"], "people": self.p["people"],
                "temp": self.p.get("temp", 12.0), "dry": self.p.get("dry", 1.0), "x": float(self.at[0]), "z": float(self.at[1]),
                "i0": i0, "j0": j0, "level": s, "far": far.astype(np.float32), "houses": np.array(rows, dtype=np.float32)}


def surface(s, i, j):
    """Height of a ground of samples at fractional ones: the higher of its two triangles (split from south-west to north-east) and the smooth one."""
    a, b = np.clip(np.floor(i).astype(int), 0, s.shape[0] - 2), np.clip(np.floor(j).astype(int), 0, s.shape[1] - 2)
    y, x = i - a, j - b
    nw, ne, sw, se = (s[a + p, b + q].astype(np.float64) for p in (0, 1) for q in (0, 1))
    flat = np.where(x + y < 1.0, nw + x * (ne - nw) + y * (sw - nw), se + (1.0 - x) * (sw - se) + (1.0 - y) * (ne - se))
    return np.maximum(flat, (nw * (1 - x) + ne * x) * (1 - y) + (sw * (1 - x) + se * x) * y)


def water_of(plan: dict, vertical: float) -> tuple:
    """What _Site wants to know about the plan's water: its rivers, lakes and sea; how far (cells) and how high the nearest is; the same of the rivers alone."""
    still = plan["sea"] | (np.isfinite(plan["level"]) & (plan["kind"] > 0))
    river = ~still & (plan["q"] >= D.Q_MIN)
    level = np.where(plan["sea"], 0.0, np.where(river, np.minimum(plan["level"], plan["ground"] + 5.0), np.nan_to_num(plan["level"]))) * vertical
    far = np.full(still.shape, np.inf)
    if (still | river).any():
        far, (y, x) = ndimage.distance_transform_edt(~(still | river), return_indices=True)
        level = level[y, x]
    deep, course = np.full(still.shape, np.inf), np.full(still.shape, 1e9)
    if river.any():
        deep, (y, x) = ndimage.distance_transform_edt(~river, return_indices=True)
        course = (np.minimum(plan["level"], plan["ground"] + 5.0) * vertical)[y, x]
    # Where a river goes on in the cell across a corner, its course on the ground cuts through one of the two cells beside.
    a, b, c, d = river[:-1, :-1], river[:-1, 1:], river[1:, :-1], river[1:, 1:]
    cut = (a & d & ~b & ~c) | (b & c & ~a & ~d)
    river = river.copy()
    for part in (np.s_[:-1, :-1], np.s_[:-1, 1:], np.s_[1:, :-1], np.s_[1:, 1:]):
        river[part] |= cut
    return river, still, far, level, deep, course


def lay(L, plan: dict, vertical: float, nearest) -> list:
    """The villages of a region whose roads are laid (L: roads.Laying); their streets join its roads."""
    places = [p for p in L.civil["settlements"] if p["tier"] in TIERS]
    if not places:
        return []
    wet = L.wet = L.wet or water_of(plan, vertical)
    from .cityplan import City
    out, none, short, alone = [], [], 0, 0
    for p in sorted(places, key=lambda p: (-p["people"], p["square"])):
        site = _Site(L, p, wet, [q["houses"][:, :2] + np.array([q["x"], q["z"]]) for q in out])
        best, tried, first, want = None, [], len(L.roads), houses(p["people"], p["tier"])
        for _ in range(TRIES):
            v = (City if p["tier"] == settle.CITY else _Village)(L, p, site, nearest, tried)
            if not v.anchor():
                break
            tried.append(v.at)
            if v.streets:
                v.lanes()
                v.fill()
                v.prune()
            made = v.ground() if v.lots else None
            worth = yards.counts(made["houses"]) * (1.0 if v.joined else 0.4) if made is not None else 0.0
            if made is not None and (best is None or worth > best[2]):
                best = made, L.roads[first:], worth, v
            del L.roads[first:]
            if best is not None and best[2] >= ENOUGH * want:
                break
        if best is None:
            none.append(p["name"])
            continue
        short += yards.counts(best[0]["houses"]) < 0.6 * want
        out.append(best[0])
        L.roads += best[1]
        alone += not best[3].joined
        for t in best[3].lots:  # no later road goes through them
            i, j = (int(np.rint(k)) for k in L.sample(*t["at"]))
            if 0 <= i < L.n and 0 <= j < L.n:
                L.mult[i, j] = 0.0
    L.info["villages"], L.info["noRoom"], L.info["small"], L.info["alone"] = len(out), none, short, alone
    L.info["houses"] = sum(yards.counts(v["houses"]) for v in out)
    L.info["pieces"] = sum(len(v["houses"]) for v in out) - L.info["houses"]
    return out


# --- the ground --------------------------------------------------------------------------------------------------------

def shape(villages: list, h: np.ndarray, level: np.ndarray, i0: float, j0: float, step: float, spacing: float) -> np.ndarray:
    """h with the villages' ground (as roads.shape: h[a, b] at native px (i0 + a * step, j0 + b * step), level of the water). h itself when nothing
    changes."""
    from .roads import BANKS, STEEPER, _bed, larger, riverside
    big = larger(spacing)
    out = h
    for v in villages:
        if v["function"] == "hydro":  # dams.ground()
            continue
        n = len(v["level"]) - 1
        a, b = max(int(np.ceil((v["i0"] - i0) / step)), 0), min(int(np.floor((v["i0"] + n - i0) / step)), h.shape[0] - 1)
        c, d = max(int(np.ceil((v["j0"] - j0) / step)), 0), min(int(np.floor((v["j0"] + n - j0) / step)), h.shape[1] - 1)
        if a > b or c > d:
            continue
        i, j = np.meshgrid(i0 + np.arange(a, b + 1) * step - v["i0"], j0 + np.arange(c, d + 1) * step - v["j0"], indexing="ij")
        far = np.full(h.shape, np.inf)
        lev = np.zeros(h.shape)
        far[a:b + 1, c:d + 1] = ndimage.map_coordinates(v["far"].astype(np.float64), [i, j], order=1)
        lev[a:b + 1, c:d + 1] = ndimage.map_coordinates(v["level"].astype(np.float64), [i, j], order=1)
        far[far >= BANKS * big] = np.inf
        if out is h:
            out = np.array(h, dtype=np.float32)
        _bed(out, level, riverside(h, level, step * spacing, big), far, lev, np.zeros(h.shape), step * spacing, BANKS * big, STEEPER * big, BANK)
    return h if out is h or np.array_equal(out, h) else out


def places(villages: list) -> set:
    """The blocks whose ground the villages may change."""
    out = set()
    for v in villages:
        n = len(v["level"]) - 1
        k = lambda t: (t + SIDE // 2) // SIDE
        out.update((a, b) for a in range(k(v["i0"]), k(v["i0"] + n) + 1) for b in range(k(v["j0"]), k(v["j0"] + n) + 1))
    return out


# --- files --------------------------------------------------------------------------------------------------------------

MAGIC = b"SP2V"
COLUMNS = yards.ROW  # of a house: x, z (from the village's middle), heading its front looks to (radians), width, depth, height of the floor, lowest
#               ground under it, floors, kind, luck (0..1), its lot's width and depth, from the lot's front to the house's
_HEAD = struct.Struct("<2d7i2f")


def pack(u: int, v: int, villages: list) -> bytes:
    """MAGIC, int32 version, u, v, villages; per village the middle x, z (float64), int32 function, tier, people, houses, i0, j0, n of its ground, float32
    temperature and dryness, int32 length of the name and the name (UTF-8), float32 houses x COLUMNS, n x n heights, n x n metres outside it."""
    out = [MAGIC, struct.pack("<4i", VERSION, u, v, len(villages))]
    for q in villages:
        name = q["name"].encode("utf-8")
        out.append(_HEAD.pack(q["x"], q["z"], FUNCTIONS.index(q["function"]), TIERS.index(q["tier"]), q["people"], len(q["houses"]), q["i0"], q["j0"],
                              len(q["level"]), q["temp"], q["dry"]))
        out.append(struct.pack("<3i", len(name), *q["square"]) + name)
        out += [np.asarray(q[k], dtype="<f4").tobytes() for k in ("houses", "level", "far")]
    return b"".join(out)


def unpack(data: bytes) -> list:
    version, _, _, count = struct.unpack_from("<4i", data, 4)
    if data[:4] != MAGIC or version != VERSION:
        raise ValueError("not a file of villages")
    at, out = 20, []
    for _ in range(count):
        x, z, function, tier, people, k, i0, j0, n, temp, dry = _HEAD.unpack_from(data, at)
        at += _HEAD.size
        length, si, sj = struct.unpack_from("<3i", data, at)
        at += 12
        if not (0 <= function < len(FUNCTIONS) and 0 <= tier < len(TIERS) and length >= 0 and k >= 0 and n > 1):
            raise ValueError("a damaged file of villages")
        name = data[at:at + length].decode("utf-8")
        at += length
        parts = []
        for shape_ in ((k, COLUMNS), (n, n), (n, n)):
            parts.append(np.frombuffer(data, "<f4", shape_[0] * shape_[1], at).reshape(shape_))
            at += 4 * shape_[0] * shape_[1]
        out.append({"name": name, "square": [si, sj], "function": FUNCTIONS[function], "tier": TIERS[tier], "people": people, "temp": temp, "dry": dry,
                    "x": x, "z": z, "i0": i0, "j0": j0, "houses": parts[0], "level": parts[1], "far": parts[2]})
    return out
