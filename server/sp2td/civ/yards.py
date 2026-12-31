"""What stands in a village or a city besides its houses (stage C6d): yards with what the place lives on, squares, parks, pitches, playgrounds, graveyards,
markets, petrol stations, building sites, factories. No vehicles and no people.

They are rows among the houses (villages.py). The kinds from LOGS on are shapes the plugin makes itself (Civil/YardMesh.cs); from THING on, the kind
minus THING is a place in THINGS: a model of the game, which the plugin copies (Civil/Things.cs has the same list in the same order: change both, and
only add at the end).
"""
from __future__ import annotations

import numpy as np

# Logs and gravel in piles; a pier out from the shore along its heading; ground covers: earth, slabs, a park, a football pitch, a playground, a graveyard;
# market stalls in rows; a water tower; straw bales and crates in stacks.
LOGS, HEAP, PIER, YARD, PAVED, PARK, PITCH, PLAY, GRAVES, MARKET, TOWER, BALES, CRATES = range(6, 19)
# Outside the villages (sites.py): rows of solar panels; a tower of a power line, whose lot's width, depth and setback say where the next one stands (m east,
# m north, height; 0, 0: the last); the floor of a plant; a fence around one; an open pit; a dam; a quay; a substation; a radio mast; shipping containers stacked
# side by side, `floors` high at most.
SOLAR, PYLON, SLAB, FENCE, PIT, DAM, QUAY, SUBSTATION, MAST, STACKS = range(19, 29)
THING = 100
ROW = 13  # numbers of a building or a piece in the files (villages.COLUMNS)
COVERS = (YARD, PAVED, PARK, PITCH, PLAY, GRAVES, SLAB, FENCE, PIT)  # lie on the ground as it is; other things may stand on them
BIG, SMALL = "big", "small"  # on a level base of its own; on the ground as it slopes
# m: its front (across the way it looks) and its depth.
THINGS = {
    "Petrol station": (23.0, 36.0, BIG), "Shipping container": (8.6, 3.0, SMALL), "Parking garage": (57.0, 69.0, BIG), "Tower crane": (9.0, 55.7, BIG),
    "Building site, tall": (44.7, 53.1, BIG), "Building site, low": (47.0, 55.8, BIG), "Statue": (8.6, 7.2, BIG),
    "Works, two halls": (67.6, 34.2, BIG), "Works, tower": (40.0, 30.4, BIG), "Works, long hall": (43.6, 70.0, BIG), "Works, raised roof": (49.6, 27.4, BIG),
    "Works, brick": (33.1, 26.9, BIG), "Workshop": (29.9, 16.1, BIG), "Weaving shed": (29.3, 36.8, BIG), "Works, two houses": (24.6, 47.2, BIG), "Warehouse, flat": (41.7, 81.2, BIG),
    "Grain silo": (9.1, 11.7, BIG), "Chimney, 60 m": (9.8, 9.5, BIG), "Tank, 25 m": (25.4, 25.4, BIG), "Tank, 17 m": (16.9, 16.9, BIG),
    "Mine headframe": (52.6, 57.4, BIG), "Fire lookout, tall": (6.2, 6.2, BIG), "Lighthouse, short": (8.8, 9.5, BIG),
    "Cooling tower": (141.7, 141.7, BIG), "Power plant dome": (103.2, 103.2, BIG), "Turbine hall": (140.8, 85.8, BIG), "Boiler house": (101.1, 89.1, BIG), "Filters": (72.6, 86.5, BIG),
    "Coal silo": (18.5, 16.3, BIG), "Coal conveyor": (20.2, 248.3, BIG), "Wind turbine": (14.4, 14.4, BIG), "Stack, 150 m": (15.0, 15.0, BIG), "Stack, 95 m": (9.1, 9.1, BIG), "Stack, 59 m": (9.7, 9.7, BIG),
    "Refinery hall A": (45.0, 89.8, BIG), "Refinery hall B": (45.0, 115.1, BIG), "Refinery hall C": (110.7, 89.3, BIG), "Refinery hall D": (90.8, 51.7, BIG), "Refinery hall F": (72.1, 61.9, BIG),
    "Tank, 90 m": (78.3, 78.6, BIG), "Tank, 49 m": (49.3, 48.9, BIG), "Gas sphere": (26.7, 32.6, BIG), "Gas sphere, large": (57.4, 59.7, BIG), "Columns": (51.6, 18.7, BIG), "Process plant": (31.2, 67.7, BIG),
    "Furnace": (29.5, 52.1, BIG), "Pressure tank": (13.6, 28.5, BIG), "Storage tank": (50.9, 59.0, BIG), "Pipes": (18.7, 161.7, BIG), "Pipe rack": (15.7, 174.5, BIG), "Chimney with vessels": (21.4, 47.8, BIG),
    "Oil pump": (6.2, 16.9, BIG), "Lighthouse, tall": (9.5, 9.5, BIG), "Port crane": (30.3, 73.5, BIG), "Port barracks": (19.9, 35.8, BIG), "Satellite dish": (92.2, 95.9, BIG), "Yacht": (5.9, 22.0, SMALL),
    "Guard house": (17.0, 13.0, BIG), "Sheds in a row": (6.4, 38.2, BIG),
    "Level crossing signal": (1.0, 1.0, SMALL), "Buffer stop": (3.0, 2.0, SMALL),
}
NAMES = list(THINGS)
FACTORIES = ["Works, two halls", "Works, long hall", "Weaving shed", "Works, tower", "Warehouse, flat", "Works, raised roof", "Works, two houses", "Works, brick"]
# m the ground may fall under them.
FALL = {LOGS: 1.4, HEAP: 2.5, PIER: 1e9, YARD: 5.0, PAVED: 4.0, PARK: 7.0, PITCH: 1.8, PLAY: 1.6, GRAVES: 4.0, MARKET: 2.5, TOWER: 1.8, BALES: 1.2, CRATES: 1.0,
        SOLAR: 9.0, PYLON: 1e9, SLAB: 8.0, FENCE: 1e9, PIT: 1e9, DAM: 1e9, QUAY: 1e9, SUBSTATION: 2.5, MAST: 4.0, STACKS: 2.0}
