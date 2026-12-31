"""A region's plan: what each place offers, where people settled for it, the roads and the airports asked for."""
from __future__ import annotations

import numpy as np
from scipy import ndimage

from .. import biomes, drainage as D, geology, hydrology as H
from ..fastnoise import fbm, njit
from ..noise import smoothstep, u01
from . import farms, links, names, sites

FUNCTIONS = ("farming", "logging", "fishing", "mining", "quarrying", "trade")
SHARE = (0.34, 0.16, 0.15, 0.12, 0.09, 0.14)  # of the towns and villages, where the region has the places
STOP = "roadside"  # a settlement for the travellers only
CITY, TOWN, VILLAGE = "city", "town", "village"
PER_REGION = 45.0  # towns and villages in a region of land only, at density 1
APART_KM = 8.0  # between two of them, at density 1
SQUARE = links.SQUARE
SQUARES = links.PER_REGION
INSIDE = 5  # cells between a settlement and the border of its square: two are never closer than 2 km, across regions too
LEAST = 0.10  # site x resource a village needs
ROAD_MOST = 60.0  # km of level road a village gets, at density 1; further from everything it stays without one
STOP_KM = 40.0  # of a main road without a settlement before it gets a stop
AIRPORTS = 10.0  # in a region of land only, at density 1 (Brazil: one for 1600 km2)
# The smaller roads into the country, each growing out of those before it, until nothing worth reaching is far from one: the kind; km from a road that a
# place must be; km between two of them (cells: a power of two); how many of the places worth it get one.
RIBS_KM = 3.0, 6.5  # km between the side roads of a main or local one, which leave it square, one beside the other, where the land is flat and good
RIB_KM = 2.0, 24.0  # how long they are
GRID_KM = 3.2  # km between the roads of the open plains that were divided by the ruler, straight north and south, east and west
BRANCHES = (("farm", 5.0, 32, 1.5), ("farm", 2.4, 16, 1.1), ("track", 1.1, 8, 0.75))
METAL = [geology.CLASSES.index(c) for c in ("va", "vi", "vb", "pa", "pi", "pb", "mt")]
STONE = [geology.CLASSES.index(c) for c in ("ss", "sm", "sc", "ev", "pa")]


def _km(cell_m):
    """Cells in a game km."""
    return 1000.0 / cell_m


