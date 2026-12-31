"""The "civ" layer of the map and what the cursor reads there."""
from __future__ import annotations

from functools import lru_cache

import numpy as np
from PIL import Image, ImageDraw, ImageFont

from .. import drainage as D
from . import airfields, dams, farms, links, names, roads, settle, sites, store, yards

TILE = 256
PLAN_LEVELS = 3  # regions are planned for the map up to this level (as its rivers are)
VILLAGE_LEVELS, TOWN_LEVELS = 4, 6  # and drawn up to these; the cities up to COARSE_LEVELS
VILLAGE_NAMES, TOWN_NAMES, CITY_NAMES = 2, 4, 6
COARSE_LEVELS = 8
ROOM = 110  # map px around a tile whose places can reach into it with their names
# The plugin's legend lists the same (MapOverlay.CivNames / CivColours).
COLOURS = {"farming": (240, 208, 72), "logging": (60, 160, 72), "fishing": (64, 170, 226), "mining": (214, 92, 60),
           "quarrying": (178, 170, 160), "trade": (196, 104, 208), settle.STOP: (250, 250, 250)}
ROAD = {"motorway": (255, 120, 50), "main": (255, 170, 60), "local": (246, 236, 208), "street": (246, 236, 208), "ramp": (255, 150, 60), "branch": (232, 214, 176), "rail": (24, 26, 34)}
ROADS = {"motorway": (7,), "main": (1,), "local": (0, 5), "branch": (4, 6), "street": (2, 3), "ramp": (8, 9), "rail": (11,)}  # their kinds in roads.KINDS
# What stands outside the villages (sites.py): its colour, the last level it is drawn at and the last its name is.
ENERGY, INDUSTRY, PIT, PORT, FUEL, OTHER, WATER = (255, 222, 40), (236, 110, 60), (170, 110, 60), (60, 150, 240), (90, 226, 130), (226, 228, 236), (62, 128, 214)
RAIL = (150, 154, 170)
SITES = {"hydro": (ENERGY, 5, 3), "nuclear": (ENERGY, 5, 3), "coal": (ENERGY, 5, 3), "wind": (ENERGY, 5, 2), "solar": (ENERGY, 5, 2), "refinery": (INDUSTRY, 5, 3), "oil": (INDUSTRY, 5, 2), "port": (PORT, 5, 3),
         "pit": (PIT, 5, 3), "dish": (OTHER, 4, 2), "lighthouse": (OTHER, 3, 1), "lookout": (OTHER, 3, 1), "mast": (OTHER, 3, 0), "fuel": (FUEL, 3, 1), "freight": (RAIL, 4, 2)}
LINE_LEVELS = 3  # of the power lines
RAIL_LEVELS = 6
SLEEPER = 5.0  # map px of a railway's white and black pieces
BRANCH_LEVELS = 3
FARM_LEVELS = 5  # estates as they are laid out; farther than FIELD_LEVELS as one patch each
FIELD_LEVELS = 3
CROPS = ((150, 104, 66), (226, 196, 96), (104, 158, 54), (134, 178, 84), (244, 226, 60), (240, 186, 44), (84, 146, 70), (120, 206, 150), (232, 228, 216),
         (150, 196, 92), (200, 206, 120), (150, 176, 112), (134, 100, 148), (70, 128, 60), (136, 142, 98), (92, 184, 72), (44, 110, 54))  # farms.CROPS
BUILDINGS = ((206, 92, 74), (164, 124, 84), (250, 250, 255), (112, 128, 214), (232, 176, 84), (120, 196, 216))  # kinds of villages.py
STREET_LEVELS = 1
AIRPORT = {"regional": 11, "local": 9, "dirt": 7, "mountain": 7}  # half the length of the sign, px


@lru_cache(maxsize=8)
def _font(size: int):
    return ImageFont.load_default(size)


def request(server, w, u: int, v: int) -> int:
    """Queues what region (u, v)'s plan still needs; returns the jobs waiting (0: it is made, or cannot be)."""
    c = w.civ
    if w.plans is None or (u, v) in c.failed or c.region(u, v) is not None:
        return 0
    if not w.plans.has_region(u, v):
        return server.map_job(w, "region", u, v)
    missing = c.missing_units(w, u, v)
    if missing:
        return sum(server.map_job(w, "mapcoarse", *k) for k in missing)
    return server.civ_job(w, u, v)