FALL_BIG, FALL_SMALL = 2.6, 1.2  # a small one: from its one end to the other
LEVELLED = 3.0  # m a village's lot may fall before it is levelled; twice that for the long ones
WIDER = 1.0  # m of base around a big one


def fall(kind: int) -> float:
    """m the ground may fall under such a row; more, and it is left out."""
    if kind < THING:
        return FALL[kind]
    return FALL_BIG if THINGS[NAMES[kind - THING]][2] is BIG else FALL_SMALL


def level(kind: int) -> bool:
    """Whether the ground is levelled for it."""
    return kind in (PITCH, PLAY, 3, 5) or kind >= THING and THINGS[NAMES[kind - THING]][2] is BIG  # and villages.WORK, DEPOT


def counts(rows) -> int:
    """Real buildings among them."""
    return int((np.asarray(rows)[:, 8] < LOGS).sum())


def put(v, lot, kind, w, d, across=0.0, setback=0.0, turn=0.0):
    """A row on a lot: w x d as it lies there, `across` m to the right of its middle seen from the street, `setback` m behind its front. It looks to the
    street, turned by quarters."""
    right = np.array([-lot["in"][1], lot["in"][0]])
    at = lot["at"] + lot["in"] * (0.5 * lot["d"] - setback - 0.5 * d) + right * across
    q = int(round(turn)) % 4
    look = [lot["in"], right, -lot["in"], -right][q]
    if q % 2:
        w, d = d, w
    lot.setdefault("houses", []).append({"kind": kind, "at": at, "in": look, "w": w, "d": d, "floors": 0, "seed": float(v.more.random()), "setback": setback})