def fields(plan: dict, climate, layout, u: int, v: int) -> dict:
    """The 240 m fields of a region: site quality, and how much of each function's resource a cell has (0..1)."""
    N = D.N
    vert = layout.s.vertical_exaggeration
    cell = D.CELL * layout.spacing
    g = plan["ground"].astype(np.float64) * vert
    sea = plan["sea"]
    lake = np.isfinite(plan["level"]) & (plan["kind"] > 0)
    fresh_lake = lake & (plan["kind"] == D.OPEN)
    land = ~sea & ~lake
    q = np.where(land, plan["q"], 0.0).astype(np.float64)
    river = q >= D.Q_MIN
    gy, gx = np.gradient(np.maximum(g, 0.0), cell)
    slope = np.degrees(np.arctan(ndimage.uniform_filter(np.hypot(gx, gy), 3)))

    def dist(mask):  # km
        return ndimage.distance_transform_edt(~mask) * cell / 1000.0 if mask.any() else np.full(mask.shape, 1e6)

    # height above the river a cell drains to: flood plains
    big = river & (q >= 20.0)
    idx = np.arange(N * N)
    nxt = idx.copy()
    rc = plan["rcv"].ravel()
    for k, (a, b) in enumerate(H.D8):
        w = np.nonzero(rc == k)[0]
        ni, nj = w // N + a, w % N + b
        ok = (ni >= 0) & (nj >= 0) & (ni < N) & (nj < N)
        nxt[w[ok]] = ni[ok] * N + nj[ok]
    stop = (big | lake | sea).ravel()
    nxt[stop] = idx[stop]
    for _ in range(15):
        nxt = nxt[nxt]
    level = np.where(lake, np.nan_to_num(plan["level"]) * vert, np.where(sea, 0.0, g)).ravel()
    above = (g.ravel() - level[nxt]).reshape(N, N)
    wet_end = (big | lake | sea).ravel()[nxt].reshape(N, N)
    dry = np.where(wet_end, smoothstep(1.0, 4.0, above), 1.0) * smoothstep(1.0, 4.0, g)

    sea_mean, tstd, rain, cv = climate
    temp = sea_mean - biomes.LAPSE * np.maximum(g, 0.0)
    grow = biomes.growth(temp, tstd, rain, cv)
    to_fresh = dist(river | fresh_lake)
    water = np.maximum(1.0 - smoothstep(0.24, 1.6, to_fresh), 0.3)
    arid = np.maximum(1.0 - smoothstep(2.0, 8.0, grow["dry"]), 0.6 * (1.0 - smoothstep(0.24, 1.0, to_fresh)))
    live = smoothstep(30.0, 120.0, grow["season"]) * arid * (1.0 - grow["snow"])
    site = np.where(land & ~river, (1.0 - smoothstep(3.0, 10.0, slope)) * dry * water * live, 0.0)

    k = lambda km: max(int(round(km * 1000.0 / cell)) | 1, 3)
    soil = land * (1.0 - smoothstep(2.0, 7.0, slope)) * (1.0 - smoothstep(1.2, 3.0, grow["dry"])) * smoothstep(130.0, 200.0, grow["season"])
    soil = soil * (0.75 + 0.25 * (1.0 - smoothstep(0.5, 4.0, to_fresh)))
    farming = smoothstep(0.1, 0.7, ndimage.uniform_filter(soil, k(3.0)))
    logging = smoothstep(0.35, 0.95, ndimage.uniform_filter(np.where(land, np.minimum(grow["trees"] / 0.6, 1.0), 0.0), k(6.0)))
    share = ndimage.uniform_filter((~sea).astype(np.float64), k(5.0), mode="nearest")
    bay = smoothstep(0.45, 0.6, share) * (1.0 - smoothstep(0.85, 0.97, share))
    fishing = bay * (1.0 - smoothstep(0.5, 1.2, dist(sea)))
    label, n = ndimage.label(fresh_lake)
    if n:
        large = np.bincount(label.ravel()) * (cell / 1000.0) ** 2 >= 8.0
        large[0] = False
        fishing = np.maximum(fishing, 0.7 * (1.0 - smoothstep(0.4, 1.0, dist(large[label]))))

    at = (np.arange(0, N, 4) + 2.0) * D.CELL * layout.spacing / 1000.0
    x0, z0 = (D.region_start(k) * D.CELL * layout.spacing / 1000.0 for k in (v, u))
    xk, zk = np.meshgrid(x0 + at, -(z0 + at))
    rock = np.repeat(np.repeat(layout.geology.classes(xk, zk, bedrock=True)[1].reshape(xk.shape), 4, 0), 4, 1)
    ore = np.repeat(np.repeat(fbm(xk / 14.0, zk / 14.0, layout.seed, 920, 2), 4, 0), 4, 1)  # not every mountain holds a mine
    hills = land & (slope > 7.0)
    lode = hills & np.isin(rock, METAL)
    mining = (1.0 - smoothstep(1.0, 4.5, dist(lode & (ore > 0.05)))) * smoothstep(0.0, 0.15, ndimage.uniform_filter(lode.astype(np.float64), k(6.0)))
    face = hills & np.isin(rock, STONE)
    quarrying = 0.8 * (1.0 - smoothstep(0.8, 3.0, dist(face & (ore < 0.1)))) * smoothstep(0.0, 0.1, ndimage.uniform_filter(face.astype(np.float64), k(4.0)))

    # where goods change hands: river mouths, confluences and the banks of the region's largest rivers
    big_q = max(4.0, float(np.quantile(q[river], 0.985))) if river.any() else np.inf
    main = river & (q >= big_q)
    i, j = np.nonzero(plan["rcv"] >= 0)
    ti, tj = i + links.D8I[plan["rcv"][i, j]], j + links.D8J[plan["rcv"][i, j]]
    ok = (ti >= 0) & (tj >= 0) & (ti < N) & (tj < N)
    i, j, ti, tj = i[ok], j[ok], ti[ok], tj[ok]
    mouth = np.zeros((N, N), dtype=bool)
    s = river[i, j] & (q[i, j] >= 0.4 * big_q) & (sea | lake)[ti, tj]
    mouth[i[s], j[s]] = True
    feed = np.zeros((N, N), dtype=np.int64)
    s = river[i, j] & (q[i, j] >= 0.25 * big_q)
    np.add.at(feed, (ti[s], tj[s]), 1)
    meet = (feed >= 2) & river
    near = lambda mask: 1.0 - smoothstep(0.7, 2.5, dist(mask))
    trade = np.maximum.reduce([near(mouth), 0.9 * near(meet), 0.55 * near(main)])
    return {"site": site, "land": land, "sea": sea, "lake": lake, "river": river, "q": q, "g": g, "slope": slope, "dry": dry,
            "value": np.stack([farming, logging, fishing, mining, quarrying, trade]), "mouth": near(mouth), "main": near(main | meet),
            "cell": cell, "temp": temp, "arid": grow["dry"], "season": grow["season"], "to_fresh": to_fresh,
            "sediment": np.isin(rock, sites.SEDIMENT)}


def _squares(a: np.ndarray) -> np.ndarray:
    """(16, 16, 22 x 22) the cells of each square a settlement may take."""
    s = a.reshape(SQUARES, SQUARE, SQUARES, SQUARE).transpose(0, 2, 1, 3)[:, :, INSIDE:-INSIDE, INSIDE:-INSIDE]
    return s.reshape(SQUARES, SQUARES, -1)


def _cell(a, b, k):
    n = SQUARE - 2 * INSIDE
    return a * SQUARE + INSIDE + k // n, b * SQUARE + INSIDE + k % n


def city_people(seed: int, si: int, sj: int, score: float) -> int:
    """The people of the city in a square: known from the coarse map alone."""
    n = 20e3 * 10.0 ** (0.4 * float(u01(seed, 940, si, sj)) + 0.6 * min(score, 1.0))
    digits = 10.0 ** max(np.floor(np.log10(n)) - 1, 1)
    return int(round(n / digits) * digits)


