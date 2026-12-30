"""A region's plan: what each place offers, where people settled for it, the roads and the airports asked for."""
from __future__ import annotations

import numpy as np
from scipy import ndimage

from .. import biomes, drainage as D, geology, hydrology as H
from ..fastnoise import fbm
from ..noise import smoothstep, u01
from . import links, names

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
            "cell": cell, "temp": temp, "arid": grow["dry"]}


def _squares(a: np.ndarray) -> np.ndarray:
    """(16, 16, 22 x 22) the cells of each square a settlement may take."""
    s = a.reshape(SQUARES, SQUARE, SQUARES, SQUARE).transpose(0, 2, 1, 3)[:, :, INSIDE:-INSIDE, INSIDE:-INSIDE]
    return s.reshape(SQUARES, SQUARES, -1)


def _cell(a, b, k):
    n = SQUARE - 2 * INSIDE
    return a * SQUARE + INSIDE + k // n, b * SQUARE + INSIDE + k % n


class Region:
    """One region being planned (make() returns the plan)."""

    def __init__(self, layout, options, u, v, plan, climate, cities, passages, gates, country):
        """cities: (square, square, score) of this region and those around it; passages: the ways of the city roads through the
        region, lists of ("city", square, square) and ("gate", key) ends; gates: key -> cell along the border or None; country: the keys
        of the country roads' gates."""
        self.layout, self.o, self.u, self.v = layout, options, u, v
        self.f = fields(plan, climate, layout, u, v)
        self.flow = plan["rcv"].astype(np.int64)
        self.cell = self.f["cell"]
        self.km = _km(self.cell)  # cells in a km
        self.area = float(np.clip((self.cell / 240.0) ** 2, 0.3, 3.0))  # of the region against one at scale 1
        self.first = (D.region_start(u) // SQUARE, D.region_start(v) // SQUARE)
        self.cities, self.passages, self.gates, self.country = cities, passages, gates, country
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

    def _lay(self, kind, way):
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
                self.roads.append({"kind": kind, "cells": np.column_stack([i, j])[start:k + 1].tolist()})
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
        for ends in self.passages:
            cells = [at.get(e[1:]) if e[0] == "city" else self._gate_cell(e[1]) for e in ends]
            here = [c for c in cells if c is not None]
            if len(here) == 2:
                goal = np.zeros((D.N, D.N), dtype=np.bool_)
                goal[here[1] // D.N, here[1] % D.N] = True
                way = self._way(here[:1], goal)
                if way is not None:
                    self._lay("main", way)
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
        lo, hi = {CITY: (20e3, 200e3), TOWN: (2e3, 20e3), VILLAGE: (100.0, 2e3)}[p["tier"]]
        r = float(u01(self.layout.seed, 940, *p["square"]))
        if p["function"] == STOP:
            hi = 400.0
        n = lo * (hi / lo) ** (r if p["tier"] != CITY else 0.4 * r + 0.6 * min(p["score"], 1.0))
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
        self._grids()
        self.main_roads()
        self.place_villages()
        self.stops()
        self.local_roads()
        self.towns()
        self.finish()
        self.airports()
        r0, c0 = D.region_start(self.u), D.region_start(self.v)
        m = D.CELL * self.layout.spacing
        for p in self.places:
            i, j = p.pop("cell")
            p["row"], p["col"] = i + r0, j + c0
            p["x"], p["z"] = round((j + c0 + 0.5) * m, 1), round(-(i + r0 + 0.5) * m, 1)
            p["heightM"] = round(float(self.f["g"][i, j]))
            p["score"] = round(p["score"], 3)
        for r in self.roads:
            r["cells"] = [[a + r0, b + c0] for a, b in r["cells"]]
        gates = [[*key, c] for key, c in sorted(self.gates.items()) if c is not None]
        return {"u": self.u, "v": self.v, "land": round(float(self.f["land"].mean()), 4), "settlements": self.places, "roads": self.roads,
                "gates": gates, "info": self.info}