def _regions(i0, j0, p, room=0):
    n, s = D.N * D.CELL, D.region_start(0) * D.CELL
    a = [int((k - s) // n) for k in (i0 - room * p, i0 + (TILE + room) * p - 1, j0 - room * p, j0 + (TILE + room) * p - 1)]
    return [(u, v) for u in range(a[0], a[1] + 1) for v in range(a[2], a[3] + 1)]


def _airport(d, x, y, kind):
    r = AIRPORT[kind]
    d.rounded_rectangle((x - r, y - 3, x + r, y + 3), 2, fill=(24, 26, 34), outline=(255, 255, 255))
    if kind in ("regional", "local"):
        d.line((x - r + 3, y, x + r - 3, y), fill=(255, 255, 255))


def _airfield(d, at, f, spacing):
    """A chosen airfield: its runway in place, at least as long as the sign."""
    m = D.CELL * spacing
    x, y = at(-f["z"] / m - 0.5, f["x"] / m - 0.5)
    ex, ey = at(-(f["z"] + 100.0 * np.cos(np.radians(f["heading"]))) / m - 0.5, (f["x"] + 100.0 * np.sin(np.radians(f["heading"]))) / m - 0.5)
    dx, dy = ex - x, ey - y
    px = max(np.hypot(dx, dy), 1e-6)  # map px of 100 m
    r = max(AIRPORT[f["kind"]], px * f["length"] / 200.0) / px
    line = (x - r * dx, y - r * dy, x + r * dx, y + r * dy)
    wide = max(px * f["width"] / 100.0, 3.0)
    d.line(line, fill=(255, 255, 255), width=int(round(wide + 4)))
    d.line(line, fill=(24, 26, 34) if f["paved"] else (150, 104, 60), width=int(round(wide + 1)))
    if f["paved"]:
        d.line(line, fill=(255, 255, 255))


def _place(d, x, y, tier, function):
    rgb = COLOURS[function]
    if tier == settle.CITY:
        d.rectangle((x - 6, y - 6, x + 6, y + 6), fill=(20, 20, 24), outline=(255, 255, 255))
        d.rectangle((x - 3, y - 3, x + 3, y + 3), fill=rgb)
    else:
        r = 5 if tier == settle.TOWN else 3
        d.ellipse((x - r, y - r, x + r, y + r), fill=rgb, outline=(20, 20, 24))
        if tier == settle.TOWN:
            d.ellipse((x - r - 1, y - r - 1, x + r + 1, y + r + 1), outline=(255, 255, 255))


def _site(d, x, y, function):
    rgb = SITES[function][0]
    r = 7 if SITES[function][1] >= 4 else 5
    d.polygon(((x, y - r), (x + r, y), (x, y + r), (x - r, y)), fill=rgb, outline=(20, 20, 24))
    if function in ("nuclear", "coal", "hydro"):
        d.ellipse((x - 2, y - 2, x + 2, y + 2), fill=(20, 20, 24))


def _lake(d, i0, j0, p, v):
    """A dam's lake: row after row of the samples it was planned on."""
    n = len(v["far"])
    for r in range(0, n, p):
        y = (v["i0"] + r - i0) / p
        if not -1 < y < TILE + 1:
            continue
        wet = np.flatnonzero(np.diff(np.r_[False, v["far"][r] <= 0.0, False].astype(np.int8)))
        for a, b in wet.reshape(-1, 2).tolist():
            d.line(((v["j0"] + a - j0) / p, y, (v["j0"] + b - j0) / p, y), fill=WATER, width=2 if p == 1 else 1)


def _reach(e) -> float:
    """m from an estate's middle to the farthest of its fields' corners."""
    if "reach" not in e:
        f = e["fields"]
        p = np.abs(f[:, 4:])
        e["reach"] = float(np.where(f[:, 1] == 1.0, p[:, :2].max(1) + p[:, 2], p.max(1)).max()) if len(f) else 0.0
    return e["reach"]


def _farm(d, at, e, m, level):
    f = e["fields"]
    if not len(f):
        return
    size = _reach(e)
    (x0, y0), (x1, y1) = at(-(e["z"] + size) / m - 0.5, (e["x"] - size) / m - 0.5), at(-(e["z"] - size) / m - 0.5, (e["x"] + size) / m - 0.5)
    if x1 < 0 or y1 < 0 or x0 > TILE or y0 > TILE:
        return
    if level > FIELD_LEVELS:
        most = np.bincount(f[:, 0].astype(int)).argmax()
        cx, cz = e["x"] + float(f[:, 4].mean()), e["z"] + float(f[:, 5].mean())
        x, y = at(-cz / m - 0.5, cx / m - 0.5)
        r = max(500.0 * np.sqrt(e["km2"]) / m * D.CELL / 2 ** level, 1.0)
        d.rectangle((x - r, y - r, x + r, y + r), fill=CROPS[most])
        return
    for r in f:
        rgb = CROPS[int(r[0])]
        if r[1] == 1.0:
            x, y = at(-(e["z"] + r[5]) / m - 0.5, (e["x"] + r[4]) / m - 0.5)
            s = float(r[6]) / m * D.CELL / 2 ** level
            d.ellipse((x - s, y - s, x + s, y + s), fill=rgb)
        else:
            d.polygon([at(-(e["z"] + r[5 + 2 * k]) / m - 0.5, (e["x"] + r[4 + 2 * k]) / m - 0.5) for k in range(int(r[1]))], fill=rgb)


def _crop_at(air, x, z, around) -> dict | None:
    """The estate whose field lies at (x, z)."""
    for k, estates in list(air.farms.items()):
        if not around(k):
            continue
        for e in estates:
            if max(abs(e["x"] - x), abs(e["z"] - z)) > _reach(e):
                continue
            for r in e["fields"]:
                px, pz = x - e["x"], z - e["z"]
                if r[1] == 1.0:
                    inside = np.hypot(px - r[4], pz - r[5]) <= r[6]
                else:
                    p = r[4:4 + 2 * int(r[1])].reshape(-1, 2)
                    s = np.roll(p, -1, 0) - p
                    side = s[:, 0] * (pz - p[:, 1]) - s[:, 1] * (px - p[:, 0])
                    inside = (side >= 0.0).all() or (side <= 0.0).all()
                if inside:
                    return {"crop": farms.NAMES[int(r[0])], "km2": round(e["km2"], 1), "giant": e["giant"]}
    return None


def layer(server, w, level: int, tx: int, ty: int, img: np.ndarray) -> tuple[np.ndarray, int, bool]:
    """The roads, places and airports over a tile (rows north to south). Returns (image, jobs queued,
    whether later plans leave the tile as it is)."""
    if getattr(w, "civ", None) is None or level > COARSE_LEVELS:
        return img, 0, True
    p = 2 ** level
    i0, j0 = ty * TILE * p, tx * TILE * p
    queued = 0
    if level <= PLAN_LEVELS:
        queued = sum(request(server, w, *k) for k in _regions(i0, j0, p))
    around = _regions(i0, j0, p, 2 * ROOM) if level <= TOWN_LEVELS and w.plans is not None else []
    if level <= TOWN_LEVELS:  # no GPU: whatever has its rivers
        inside = set(_regions(i0, j0, p)) if level <= PLAN_LEVELS else set()
        queued += sum(request(server, w, *k) for k in around if k not in inside and w.plans.has_region(*k))
    pic = Image.fromarray((img.astype(np.float64) * 0.72 + 20.0).astype(np.uint8))
    d = ImageDraw.Draw(pic)
    at = lambda r, c: (((c + 0.5) * D.CELL - j0) / p - 0.5, ((r + 0.5) * D.CELL - i0) / p - 0.5)
    plans = {k: q for k in around if (q := w.civ.region(*k)) is not None}
    done = all(k in plans or k in w.civ.failed for k in around)
    air = getattr(w, "air", None)
    fields = {}
    if air is not None and air.on:
        for k in plans:
            if k in air.plans:
                fields.update({tuple(f["town"]): f for f in air.plans[k]["fields"]})
            elif k not in air.failed and not airfields.missing(w.plans, *k) and not roads.surveyed(w.plans, plans[k], *k):
                air.want(*k)  # no GPU needed
                done = False
    places, built, plants = [], {}, []
    if air is not None:
        plants = [q for k in plans if k in air.plans for q in air.villages.get(k, ()) if q["tier"] == sites.SITE]
        built = {tuple(q["square"]): q for k in plans if k in air.plans for q in air.villages.get(k, ()) if q["tier"] != sites.SITE}
    m = D.CELL * w.spacing
    for q in plans.values():
        places += [{**s, "px": at(-t["z"] / m - 0.5, t["x"] / m - 0.5)} if (t := built.get(tuple(s["square"]))) else s for s in q["settlements"]]

    # Cities and their roads as the coarse map has them, where no region is planned.
    n = store.UNIT * links.SQUARE * D.CELL
    room = ROOM * p
    wide = []
    for a in range((i0 - room) // n, (i0 + TILE * p + room) // n + 1):
        for b in range((j0 - room) // n, (j0 + TILE * p + room) // n + 1):
            unit = w.civ.unit(w, a, b)
            if unit is not None:
                wide.append(unit)
            else:
                queued += sum(server.map_job(w, "mapcoarse", x, y) for x in range(a - 1, a + 2) for y in range(b - 1, b + 2)
                              if w.map.unit(x, y) is None)
    region_of = lambda s: ((s[0] - store.FIRST) // links.PER_REGION, (s[1] - store.FIRST) // links.PER_REGION)
    middle = lambda s: at((s[0] + 0.5) * links.SQUARE - 0.5, (s[1] + 0.5) * links.SQUARE - 0.5)
    for unit in wide:
        for way in unit["roads"]:
            line = [middle(s) for s in way]  # corners cut: through the middles of three squares at a time
            line = [line[0]] + [tuple((a[k] + b[k] + c[k]) / 3.0 for k in (0, 1)) for a, b, c in zip(line, line[1:], line[2:])] + [line[-1]]
            for s, t, a, b in zip(way[:-1], way[1:], line[:-1], line[1:]):
                if region_of(s) not in plans or region_of(t) not in plans:
                    d.line((*a, *b), fill=ROAD["main"], width=2)
        for si, sj, _ in unit["cities"]:
            if region_of((si, sj)) not in plans:
                x, y = middle((si, sj))
                places.append({"tier": settle.CITY, "function": settle.STOP, "px": (x, y), "airport": None,
                               "name": names.name(w.layout.seed, si, sj)})

    if air is not None and level <= FARM_LEVELS:
        for k in plans:
            for e in air.farms.get(k, ()) if k in air.plans else ():
                _farm(d, at, e, m, level)
    if level <= SITES["hydro"][1]:
        for q in dams.of(plants):
            _lake(d, i0, j0, p, q)
    if level <= STREET_LEVELS:
        for q in [*built.values(), *plants]:
            x, y = at(-(q["houses"][:, 1] + q["z"]) / m - 0.5, (q["houses"][:, 0] + q["x"]) / m - 0.5)
            for a, b, h in zip(x.tolist(), y.tolist(), q["houses"]):
                if -4 < a < TILE + 4 and -4 < b < TILE + 4 and (h[8] < len(BUILDINGS) or min(h[3], h[4]) > 15.0 and h[8] not in yards.COVERS):
                    s = 0.5 if level or h[8] < 2 else 1.0
                    d.rectangle((a - s, b - s, a + s, b + s), fill=BUILDINGS[int(h[8]) if h[8] < len(BUILDINGS) else 5])  # large pieces as depots
    for kind in ("street", "branch", "local", "main", "ramp", "motorway", "rail"):
        if level > {"rail": RAIL_LEVELS, "street": STREET_LEVELS, "ramp": STREET_LEVELS, "branch": BRANCH_LEVELS, "local": VILLAGE_LEVELS, "main": COARSE_LEVELS, "motorway": COARSE_LEVELS}[kind]:
            continue
        width = {"rail": 3 if level <= 3 else 2, "motorway": 4 if level <= 3 else 2, "main": 3 if level <= 3 else 2, "local": 2 if level <= 2 else 1, "branch": 1, "street": 1, "ramp": 1}[kind]
        for k, q in plans.items():
            laid = air.roads.get(k) if air is not None and k in air.plans else None
            for r in laid or q["roads"] + q.get("branches", []):
                if "stub" in r:
                    continue
                if (r["kind"] if laid else roads.CODE[r["kind"]]) in ROADS[kind]:
                    if laid:  # as it is on the ground
                        s = r["p"][::max(1, int(p * 3 // 4))]
                        s = np.concatenate([s, r["p"][-1:]])
                        x, y = at(-s[:, 1] / (D.CELL * w.spacing) - 0.5, s[:, 0] / (D.CELL * w.spacing) - 0.5)
                        if x.max() < -8 or y.max() < -8 or x.min() > TILE + 8 or y.min() > TILE + 8:
                            continue
                        line = list(zip(x.tolist(), y.tolist()))
                    else:
                        line = [at(*c) for c in r["cells"]]
                    if r.get("tube"):  # a tunnel: dashes
                        for a, b in zip(line[::2], line[1::2]):
                            d.line((*a, *b), fill=ROAD[kind], width=max(width - 1, 1))
                        continue
                    if level <= 3 and kind in ("motorway", "main", "local") or level <= 1 and kind == "branch":
                        d.line([z for c in line for z in c], fill=(40, 34, 30), width=width + 2, joint="curve")
                    d.line([z for c in line for z in c], fill=ROAD[kind], width=width, joint="curve")
                    if kind == "rail":
                        q_ = np.array(line)
                        run = np.r_[0.0, np.cumsum(np.hypot(*np.diff(q_, axis=0).T))]
                        s = np.arange(0.0, run[-1], SLEEPER)
                        q_ = np.column_stack([np.interp(s, run, q_[:, k]) for k in (0, 1)]).tolist()
                        for a, b in zip(q_[::2], q_[1::2]):
                            d.line((*a, *b), fill=(250, 250, 250), width=max(width - 2, 1))

    if level <= LINE_LEVELS:
        for q in plants:
            if q["function"] != "power":
                continue
            h = q["houses"][(q["houses"][:, 8] == yards.PYLON) & ((q["houses"][:, 10] != 0.0) | (q["houses"][:, 11] != 0.0))]
            for x, z, to_x, to_z in zip(h[:, 0] + q["x"], h[:, 1] + q["z"], h[:, 10], h[:, 11]):
                a, b = at(-z / m - 0.5, x / m - 0.5), at(-(z + to_z) / m - 0.5, (x + to_x) / m - 0.5)
                if max(a[0], b[0]) > 0 and max(a[1], b[1]) > 0 and min(a[0], b[0]) < TILE and min(a[1], b[1]) < TILE:
                    d.line((*a, *b), fill=(250, 236, 130))
                    if level <= STREET_LEVELS:
                        d.rectangle((a[0] - 1, a[1] - 1, a[0] + 1, a[1] + 1), fill=(40, 40, 44))

    if level <= TOWN_LEVELS - 1:
        for f in fields.values():
            _airfield(d, at, f, w.spacing)

    shown = {settle.CITY: COARSE_LEVELS, settle.TOWN: TOWN_LEVELS, settle.VILLAGE: VILLAGE_LEVELS}
    named = {settle.CITY: CITY_NAMES, settle.TOWN: TOWN_NAMES, settle.VILLAGE: VILLAGE_NAMES}
    size = {settle.CITY: 15, settle.TOWN: 13, settle.VILLAGE: 11}
    where = lambda q: q["px"] if "px" in q else at(q["row"], q["col"])
    rank = (settle.VILLAGE, settle.TOWN, settle.CITY)
    larger = {t: [where(q) for q in places if rank.index(q["tier"]) > rank.index(t)] for t in rank}
    for q in plants:
        if q["function"] not in SITES or level > SITES[q["function"]][1]:
            continue
        x, y = at(-q["z"] / m - 0.5, q["x"] / m - 0.5)
        if -ROOM < x < TILE + ROOM and -ROOM < y < TILE + ROOM:
            _site(d, x, y, q["function"])
            if level <= SITES[q["function"]][2] and not any(abs(a - x) < 80 and abs(b - y) < 18 for a, b in larger[settle.VILLAGE]):
                d.text((x, y - 10), q["name"], font=_font(11), fill=(255, 244, 200), stroke_width=2, stroke_fill=(16, 18, 24), anchor="ms")
    for tier in (settle.VILLAGE, settle.TOWN, settle.CITY):  # the largest on top
        if level > shown[tier]:
            continue
        for q in places:
            if q["tier"] != tier:
                continue
            x, y = where(q)
            if not (-ROOM < x < TILE + ROOM and -ROOM < y < TILE + ROOM):
                continue
            if q["airport"] and level <= TOWN_LEVELS - 1 and tuple(q["square"]) not in fields and not (air is not None and tuple(
                    (s - store.FIRST) // links.PER_REGION for s in q["square"]) in air.plans):
                _airport(d, x, y + 14, q["airport"])
            if level > 0 or tuple(q["square"]) not in built:  # there its houses show it
                _place(d, x, y, tier, q["function"])
            if level <= named[tier] and not any(abs(a - x) < 80 and abs(b - y) < 18 for a, b in larger[tier]):
                d.text((x, y - 8), q["name"], font=_font(size[tier]), fill=(255, 255, 255), stroke_width=2, stroke_fill=(16, 18, 24), anchor="ms")
    return np.asarray(pic).copy(), queued, done


def probe(w, x: float, z: float, reach: float) -> dict | None:
    """The settlement nearest to (x, z) metres within `reach` metres, else the road there; None where nothing is planned yet."""
    if getattr(w, "civ", None) is None:
        return None
    m = D.CELL * w.spacing
    r, c = -z / m - 0.5, x / m - 0.5
    s0 = D.region_start(0)
    u, v = int((r - s0) // D.N), int((c - s0) // D.N)
    here = w.civ.region(u, v)
    around = [q for a in (u - 1, u, u + 1) for b in (v - 1, v, v + 1) if (q := w.civ.region(a, b)) is not None]
    air = getattr(w, "air", None)
    every = [q for k, p in (list(air.villages.items()) if air is not None else ()) if abs(k[0] - u) < 2 and abs(k[1] - v) < 2 for q in p]
    built = {tuple(q["square"]): q for q in every if q["tier"] != sites.SITE}
    moved = lambda q: {**q, "x": round(t["x"], 1), "z": round(t["z"], 1), "houses": yards.counts(t["houses"])} if (t := built.get(tuple(q["square"]))) else q
    best = min((((q["x"] - x) ** 2 + (q["z"] - z) ** 2, k, q) for k, q in enumerate(moved(q) for a in around for q in a["settlements"])),
               default=None, key=lambda t: t[:2])
    near = min((((f["x"] - x) ** 2 + (f["z"] - z) ** 2, f["id"], f) for k, p in (air.plans.items() if air is not None else ())
                if abs(k[0] - u) < 2 and abs(k[1] - v) < 2 for f in p["fields"]), default=None, key=lambda t: t[:2])
    if near is not None and near[0] <= max(reach, near[2]["length"] / 2.0) ** 2 and (best is None or near[0] < best[0]):
        return {"airfield": {k: near[2][k] for k in ("name", "kind", "x", "z", "height", "grade", "heading", "length", "width", "free", "paved")}}
    plant = min((((q["x"] - x) ** 2 + (q["z"] - z) ** 2, k) for k, q in enumerate(every) if q["tier"] == sites.SITE and q["function"] != "rail" and (q["function"] != "power" or not (q["houses"][:, 8] == yards.PYLON).any())), default=None)
    if plant is not None and plant[0] <= max(reach, 400.0) ** 2 and (best is None or plant[0] < best[0]):
        q = every[plant[1]]
        return {"site": {"name": q["name"], "function": q["function"], "x": round(q["x"], 1), "z": round(q["z"], 1), "count": sites.counts(q)}}
    if best is not None and best[0] <= reach * reach:
        q = best[2]
        return {k: q[k] for k in ("name", "tier", "function", "also", "people", "airport", "road", "heightM", "x", "z", "houses") if k in q}
    if here is None:
        return None
    if air is not None and (farm := _crop_at(air, x, z, lambda k: k == (u, v))) is not None:
        return {"farm": farm}
    near = max(reach / m, 1.5)
    laid = air.roads.get((u, v)) if air is not None and (u, v) in air.plans else None
    if laid:
        best = min(((float(np.hypot(r["p"][:, 0] - x, r["p"][:, 1] - z).min()), -(r["kind"] in (1, 7)), r["kind"]) for r in laid if "stub" not in r and r["kind"] != 10), default=(np.inf, 0, 0))
        return {"roadHere": roads.KINDS[best[2]].name.replace("avenue", "street").replace("farm", "dirt").replace("second", "local")} if best[0] <= max(reach, 100.0) else {}
    for kind in ("main", "local"):
        for road in here["roads"]:
            if road["kind"] == kind and (np.hypot(*(np.array(road["cells"], dtype=np.float64) - (r, c)).T) <= near).any():
                return {"roadHere": kind}
    return {}