@njit(cache=True, nogil=True)
def _nearest2(p, q):
    """For each cell of p, the squared distance to the nearest one of q."""
    out = np.empty(len(p))
    for k in range(len(p)):
        best = 1 << 60
        for n in range(len(q)):
            d = (p[k, 0] - q[n, 0]) ** 2 + (p[k, 1] - q[n, 1]) ** 2
            if d < best:
                best = d
        out[k] = best
    return out


class Region:
    """One region being planned (make() returns the plan)."""

    def __init__(self, layout, options, u, v, plan, climate, cities, passages, gates, country, large=(), tracks=None):
        """cities: (square, square, score) of this region and those around it; passages: the ways of the city roads through the
        region, lists of ("city", square, square) and ("gate", key) ends; gates: key -> cell along the border or None; country: the keys
        of the country roads' gates; large: the passages between large cities; tracks: the gates of the railways."""
        self.layout, self.o, self.u, self.v = layout, options, u, v
        self.f = fields(plan, climate, layout, u, v)
        self.flow, self.plan = plan["rcv"].astype(np.int64), plan
        self.sites: list = []
        self.taken = np.zeros((D.N, D.N), dtype=bool)  # by the larger sites
        self.cell = self.f["cell"]
        self.km = _km(self.cell)  # cells in a km
        self.area = float(np.clip((self.cell / 240.0) ** 2, 0.3, 3.0))  # of the region against one at scale 1
        self.first = (D.region_start(u) // SQUARE, D.region_start(v) // SQUARE)
        self.cities, self.passages, self.gates, self.country, self.large = cities, passages, gates, country, set(large)
        self.tracks = tracks or {}
        self.places: list = []
        self.roads: list = []
        self.info = {"lostCities": 0, "brokenRoads": 0}

    # --- places

    def _add(self, tier, a, b, i, j, function, also=(), score=0.0):
        si, sj = int(a) + self.first[0], int(b) + self.first[1]
        self.places.append({"square": [si, sj], "cell": [int(i), int(j)], "tier": tier, "function": function, "also": list(also),
                            "score": float(score)})

    def _far(self, i, j, km) -> bool:
        r = km * self.km
        return all((p["cell"][0] - i) ** 2 + (p["cell"][1] - j) ** 2 >= r * r for p in self.places)

    def _far_cities(self, i, j, km) -> bool:
        """From the cities around the region (their squares' middles)."""
        r = km * self.km
        for si, sj, _ in self.cities:
            a, b = (si - self.first[0] + 0.5) * SQUARE, (sj - self.first[1] + 0.5) * SQUARE
            if (a - i) ** 2 + (b - j) ** 2 < r * r:
                return False
        return True

    def place_cities(self):
        f, value = self.f, self.f["value"]
        good = _squares(f["site"] * (1.0 + 0.6 * value[5] + 0.4 * value[2] + 0.3 * value[0]))
        poor = _squares(np.where(f["land"] & ~f["river"], 1e-3 / (1.0 + f["slope"]) * f["dry"], 0.0))
        label, _ = ndimage.label(~(f["sea"] | f["lake"]), structure=np.ones((3, 3)))
        size = np.bincount(label.ravel())
        size[0] = 0
        room = _squares(size[label])
        for si, sj, score in self.cities:
            a, b = si - self.first[0], sj - self.first[1]
            if not (0 <= a < SQUARES and 0 <= b < SQUARES):
                continue
            s = good[a, b] + poor[a, b]
            s = np.where(room[a, b] == room[a, b][s > 0.0].max(initial=0), s, 0.0)  # on the largest land there, not in a pocket roads cannot reach
            k = int(np.argmax(s))
            if s[k] <= 0.0:
                self.info["lostCities"] += 1
                continue
            i, j = _cell(a, b, k)
            order = np.argsort(-value[:, i, j] * (1.0, 0.8, 1.2, 0.9, 0.7, 1.3), kind="stable")
            self._add(CITY, a, b, i, j, FUNCTIONS[order[0]] if value[order[0], i, j] > 0.1 else "trade",
                      [FUNCTIONS[k] for k in order[1:3] if value[k, i, j] > 0.4], score)

    def place_villages(self):
        f, value, d = self.f, self.f["value"], self.o.villages
        if d <= 0.0:
            return
        most = PER_REGION * self.area * d * f["land"].mean()
        apart = APART_KM / max(d, 0.25) ** 0.5
        si, sj = np.meshgrid(np.arange(SQUARES) + self.first[0], np.arange(SQUARES) + self.first[1], indexing="ij")
        queues = []
        for k in range(len(FUNCTIONS)):
            hard = np.maximum(f["site"], 0.35 * np.sqrt(f["site"])) if k in (3, 4) else f["site"]  # a mine is where the ore is
            s = _squares(hard * value[k])
            at = s.argmax(-1)
            top = np.take_along_axis(s, at[..., None], -1)[..., 0] * (0.85 + 0.15 * u01(self.layout.seed, 930 + k, si, sj))
            a, b = np.nonzero(top >= LEAST)
            order = np.argsort(-top[a, b], kind="stable")
            queues.append([(int(a[o]), int(b[o]), int(at[a[o], b[o]]), float(top[a[o], b[o]])) for o in order])
        count = np.zeros(len(FUNCTIONS))
        used = {(p["square"][0] - self.first[0], p["square"][1] - self.first[1]) for p in self.places}
        n = 0
        while n < round(most) and any(queues):
            want = np.array([SHARE[k] * (n + 1) - count[k] if queues[k] else -np.inf for k in range(len(FUNCTIONS))])
            k = int(np.argmax(want))
            a, b, c, s = queues[k].pop(0)
            i, j = _cell(a, b, c)
            if (a, b) in used or not self._far(i, j, apart) or not self._far_cities(i, j, apart):
                continue
            used.add((a, b))
            rest = [FUNCTIONS[m] for m in np.argsort(-value[:, i, j], kind="stable") if m != k and value[m, i, j] > 0.5][:2]
            self._add(VILLAGE, a, b, i, j, FUNCTIONS[k], rest, s)
            count[k] += 1
            n += 1

    # --- roads

    def _grids(self):
        f = self.f
        self.block = np.ascontiguousarray(f["sea"] | f["lake"])
        self.price = np.ascontiguousarray(links.bridge_price(f["q"], self.layout.s.river_size))
        self.price[self.block] = 0.0
        self.road = np.zeros((D.N, D.N), dtype=np.bool_)

    def _way(self, sources, goal, most=1e12):
        dist, par, t = links.cheapest(self.f["g"], self.block, self.price, self.flow, self.road, np.asarray(sources, np.int64), goal,
                                      most, self.cell)
        return None if t < 0 else links.path_to(par, t)

    def _lay(self, kind, way, big=False):
        """Adds a road; the stretches where one already runs are left out."""
        i, j = way // D.N, way % D.N
        old = self.road[i, j]
        new = ~(old[1:] & old[:-1])
        self.road[i, j] = True
        start = None
        for k in range(len(new) + 1):
            if k < len(new) and new[k]:
                start = k if start is None else start
            elif start is not None:
                self.roads.append({"kind": kind, "cells": np.column_stack([i, j])[start:k + 1].tolist(), **({"big": True} if big else {})})
                start = None

    def _gate_cell(self, key):
        """The cell of this region a border's crossing leads to."""
        c = self.gates.get(key)
        if c is None:
            return None
        axis, a, b, _ = key
        if axis == "h":
            return (0 if a == self.u else D.N - 1) * D.N + c
        return c * D.N + (0 if b == self.v else D.N - 1)

    def main_roads(self):
        self.ends = [c for c in map(self._gate_cell, self.country) if c is not None and not self.block.flat[c]]
        if self.o.roads <= 0.0:
            return
        at = {tuple(p["square"]): p["cell"][0] * D.N + p["cell"][1] for p in self.places if p["tier"] == CITY}
        for ends in sorted(self.passages, key=lambda e: e not in self.large):
            cells = [at.get(e[1:]) if e[0] == "city" else self._gate_cell(e[1]) for e in ends]
            here = [c for c in cells if c is not None]
            if len(here) == 2:
                goal = np.zeros((D.N, D.N), dtype=np.bool_)
                goal[here[1] // D.N, here[1] % D.N] = True
                way = self._way(here[:1], goal)
                if way is not None:
                    self._lay("main", way, ends in self.large)
                    continue
            self.info["brokenRoads"] += 1
            self.ends += [c for c, e in zip(cells, ends) if c is not None and e[0] == "gate"]  # led to the nearest road instead

    def stops(self):
        """Along the main roads where nobody lives: a stop every STOP_KM."""
        if self.o.villages <= 0.0:
            return
        used = {(p["square"][0] - self.first[0], p["square"][1] - self.first[1]) for p in self.places}
        for r in [r for r in self.roads if r["kind"] == "main"]:
            c = np.array(r["cells"])
            gone = 0.0
            for k in range(1, len(c)):
                gone += float(np.hypot(*(c[k] - c[k - 1]))) / self.km
                i, j = c[k]
                if not self._far(i, j, 6.0) or not self._far_cities(i, j, 6.0):
                    gone = 0.0
                a, b = i // SQUARE, j // SQUARE
                inside = all(INSIDE <= m % SQUARE < SQUARE - INSIDE for m in (i, j))
                if gone >= STOP_KM and inside and (a, b) not in used and self.f["slope"][i, j] < 8.0 and not self.f["river"][i, j]:
                    self._add(VILLAGE, a, b, i, j, STOP)
                    used.add((a, b))
                    gone = 0.0

    def local_roads(self):
        """Joins what is not connected yet, the nearest first, as long as it is worth it."""
        if self.o.roads <= 0.0:
            for p in self.places:
                p["road"] = False
            return
        most = ROAD_MOST * 1000.0 * self.o.roads
        start = [p["cell"][0] * D.N + p["cell"][1] for p in self.places] + self.ends
        nodes = self.road.copy()
        for c in start:
            nodes[c // D.N, c % D.N] = True
        waiting = list(range(len(start)))
        # Each place in turn: from everything it is joined to already to the nearest road or place that is not.
        for _ in range(3):
            again = []
            for k in waiting:
                label, _n = ndimage.label(self.road, structure=np.ones((3, 3)))
                own = label[start[k] // D.N, start[k] % D.N]
                mine = np.nonzero(label.ravel() == own)[0] if own else np.array([start[k]])
                if own and own == self._largest(label):
                    continue
                goal = nodes.copy()
                goal.ravel()[mine] = False
                goal.ravel()[start[k]] = False
                way = self._way(mine, goal, most if k < len(self.places) else max(most, 2000.0 * ROAD_MOST))
                if way is not None:
                    self._lay("local", way)
                    nodes |= self.road
                    again.append(k)
            waiting = again
            if not waiting:
                break
        self.info["deadEnds"] = sum(not self.road[c // D.N, c % D.N] for c in self.ends)
        for p in self.places:
            p["road"] = bool(self.road[p["cell"][0], p["cell"][1]])

    @staticmethod
    def _largest(label):
        n = np.bincount(label.ravel())
        n[0] = 0
        return int(n.argmax())

    def _mains(self):
        out = np.zeros((D.N, D.N), dtype=np.bool_)
        for r in self.roads:
            if r["kind"] == "main":
                out[tuple(np.array(r["cells"]).T)] = True
        return out

    def pave(self):
        """The country roads that lead from a town to the main roads are asphalt too."""
        main = self._mains()
        used = np.zeros((D.N, D.N), dtype=bool)
        dirt = np.ascontiguousarray(~self.road)
        for p in self.places:
            if p["tier"] == VILLAGE or not p["road"] or not main.any():
                continue
            dist, par, t = links.cheapest(self.f["g"], dirt, self.price, self.flow, self.road, np.array([p["cell"][0] * D.N + p["cell"][1]]), main, 1e12, self.cell)
            if t >= 0:
                way = links.path_to(par, t)
                used[way // D.N, way % D.N] = True
        for r in self.roads:
            r["paved"] = r["kind"] == "main" or bool(used[tuple(np.array(r["cells"]).T)].mean() > 0.6)

    def branches(self):
        """Roads into the land between: branches off every road, smaller ones off those and tracks at last, many where the soil is good and people are near,
        some in the forests and by the mines, few or none in the wild (but for the parts of the world whose far land is farmed). They end in the land they
        are for. Those before stay as they are; self.road has all of them after this."""
        self.minor: list = []
        d, f, layout = self.o.roads, self.f, self.layout
        good, self.farmed_dry, self.graze = farms.land(f, layout, self.u, self.v)
        reach, self.home = farms.access(f, self.places, self.cities, self.first, self.road, SQUARE, self._mains())
        self.good, self.reach = good, reach
        N, km = D.N, self.cell / 1000.0
        self.square, self.clear, self.frontier = np.zeros((N, N), dtype=bool), np.ones((N, N), dtype=bool), np.zeros((N, N))
        if d <= 0.0:
            return
        r0, c0 = D.region_start(self.u), D.region_start(self.v)
        x, z = np.meshgrid((np.arange(N) + c0 + 0.5) * km, -(np.arange(N) + r0 + 0.5) * km)
        self.frontier = smoothstep(0.52, 0.62, fbm(x / farms.FRONTIER_KM, z / farms.FRONTIER_KM, layout.seed, 965, 2) * 0.5 + 0.5)
        worth = np.maximum(good * np.maximum(reach, 0.75 * self.frontier), 0.4 * f["value"][1] * np.maximum(reach, 0.3 + 0.4 * self.frontier))
        worth = np.maximum(worth, 0.5 * np.maximum(f["value"][3], f["value"][4]) * np.maximum(reach, 0.2))
        i, j = np.ogrid[:N, :N]
        for p in self.places:  # the houses need room
            far = {CITY: 3000.0, TOWN: 1300.0}.get(p["tier"], 700.0) / self.cell
            self.clear &= (i - p["cell"][0]) ** 2 + (j - p["cell"][1]) ** 2 > far * far
        self.clear &= ~self.taken
        block = self.block.copy()
        block[:4], block[-4:], block[:, :4], block[:, -4:] = True, True, True, True
        price = np.where(block | self.clear, self.price, np.maximum(self.price, 400.0))
        # Small roads wind a little even where the land is flat.
        ground = f["g"] + 14.0 * fbm(x / 1.7, z / 1.7, layout.seed, 966, 2)
        worth = np.where(block | ~self.clear | f["river"] | (f["slope"] > 11.0), 0.0, worth)
        self._ruled(worth, block, d)
        worth = np.where(self.square, 0.0, worth)
        self._ribs(worth, block, price, ground, d)
        for level, (kind, away, side, share) in enumerate(BRANCHES):
            if not self.road.any():
                return
            far = ndimage.distance_transform_edt(~self.road) * km
            n = N // side
            si, sj = np.meshgrid(np.arange(n) + r0 // side, np.arange(n) + c0 // side, indexing="ij")
            v = np.where(far >= away, worth, 0.0) * (0.7 + 0.3 * u01(layout.seed, 1020 + level, np.arange(r0, r0 + N)[:, None], np.arange(c0, c0 + N)[None]))
            v = v.reshape(n, side, n, side).transpose(0, 2, 1, 3).reshape(n, n, -1)
            at = v.argmax(-1)
            top = np.take_along_axis(v, at[..., None], -1)[..., 0]
            a, b = np.nonzero((top > 0.03) & (u01(layout.seed, 1030 + level, si, sj) < share * d * top))
            ends = [(float(far[p, q]), int(p), int(q)) for p, q in zip(a * side + at[a, b] // side, b * side + at[a, b] % side)]
            for _, p, q in sorted(ends):  # the nearest first, so that those beyond go on from them
                pad = int((3.0 * away + 4.0) / km)
                lo, hi = (max(p - pad, 0), max(q - pad, 0)), (min(p + pad, N), min(q + pad, N))
                box = np.s_[lo[0]:hi[0], lo[1]:hi[1]]
                w = hi[1] - lo[1]
                road = np.ascontiguousarray(self.road[box])
                if not road.any() or road[max(p - lo[0] - 2, 0):p - lo[0] + 3, max(q - lo[1] - 2, 0):q - lo[1] + 3].any():
                    continue
                _d, par, t = links.cheapest(np.ascontiguousarray(ground[box]), np.ascontiguousarray(block[box]), np.ascontiguousarray(price[box]), np.ascontiguousarray(self.flow[box]), road,
                                            np.array([(p - lo[0]) * w + q - lo[1]]), road, 5000.0 * away * max(d, 0.5), self.cell)
                if t < 0:
                    continue
                way = links.path_to(par, t)
                a_, b_ = way // w + lo[0], way % w + lo[1]
                self.road[a_, b_] = True
                self.minor.append({"kind": kind, "cells": np.column_stack([a_, b_]).tolist()})

    def _ruled(self, worth, block, d):
        """The plains divided by the ruler: self.square, and their straight roads (with "line", its two ends in m)."""
        N, m = D.N, self.cell
        f, seed = self.f, self.layout.seed
        r0, c0 = D.region_start(self.u), D.region_start(self.v)
        x, z = np.meshgrid((np.arange(N) + c0 + 0.5) * m / 95e3, -(np.arange(N) + r0 + 0.5) * m / 95e3)
        wide = max(int(round(7000.0 / m)) | 1, 3)
        flat = ndimage.uniform_filter(f["slope"] + 6.0 * (f["sea"] | f["lake"]), wide)
        open_ = smoothstep(0.35, 0.7, ndimage.uniform_filter(np.minimum(f["arid"], 5.0), wide)) * (1.0 - smoothstep(2.6, 4.5, flat))
        self.square = (fbm(x, z, seed, 969, 2) * 0.5 + 0.5) * open_ > 0.45
        if not self.square.any() or not self.road.any():
            return
        G = 1000.0 * GRID_KM
        lines = {}
        for axis in (0, 1):  # 0: north and south, at x = line * G
            first = (c0 if axis == 0 else -(r0 + N)) * m
            for line in range(int(np.ceil(first / G)), int(np.floor((first + N * m) / G)) + 1):
                start = (-(r0 + N) if axis == 0 else c0) * m
                for part in range(int(np.ceil(start / G)), int(np.floor((start + N * m) / G))):
                    along = (part + (np.arange(24) + 0.5) / 24.0) * G
                    a, b = (np.full(24, line * G), along) if axis == 0 else (along, np.full(24, line * G))
                    j, i = np.floor(a / m).astype(int) - c0, np.floor(-b / m).astype(int) - r0
                    if min(i.min(), j.min()) < 4 or max(i.max(), j.max()) >= N - 4:
                        continue
                    if block[i, j].any() or self.square[i, j].mean() < 0.6 or f["slope"][i, j].max() > 9.0 or (f["q"][i, j] > 60.0).any() or (~self.clear[i, j]).mean() > 0.4:
                        continue
                    if worth[i, j].mean() < 0.12 or float(u01(seed, 1050 + axis, line, part)) > 0.88 * min(0.5 + 0.5 * d, 1.1):
                        continue
                    lines.setdefault((axis, line), []).append(part)
        for (axis, line), parts in lines.items():
            for run in np.split(np.array(parts), np.nonzero(np.diff(parts) > 1)[0] + 1):
                lo, hi = float(run[0] * G), float((run[-1] + 1) * G)
                along = np.linspace(lo, hi, int((hi - lo) / m * 2) + 2)[1:-1]
                a, b = (np.full(len(along), line * G), along) if axis == 0 else (along, np.full(len(along), line * G))
                j, i = np.floor(a / m).astype(int) - c0, np.floor(-b / m).astype(int) - r0
                keep = np.r_[True, (np.diff(i) != 0) | (np.diff(j) != 0)]
                i, j = i[keep], j[keep]
                self.road[i, j] = True
                self.minor.append({"kind": "farm", "cells": np.column_stack([i, j]).tolist(), "line": [line * G, lo, line * G, hi] if axis == 0 else [lo, line * G, hi, line * G]})

    def _ribs(self, worth, block, price, ground, d):
        """The side roads of the country's larger ones, like a fish's bones: each goes on as long as the land is worth it."""
        N, km, seed = D.N, self.cell / 1000.0, self.layout.seed
        r0, c0 = D.region_start(self.u), D.region_start(self.v)
        there = np.argwhere(self.road)
        none = np.zeros((N, N), dtype=np.bool_)
        for r in sorted(self.roads, key=lambda r: (r["kind"] != "main", -len(r["cells"]))):
            c = np.array(r["cells"], dtype=np.float64)
            if len(c) < 12:
                continue
            s = np.r_[0.0, np.cumsum(np.hypot(*np.diff(c, axis=0).T))] * km
            line = ndimage.uniform_filter1d(c, 13, axis=0, mode="nearest")
            step = np.gradient(line, axis=0)
            step /= np.maximum(np.hypot(*step.T), 1e-9)[:, None]
            for side in (1.0, -1.0):
                at = 1.5
                while at < s[-1] - 1.0:
                    k = int(np.searchsorted(s, at))
                    a, b = (int(t) for t in c[k])
                    u = [float(u01(seed, 1040 + n, a + r0, (b + c0) * 2 + (side > 0))) for n in range(4)]
                    at += (RIBS_KM[0] + (RIBS_KM[1] - RIBS_KM[0]) * u[0]) / max(d, 0.4) ** 0.5
                    if u[1] > 0.9:
                        continue
                    lean = 0.3 * (u[2] - 0.5)
                    t = step[k]
                    out = np.array([-t[1], t[0]]) * side
                    out = out * np.cos(lean) + t * np.sin(lean)
                    # How far: neighbours reach about as far, some much less.
                    x, z = (b + c0) * km / 14.0, -(a + r0) * km / 14.0
                    most = RIB_KM[1] * float(np.clip(0.55 + 0.6 * fbm(np.array([x]), np.array([z]), seed, 967, 2)[0], 0.1, 1.0)) * (0.35 + 0.65 * u[3] ** 0.6)
                    far = np.arange(1, int(most / km) + 1)
                    p = np.rint(c[k] + far[:, None] * out).astype(int)
                    inside = np.cumprod((p >= 4).all(1) & (p < N - 4).all(1)).astype(bool)
                    p, far = p[inside], far[inside]
                    if len(p) < RIB_KM[0] / km:
                        continue
                    ok = np.cumprod(~block[p[:, 0], p[:, 1]] & (self.f["slope"][p[:, 0], p[:, 1]] < 9.0)).astype(bool)
                    p, far = p[ok], far[ok]
                    if len(p) < RIB_KM[0] / km:
                        continue
                    near = np.sqrt(_nearest2(p, there)) * km
                    ok = np.cumprod((near >= 1.7) | (far * km < 2.2)).astype(bool)
                    p = p[ok]
                    w = worth[p[:, 0], p[:, 1]]
                    good = np.nonzero(w > 0.1)[0]
                    if not len(good):
                        continue
                    gaps = np.nonzero(np.diff(np.r_[0, good]) * km > 2.5)[0]
                    last = good[gaps[0] - 1] if len(gaps) and gaps[0] else -1 if len(gaps) else good[-1]
                    if (last + 1) * km < RIB_KM[0] or w[:last + 1].mean() < 0.1 + 0.15 * u[1]:
                        continue
                    e = p[last]
                    pad = int(3.0 / km)
                    lo, hi = np.maximum(np.minimum(e, (a, b)) - pad, 0), np.minimum(np.maximum(e, (a, b)) + pad + 1, N)
                    box = np.s_[lo[0]:hi[0], lo[1]:hi[1]]
                    wide = int(hi[1] - lo[1])
                    goal = np.zeros(tuple(hi - lo), dtype=np.bool_)
                    goal[a - lo[0], b - lo[1]] = True
                    _d, par, t_ = links.cheapest(np.ascontiguousarray(ground[box]), np.ascontiguousarray(block[box]), np.ascontiguousarray(price[box]), np.ascontiguousarray(self.flow[box]),
                                                 np.ascontiguousarray(none[box]), np.array([(e[0] - lo[0]) * wide + e[1] - lo[1]]), goal, 3000.0 * (last + 1) * km + 3000.0, self.cell)
                    if t_ < 0:
                        continue
                    way = links.path_to(par, t_)
                    i, j = way // wide + lo[0], way % wide + lo[1]
                    hit = np.nonzero(self.road[i, j])[0]
                    n = int(hit[0]) + 1 if len(hit) else len(i)
                    i, j = i[:n], j[:n]
                    if n * km < RIB_KM[0]:
                        continue
                    self.road[i, j] = True
                    there = np.concatenate([there, np.column_stack([i, j])])
                    self.minor.append({"kind": "farm", "cells": np.column_stack([i, j]).tolist()})

    # --- sizes, names, airports

    def towns(self):
        """The best placed villages have grown: ports, crossroads, places with two livelihoods."""
        around = ndimage.convolve(self.road.astype(np.int64), np.ones((3, 3), dtype=np.int64), mode="constant")
        fork = ndimage.maximum_filter(np.where(self.road, around, 0) >= 4, 3)
        rank = []
        for k, p in enumerate(self.places):
            if p["tier"] != VILLAGE or p["function"] == STOP:
                continue
            i, j = p["cell"]
            s = p["score"] + 0.5 * len(p["also"]) + 0.8 * bool(fork[i, j]) + 0.6 * (p["function"] in ("trade", "fishing")) - 1.0 * (not p["road"])
            rank.append((-s, k))
        for _, k in sorted(rank)[:int(round(0.18 * len(rank)))]:
            self.places[k]["tier"] = TOWN

    def _people(self, p) -> int:
        if p["tier"] == CITY:
            return city_people(self.layout.seed, *p["square"], p["score"])
        lo, hi = {TOWN: (2e3, 20e3), VILLAGE: (100.0, 2e3)}[p["tier"]]
        r = float(u01(self.layout.seed, 940, *p["square"]))
        if p["function"] == STOP:
            hi = 400.0
        n = lo * (hi / lo) ** r
        digits = 10.0 ** max(np.floor(np.log10(n)) - 1, 1)
        return int(round(n / digits) * digits)

    def finish(self):
        for p in self.places:
            i, j = p["cell"]
            kind = ("mouth" if p["function"] == "trade" and self.f["mouth"][i, j] > 0.5 else
                    "crossing" if p["function"] == "trade" and self.f["main"][i, j] > 0.5 else
                    {"fishing": "port", "mining": "mine", STOP: "stop"}.get(p["function"], ""))
            p["name"] = names.name(self.layout.seed, *p["square"], "" if p["tier"] == CITY else kind)  # the map from afar knows no kinds
            p["people"] = self._people(p)
            p["temp"], p["dry"] = round(float(self.f["temp"][i, j]), 1), round(float(min(self.f["arid"][i, j], 99.0)), 2)  # for the houses' looks

    def airports(self):
        for p in self.places:
            p["airport"] = None
        d = self.o.airports
        if d <= 0.0:
            return
        most = max(int(round(AIRPORTS * self.area * d * self.f["land"].mean())), 1)
        near = 1.0 / max(d, 0.25) ** 0.5
        have = [((si - self.first[0] + 0.5) * SQUARE, (sj - self.first[1] + 0.5) * SQUARE, "regional") for si, sj, _ in self.cities
                if not (0 <= si - self.first[0] < SQUARES and 0 <= sj - self.first[1] < SQUARES)]
        rough = ndimage.uniform_filter(self.f["slope"], max(int(4.0 * self.km) | 1, 3))
        n = 0

        def far(p, km, kinds=None):
            i, j = p["cell"]
            return all((i - a) ** 2 + (j - b) ** 2 >= (km * self.km) ** 2 for a, b, k in have if kinds is None or k in kinds)

        def give(p, kind):
            nonlocal n
            p["airport"] = kind
            have.append((*p["cell"], kind))
            n += 1

        by_size = sorted(self.places, key=lambda p: (-p["people"], p["square"]))
        for p in by_size:
            if p["tier"] == CITY:
                give(p, "regional")
        for p in by_size:
            if n < most and p["tier"] == TOWN:
                i, j = p["cell"]
                border = min(i, j, D.N - 1 - i, D.N - 1 - j) / self.km
                if border >= 20.0 * near and far(p, 40.0 * near, ("regional",)):
                    give(p, "regional")
                elif far(p, 18.0 * near):
                    give(p, "local")
        small = lambda p: "mountain" if rough[p["cell"][0], p["cell"][1]] > 9.0 else "dirt"
        for alone in (True, False):  # those without a road first
            for p in by_size:
                if n < most and p["airport"] is None and p["tier"] == VILLAGE and p["road"] != alone and far(p, (10.0 if alone else 20.0) * near):
                    give(p, small(p))

    def make(self) -> dict:
        self.place_cities()
        sites.before(self)
        self._grids()
        self.main_roads()
        self.place_villages()
        self.stops()
        self.local_roads()
        self.towns()
        self.finish()
        self.airports()
        self.pave()
        sites.choose(self)
        self.branches()
        estates = farms.choose(self)  # last: nothing else depends on them
        r0, c0 = D.region_start(self.u), D.region_start(self.v)
        m = D.CELL * self.layout.spacing
        for p in self.places:
            i, j = p.pop("cell")
            p["row"], p["col"] = i + r0, j + c0
            p["x"], p["z"] = round((j + c0 + 0.5) * m, 1), round(-(i + r0 + 0.5) * m, 1)
            p["heightM"] = round(float(self.f["g"][i, j]))
            p["score"] = round(p["score"], 3)
        plants = sites.finish(self)
        for r in self.roads + self.minor:
            r["cells"] = [[a + r0, b + c0] for a, b in r["cells"]]
        wide = {e[1] for ends in self.large for e in ends if e[0] == "gate"}
        gates = [[*key, c, int(key in wide)] for key, c in sorted(self.gates.items()) if c is not None]
        return {"u": self.u, "v": self.v, "land": round(float(self.f["land"].mean()), 4), "settlements": self.places, "roads": self.roads,
                "branches": self.minor, "farms": estates, "sites": plants, "industry": self.o.industry, "soil": farms.soil(self), "gates": gates,
                "railways": self.o.rails, "railGates": [[*key, c] for key, c in sorted(self.tracks.items())], "info": self.info}