def thing(v, lot, name, across=0.0, setback=0.0, turn=0.0):
    w, d, _ = THINGS[name]
    if int(round(turn)) % 2:
        w, d = d, w
    put(v, lot, THING + NAMES.index(name), w, d, across, setback, turn)


def stacks(v, lot, first, last, rows, setback, high):
    """Blocks of containers from `first` to `last` m to the right of a lot's middle, `rows` of them deep, with ways between the blocks."""
    n = max(int(np.ceil((last - first) / 70.0)), 1)
    w = (last - first + 8.0) / n - 8.0
    for k in range(n):
        put(v, lot, STACKS, w, 2.6 * rows, first + 0.5 * w + k * (w + 8.0), setback)
        lot["houses"][-1]["floors"] = high


def cover(v, lot, kind=YARD, front=0.5, behind=1.0, beside=1.0):
    put(v, lot, kind, lot["w"] - 2.0 * beside, lot["d"] - front - behind, 0.0, front)


def works(v, lot, w, d, setback):
    """Around the workshop (w x d) on its lot of 44 x 42 m: what the place lives on. Its gate stays free."""
    f = v.p["function"]
    side = 0.5 * w + 1.2  # from the middle to the free ground beside it
    u = v.more.random
    cover(v, lot)
    if f == "farming":
        for s in (-1.0, 1.0):
            thing(v, lot, "Grain silo", s * (side + 4.1), setback + 0.5)
        put(v, lot, BALES, 9.0, 4.6, -15.0, 4.0)
        put(v, lot, CRATES, 5.0, 3.4, 16.0, 4.0)
    elif f == "logging":
        for s in (-1.0, 1.0):
            put(v, lot, LOGS, 6.0, 11.0, s * (side + 4.4), setback + 0.5)
        for a in (-15.0, 0.0, 15.0):
            put(v, lot, LOGS, 11.0, 6.0, a, setback + d + 4.0, 1.0)
        put(v, lot, CRATES, 5.0, 3.4, -16.0, 4.0)
    elif f in ("mining", "quarrying"):
        for s in (-1.0, 1.0):
            put(v, lot, HEAP, 9.0, 11.0, s * (side + 4.1), setback + 0.5)
        if f == "quarrying":
            for a in (-14.0, 0.0, 14.0):
                put(v, lot, HEAP, 11.0, 9.0, a, setback + d + 2.0)
        put(v, lot, CRATES, 5.0, 3.4, -16.0, 4.0)
    elif f == "fishing":
        for a in (-15.0, -5.5, 15.0):
            thing(v, lot, "Shipping container", a, setback + d + 4.0)
        put(v, lot, CRATES, 6.0, 3.4, -14.0, 4.0)
        put(v, lot, CRATES, 5.0, 3.4, 15.0, 5.0)
    else:
        for a, b in ((-15.0, 3.0), (-5.0, 3.0), (5.0, 3.0), (15.0, 3.0), (-15.0, 7.0), (5.0, 7.0)):
            if u() < 0.8:
                thing(v, lot, "Shipping container", a, setback + d + b)
        put(v, lot, CRATES, 6.0, 3.4, -15.0, 4.0)
        put(v, lot, CRATES, 5.0, 3.4, 16.0, 6.0)


def station(v, lot):
    """A petrol station on a lot of 34 x 42 m or more."""
    cover(v, lot, PAVED)
    thing(v, lot, "Petrol station", 0.0, 3.0)


def market(v, lot, rows=2, behind=8.0):
    """Stalls across a paved lot."""
    cover(v, lot, PAVED)
    n = int((lot["d"] - behind - 4.0) / 7.0)
    for k in range(min(rows, n)):
        put(v, lot, MARKET, lot["w"] - 7.0, 3.0, 0.0, 4.0 + 7.0 * k)


