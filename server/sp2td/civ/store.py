"""The plans of a world on disk and in memory, and what each needs."""
from __future__ import annotations

import hashlib
import json
import shutil
import threading
import time
from collections import OrderedDict
from dataclasses import dataclass
from pathlib import Path

import numpy as np

from .. import drainage as D, maptiles
from . import cities, links, rails, settle

VERSION = 6  # goes up when a rule changes: the plans are made again, the ground stays
FIRST = D.region_start(0) // links.SQUARE  # first square of region 0
LARGE = 45000.0  # people of two cities (geometric mean) whose road has two lanes each way
UNIT = 48  # squares in a unit of the coarse map
FAR = 2 * links.LONGEST + links.DETOUR + cities.PAD  # squares around a region that its city roads depend on


@dataclass(frozen=True)
class Options:
    """Of the world, not part of the ground's key."""
    airports: float = 1.0
    roads: float = 1.0
    villages: float = 1.0
    farms: float = 1.0
    industry: float = 1.0
    rails: float = 1.0

    @staticmethod
    def from_json(o) -> "Options":
        o = o if isinstance(o, dict) else {}

        def f(k):
            try:
                x = float(o.get(k, 1.0))
            except (TypeError, ValueError):
                return 1.0
            return min(max(x, 0.0), 2.0) if x == x else 1.0
        return Options(f("airports"), f("roads"), f("villages"), f("farms"), f("industry"), f("rails"))