def village(v, rows):
    """The rest of a village or a small town: the pieces that need a lot of their own. rows(w, d): free places as (cost, lot), the nearest to the middle first."""
    f, town = v.p["function"], v.p["tier"] == "town"

    def lot(w, d, cost, fill, most=1e9):
        for c in sorted(rows(lambda: w, lambda: d), key=cost):
            if cost(c) > most:
                return None
            if v._free(c[1], 1.2) and np.ptp(v.L.height(c[1]["corners"])) < LEVELLED * (1.0 + (w > 50.0)):
                v.lots.append(c[1])
                fill(c[1])
                return c[1]
        return None
    out = lambda c: -c[0]  # the farthest from the middle
    off = lambda houses: lambda c: abs(c[0] - 3.0 * houses)  # behind so many houses
    own = lambda kind: lambda t: cover(v, t, kind)
    if town or f == "trade" and v.want >= 16:
        lot(27.0, 26.0, lambda c: c[0], lambda t: market(v, t))
    if v.want >= 12:
        lot(18.0, 18.0, off(8), own(PLAY))
    if town:
        lot(44.0, 38.0, off(12), own(PARK))
    if town or (v.want >= 26 and f in ("trade", "farming")):
        lot(38.0, 42.0, lambda c: abs(c[0] - 5.0 * v.want), lambda t: station(v, t))
    if v.want >= 18:
        lot(9.0, 9.0, out, lambda t: put(v, t, TOWER, 7.0, 7.0, 0.0, 1.0))
    if v.want >= 10:
        lot(70.0, 46.0, lambda c: abs(c[0] - 6.0 * v.want), own(PITCH))
    if v.want >= 14:
        lot(24.0, 30.0, off(20), own(GRAVES))
    if town:
        for name in (FACTORIES[7], "Workshop") if v.want < 90 else (FACTORIES[5], FACTORIES[7], "Workshop"):
            w, d, _ = THINGS[name]

            def factory(t, name=name):
                cover(v, t, PAVED)
                thing(v, t, name, 0.0, 12.0)
                put(v, t, CRATES, 6.0, 3.4, -0.5 * t["w"] + 5.0, 3.0)
            lot(w + 8.0, d + 18.0, lambda c: abs(c[0] - 7.0 * v.want), factory)
    if f == "logging":
        lot(10.0, 10.0, out, lambda t: thing(v, t, "Fire lookout, tall", 0.0, 1.5))
    near = (lambda c: float(np.hypot(*(c[1]["at"] - v.goal)))) if v.goal is not None else out
    if f == "mining":
        def frame(t):
            cover(v, t)
            thing(v, t, "Mine headframe", 0.0, 2.0)
        lot(58.0, 62.0, near, frame)
    if f == "fishing" and v.goal is not None:
        if float(v.site.at(v.site.g, v.goal)[0]) < 0.5:
            lot(13.0, 13.0, near, lambda t: thing(v, t, "Lighthouse, short", 0.0, 1.5), 400.0)
        v.rows += pier(v)


def pier(v) -> list:
    """From the shore nearest to the end of a village's lane, straight out to deep water. The plugin finds the real shore along its line."""
    from scipy import ndimage
    s = v.site
    ends = [v.at] + [v.L.roads[k]["p"][-1, :2] for k in v.own]
    p = min(ends, key=lambda e: float(np.hypot(*(e - v.goal))))
    found = s.nearest(s.water)
    if found is None:
        return []
    shore = found[1](p)
    off = ndimage.distance_transform_edt(s.water) * 10.0  # m to land
    best = max((float(s.at(off, shore + 45.0 * np.array([np.sin(a), np.cos(a)]))[0]), -abs(k), k) for k, a in enumerate(np.arange(24) * np.pi / 12.0))
    if best[0] < 28.0 or not s.cell(shore)[2][0]:
        return []
    a = best[2] * np.pi / 12.0
    way = np.array([np.sin(a), np.cos(a)])
    if any(np.hypot(*(t["at"] - shore)) < 0.5 * np.hypot(t["w"], t["d"]) + 30.0 for t in v.lots):
        return []
    return [{"kind": PIER, "at": shore + 14.0 * way, "in": way, "w": 2.8, "d": 44.0, "floors": 0, "seed": float(v.more.random())}]