class Store:
    KEEP = 64  # a tile of level 6 shows up to 36

    def __init__(self, world_folder: Path, digest: str, options: Options):
        self.options = options
        text = f"{VERSION}|{digest}|{options.airports:g}|{options.roads:g}|{options.villages:g}|{options.farms:g}|{options.industry:g}|{options.rails:g}"
        root = Path(world_folder) / "civ"
        self.folder = root / hashlib.sha1(text.encode()).hexdigest()[:16]
        if root.exists():
            for old in root.iterdir():
                if old.is_dir() and old.name != self.folder.name:
                    shutil.rmtree(old, ignore_errors=True)
        self.folder.mkdir(parents=True, exist_ok=True)
        self.lock = threading.Lock()
        self.making = threading.Lock()
        self.plans: OrderedDict = OrderedDict()
        self.wide: dict = {}  # unit of the coarse map -> its cities and the roads starting there
        self.waiting: set = set()  # regions queued for the thread that makes the plans
        self.failed: dict = {}  # region -> why its plan cannot be made: not tried again

    def path(self, u: int, v: int) -> Path:
        return self.folder / f"r_{u}_{v}.json"

    def region(self, u: int, v: int) -> dict | None:
        with self.lock:
            p = self.plans.get((u, v))
            if p is not None:
                self.plans.move_to_end((u, v))
                return p
        try:
            p = json.loads(self.path(u, v).read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return None
        self._keep(u, v, p)
        return p

    def _keep(self, u, v, p):
        with self.lock:
            self.plans[u, v] = p
            while len(self.plans) > self.KEEP:
                self.plans.popitem(last=False)

    # --- the coarse map

    @staticmethod
    def units_of(i0: int, i1: int, j0: int, j1: int) -> list:
        return [(u, v) for u in range(i0 // UNIT, (i1 - 1) // UNIT + 1) for v in range(j0 // UNIT, (j1 - 1) // UNIT + 1)]

    @staticmethod
    def window(u: int, v: int) -> tuple:
        """The squares region (u, v)'s plan looks at."""
        i, j = FIRST + u * links.PER_REGION, FIRST + v * links.PER_REGION
        return i - FAR, i + links.PER_REGION + FAR, j - FAR, j + links.PER_REGION + FAR

    def missing_units(self, w, u: int, v: int) -> list:
        return [k for k in self.units_of(*self.window(u, v)) if w.map.unit(*k) is None]

    def _coarse(self, w, i0, i1, j0, j1):
        out = np.empty((6, i1 - i0, j1 - j0), dtype=np.float32)
        for u, v in self.units_of(i0, i1, j0, j1):
            a = w.map.unit(u, v)
            if a is None:
                return None
            r0, r1, c0, c1 = max(i0, u * UNIT), min(i1, (u + 1) * UNIT), max(j0, v * UNIT), min(j1, (v + 1) * UNIT)
            out[:, r0 - i0:r1 - i0, c0 - j0:c1 - j0] = a[:, r0 - u * UNIT:r1 - u * UNIT, c0 - v * UNIT:c1 - v * UNIT]
        return out

    def _cities(self, w, coarse, i0, j0):
        return cities.find(coarse, w.layout.seed, i0, j0, w.settings.vertical_exaggeration, links.SQUARE * D.CELL * w.spacing,
                           self.options.villages)

    def _routes(self, w, coarse, i0, j0, found, wanted):
        """The roads (squares) between the linked cities where wanted(a, b)."""
        if self.options.roads <= 0.0:
            return []
        ways = [links.route(coarse[0], i0, j0, a, b, w.settings.vertical_exaggeration) for a, b in links.pairs(found) if wanted(a, b)]
        return [x for x in ways if x is not None]

    def unit(self, w, u: int, v: int) -> dict | None:
        """The cities in a unit of the coarse map and the city roads that touch it, for the map from afar. None while the
        coarse map around it is not made."""
        with self.lock:
            if (u, v) in self.wide:
                return self.wide[u, v]
        far = FAR
        i0, j0 = u * UNIT - far, v * UNIT - far
        coarse = self._coarse(w, i0, i0 + UNIT + 2 * far, j0, j0 + UNIT + 2 * far)
        if coarse is None:
            return None
        found = self._cities(w, coarse, i0, j0)
        here = lambda c: c[0] // UNIT == u and c[1] // UNIT == v
        near = lambda a, b: all(min(a[k], b[k]) - links.DETOUR < (f + 1) * UNIT and max(a[k], b[k]) + links.DETOUR >= f * UNIT
                                for k, f in enumerate((u, v)))
        roads = [way for way in self._routes(w, coarse, i0, j0, found, near) if any(here(s) for s in way)]
        out = {"cities": [c for c in found if here(c)], "roads": roads}
        with self.lock:
            self.wide[u, v] = out
        return out

    # --- a region

    def make(self, w, u: int, v: int) -> dict:
        """Plans region (u, v): its river plan and the coarse map's units of missing_units have to be there."""
        with self.making:
            p = self.region(u, v)
            if p is not None:
                return p
            t = time.perf_counter()
            plan = w.plans.region(u, v)
            i0, i1, j0, j1 = self.window(u, v)
            coarse = self._coarse(w, i0, i1, j0, j1)
            if plan is None or coarse is None:
                raise RuntimeError(f"civilization of region ({u},{v}): its rivers or the coarse map are missing")
            found = self._cities(w, coarse, i0, j0)
            home = lambda s: ((s[0] - FIRST) // links.PER_REGION, (s[1] - FIRST) // links.PER_REGION) == (u, v)
            near = lambda a, b: all(min(a[k], b[k]) - links.DETOUR < f + links.PER_REGION and max(a[k], b[k]) + links.DETOUR >= f
                                    for k, f in enumerate((FIRST + u * links.PER_REGION, FIRST + v * links.PER_REGION)))
            passages, large = [], set()
            people = {(si, sj): settle.city_people(w.layout.seed, si, sj, score) for si, sj, score in found}
            for way in self._routes(w, coarse, i0, j0, found, near):
                last = None  # the end of the stretch inside this region
                before = len(passages)
                for k, s in enumerate(way):
                    if not home(s):
                        continue
                    if k == 0:
                        last = ("city", *s)
                    elif not home(way[k - 1]):
                        last = ("gate", links.crossing(way[k - 1], s, FIRST))
                    if k == len(way) - 1:
                        passages.append((last, ("city", *s)))
                    elif not home(way[k + 1]):
                        passages.append((last, ("gate", links.crossing(s, way[k + 1], FIRST))))
                if (people.get(tuple(way[0]), 0) * people.get(tuple(way[-1]), 0)) ** 0.5 >= LARGE:
                    large.update(passages[before:])
            passages = [p for p in dict.fromkeys(passages) if p[0] != p[1]]
            keys = {e[1] for p in passages for e in p if e[0] == "gate"}
            lines = rails.borders(w.layout.seed, u, v, coarse[0], i0, j0, FIRST, self.options.rails) if min(self.options.roads, self.options.industry) > 0.0 else set()
            gates, country, tracks = links.gates_of(w.plans, w.hydro, w.layout, u, v, keys, lines) if min(self.options.roads, self.options.villages) > 0.0 else ({}, [], {})
            at = np.arange(D.N) * D.CELL + 4.0
            fi, fj = ((D.region_start(k) * D.CELL + at) / 256.0 - 0.5 for k in (u, v))
            climate = maptiles.climate_at(w, *np.meshgrid(fi, fj, indexing="ij"))
            p = settle.Region(w.layout, self.options, u, v, plan, climate, found, passages, gates, country, large, tracks).make()
            p["info"]["seconds"] = round(time.perf_counter() - t, 2)
            tmp = self.path(u, v).with_suffix(".tmp")
            tmp.write_text(json.dumps(p, separators=(",", ":"), ensure_ascii=False), encoding="utf-8")
            tmp.replace(self.path(u, v))
            self._keep(u, v, p)
            return p