def city(v, special, ways):
    """What a city has besides its blocks. special(share of its radius, w, d, m the ground may fall): the free lot nearest to that far out, taken, or None."""
    people, more = v.p["people"], v.more
    t = special(0.0, 70.0, 62.0, 3.0)
    if t is not None:  # the square
        cover(v, t, PAVED)
        thing(v, t, "Statue", 0.0, 27.0)
        for setback in (4.0, 11.0, 46.0, 53.0):
            put(v, t, MARKET, 24.0, 3.0, -18.0, setback)
            if setback != 11.0:
                put(v, t, MARKET, 24.0, 3.0, 18.0, setback)
    for k in range(2 + int(people / 3e4)):  # parks, the first beside the square
        t = special(0.12 + 0.7 * k / (2 + people / 3e4), 74.0 if k % 2 == 0 else 48.0, 58.0, 5.0)
        if t is not None:
            cover(v, t, PARK)
    for k in range(3 + int(people / 2.5e4)):
        t = special(0.3 + 0.65 * k / (3 + people / 2.5e4), 20.0, 20.0, 1.6)
        if t is not None:
            cover(v, t, PLAY)
    for k in range(1 + int(people / 5e4)):
        t = special(0.62 + 0.12 * k, 96.0 if k == 0 else 70.0, 60.0 if k == 0 else 46.0, 1.6)
        if t is not None:
            cover(v, t, PITCH)
    t = special(0.8, 60.0, 56.0, 4.0)
    if t is not None:
        cover(v, t, GRAVES)
    for k in range(1 + (people > 6e4)):
        t = special(0.75 + 0.15 * k, 10.0, 10.0, 1.6)
        if t is not None:
            put(v, t, TOWER, 8.0, 8.0, 0.0, 1.0)
    for k in range(2 + int(people / 7e4)):
        t = special(0.35 + 0.5 * k / (2 + people / 7e4), 34.0, 42.0, 2.0)
        if t is not None:
            station(v, t)
    if people > 5e4:
        t = special(0.2, 61.0, 74.0, 2.4)
        if t is not None:
            thing(v, t, "Parking garage", 0.0, 2.5)
    for k in range(1 + (people > 6e4) + (people > 1.2e5)):
        t = special(0.24 + 0.12 * k, 64.0, 62.0, 2.4)
        if t is not None:
            cover(v, t)
            thing(v, t, "Building site, " + ("low" if k % 2 else "tall"), -6.0, 3.0)
            thing(v, t, "Tower crane", 24.0, 3.0, 2.0 * (more.random() < 0.5))
    for k in range(1 + int(people / 6e4)):  # open markets
        t = special(0.4 + 0.2 * k, 36.0, 30.0, 2.5)
        if t is not None:
            market(v, t, 3, 4.0)
    # Factories stand with the depots, on the ways out.
    names = [FACTORIES[k] for k in more.permutation(len(FACTORIES))]
    for name in names[:3 + int(people / 3e4)]:
        w, d, _ = THINGS[name]
        t = ways(w + 14.0, d + 16.0)
        if t is None:
            continue
        cover(v, t, PAVED)
        thing(v, t, name, 0.0, 12.0)
        put(v, t, CRATES, 6.0, 3.4, -0.5 * t["w"] + 5.0, 3.0)
        thing(v, t, "Shipping container", 0.5 * t["w"] - 6.0, 3.0)
    for _ in range(1 + int(people / 6e4)):
        t = ways(62.0, 32.0)
        if t is None:
            break
        cover(v, t, PAVED)
        thing(v, t, "Tank, 25 m", -16.0, 3.0)
        thing(v, t, "Tank, 17 m", 8.0, 4.0)
        thing(v, t, "Chimney, 60 m", 24.0, 8.0)
