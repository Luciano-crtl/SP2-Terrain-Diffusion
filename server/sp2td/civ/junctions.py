"""Large highways, interchanges and roundabouts (stage C6e): what the roads of a region become when its towns stand.

widen(): the main road between two large cities has two lanes each way where nobody lives beside it. build(): a paved road that ends at such a highway
gets a trumpet, the interchange of the game's own islands: it crosses over the highway, one lane winds down in a loop, one around it, two turn off
before the bridge. All of it is laid along the highway (s: m along it, v: m to its left; traffic keeps to the right), so it follows its bends and its slope, on
level ground of its own (roads.py, "pad"); what stands higher than that is a bridge. Where roads cross in a city, and where paved ones meet outside, there
are roundabouts.
"""
from __future__ import annotations

import numpy as np
from scipy import ndimage
from scipy.spatial import cKDTree

from . import settle

HOUSES = 120.0  # m from the nearest building a highway is wide
RUN = 1500.0  # m of it at least
OVER = 7.0  # m the crossing road is over the highway
CREST = 30.0  # m to each side it is that high
CLIMB = 0.06
LOOP = 48.0  # m, radius
ROOM = 345.0  # m of the highway to each side that the lanes need
PAD = (-68.0, 72.0, -18.0, 148.0)  # the level ground: from, to (m along), its middle line (m to the left), half its width
DEEPEST, MEAN = 10.0, 4.5  # m of cut or fill there
INNER, OUTER = 320.0, 210.0  # m: the least radius of the highway there, with the loop inside the bend, and outside
UNDER = 0.03  # m a lane lies under the road it leaves or joins
FINE = 6.0  # m between the points of the lanes


def _roads():
    from . import roads
    return roads


def _along(p):
    return np.r_[0.0, np.cumsum(np.hypot(*np.diff(p[:, :2], axis=0).T))]


def _cut(r, a, b, tied):
    """The part of a road between its points a and b."""
    q = {k: v for k, v in r.items() if k not in ("p", "tied", "shut")}
    old, shut = r.get("tied", (False, False)), r.get("shut", (False, False))
    first, last = a == 0, b == len(r["p"]) - 1
    q["p"] = np.ascontiguousarray(r["p"][a:b + 1])
    q["tied"] = (old[0] if first else tied, old[1] if last else tied)
    q["shut"] = (shut[0] and first, shut[1] and last)
    return q


def _houses(built):
    at = [v["houses"][:, :2] + (v["x"], v["z"]) for v in built if len(v["houses"])]
    return cKDTree(np.concatenate(at)) if at else None


# --- highways ----------------------------------------------------------------------------------------------------------

def widen(L, built) -> None:
    R = _roads()
    wide = R.CODE["motorway"]
    tree = _houses(built)
    out, km = [], 0.0
    gate = 1.2 * R.STUB * L.big
    for r in L.roads:
        if not r.get("big") or r["kind"] != R.CODE["main"]:
            out.append(r)
            continue
        p = r["p"]
        s = _along(p)
        free = tree.query(p[:, :2])[0] > HOUSES if tree is not None else np.ones(len(p), dtype=bool)
        i, j = L.sample(p[:, 0], p[:, 1])
        edge = np.minimum(np.minimum(i, j), L.n - 1 - np.maximum(i, j)) * L.m < gate
        label, n = ndimage.label(free)
        for k in range(1, n + 1):
            w = np.nonzero(label == k)[0]
            open_end = edge[w[0]] or edge[w[-1]] or (r.get("shut", (False, False))[0] and w[0] == 0) or (r.get("shut", (False, False))[1] and w[-1] == len(p) - 1)
            if s[w[-1]] - s[w[0]] < (300.0 if open_end else RUN) or len(w) < 8:
                free[w] = False
        label, n = ndimage.label(~free)
        for k in range(1, n + 1):  # nor is it narrow for a few metres only
            w = np.nonzero(label == k)[0]
            if len(w) < 8 and tree is not None and tree.query(p[w, :2])[0].min() > 60.0:
                free[w] = True
        cuts = [0, *(np.nonzero(np.diff(free.astype(int)))[0] + 1).tolist(), len(p) - 1]
        cuts = [c for n, c in enumerate(cuts) if n in (0, len(cuts) - 1) or 5 <= c <= len(p) - 6]
        for a, b in zip(cuts[:-1], cuts[1:]):
            q = _cut(r, a, b, True)
            if free[(a + b) // 2]:
                q["kind"] = wide
                km += (s[b] - s[a]) / 1000.0
            out.append(q)
    L.roads[:] = out
    ends = {}
    for r in L.roads:
        for e in (0, -1):
            ends[tuple(np.round(r["p"][e, :2], 1))] = r["kind"]
    for t in L.tubes:
        if t.get("big") and all(ends.get(tuple(np.round(t["p"][e, :2], 1))) == wide for e in (0, -1)):
            t["kind"] = wide
            km += _along(t["p"])[-1] / 1000.0
    L.info["motorwayKm"] = round(km, 1)


# --- lanes -------------------------------------------------------------------------------------------------------------

def fillet(corners, step: float = FINE) -> np.ndarray:
    """A line through corners (u, v, radius), each rounded with its radius (less where there is no room)."""
    c = np.array([p[:2] for p in corners], dtype=np.float64)
    r = [p[2] if len(p) > 2 else 0.0 for p in corners]
    out = [c[0]]
    legs = np.hypot(*np.diff(c, axis=0).T)
    for k in range(1, len(c) - 1):
        a, b = (c[k] - c[k - 1]) / legs[k - 1], (c[k + 1] - c[k]) / legs[k]
        turn = np.arctan2(a[0] * b[1] - a[1] * b[0], a @ b)
        if abs(turn) < 1e-3 or r[k] <= 0.0:
            out.append(c[k])
            continue
        t = np.tan(abs(turn) / 2.0)
        cut = min(r[k] * t, 0.5 * legs[k - 1] if k > 1 else legs[k - 1], 0.5 * legs[k] if k < len(c) - 2 else legs[k])
        radius = cut / t
        n = np.array([-a[1], a[0]]) * np.sign(turn)
        middle = c[k] - cut * a + radius * n
        for f in np.linspace(0.0, turn, max(int(np.ceil(abs(turn) * radius / step)), 2) + 1):
            cs, sn = np.cos(f), np.sin(f)
            d = -radius * n
            out.append(middle + (cs * d[0] - sn * d[1], sn * d[0] + cs * d[1]))
    out.append(c[-1])
    return _roads()._resample(np.array(out), step)


class _Frame:
    """Places along a road: (s, v), v to the left of the way it runs."""

    def __init__(self, p):
        self.p, self.s = p, _along(p)
        t = np.gradient(p[:, :2], axis=0)
        self.t = ndimage.gaussian_filter1d(t / np.maximum(np.hypot(*t.T), 1e-9)[:, None], 1.5, axis=0, mode="nearest")

    def place(self, s, v):
        x, z = (np.interp(s, self.s, self.p[:, k]) for k in (0, 1))
        a, b = (np.interp(s, self.s, self.t[:, k]) for k in (0, 1))
        n = np.maximum(np.hypot(a, b), 1e-9)
        return np.column_stack([x - b / n * v, z + a / n * v])

    def height(self, s):
        return np.interp(s, self.s, self.p[:, 2])

    def find(self, q):
        """(s, v) of a place, by the nearest point."""
        d = np.hypot(self.p[:, 0] - q[0], self.p[:, 1] - q[1])
        k = int(np.argmin(d))
        t = self.t[k] / max(np.hypot(*self.t[k]), 1e-9)
        e = np.asarray(q[:2]) - self.p[k, :2]
        return float(self.s[k] + e @ t), float(t[0] * e[1] - t[1] * e[0])


def _smooth(t):
    t = np.clip(t, 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def _hump(v):
    """m the crossing road stands over the highway, v m from it."""
    h = OVER - CLIMB * np.maximum(np.abs(v) - CREST, 0.0)
    a = 0.6  # m around both corners of that line
    h = np.where(h < a, np.maximum(h + a, 0.0) ** 2 / (4.0 * a), h)
    h = OVER - h
    return OVER - np.where(h < a, np.maximum(h + a, 0.0) ** 2 / (4.0 * a), h)


def _lane(F, s0, line, height):
    """A lane from its line (u, v from the crossing) and height over the highway along it (m along, whole length -> m)."""
    t = _along(line)
    u = line[:, 0]
    soft = np.sign(u) * np.maximum(np.abs(u) - 10.0, 0.0)  # beside the crossing road it has that one's height
    q = F.place(s0 + u, line[:, 1])
    return np.ascontiguousarray(np.column_stack([q, F.height(s0 + soft) + height(t, t[-1]) - UNDER]))


def _hermite(a, ta, b, tb, n):
    t = np.linspace(0.0, 1.0, n)[:, None]
    d = np.hypot(*(b - a))
    return ((2 * t ** 3 - 3 * t ** 2 + 1) * a + (t ** 3 - 2 * t ** 2 + t) * d * ta + (3 * t ** 2 - 2 * t ** 3) * b + (t ** 3 - t ** 2) * d * tb)


def _radius(p) -> float:
    e = np.diff(p[:, :2], axis=0)
    turn = np.abs(np.arctan2(e[:-1, 0] * e[1:, 1] - e[:-1, 1] * e[1:, 0], (e[:-1] * e[1:]).sum(1)))
    return float((np.hypot(*e.T).mean() / np.maximum(turn, 1e-9)).min())


def trumpet(L, m: int, b: int, end: int, tree, spots) -> dict | None:
    """Road b ends (end: 0 or -1) at highway m: {"roads": replacements by index, "new": lanes, "pad": its ground}, or None: no room."""
    R = _roads()
    M, B = L.roads[m], L.roads[b]
    halfM, halfB = (R.KINDS[r["kind"]].half for r in (M, B))
    q = B["p"] if end == 0 else B["p"][::-1]  # from the highway on
    sb = _along(q)
    if sb[-1] < 420.0:
        return None
    F = _Frame(M["p"])
    if F.find(q[min(int(np.searchsorted(sb, 250.0)), len(q) - 1)])[1] > 0.0:
        F = _Frame(M["p"][::-1])
    meet = F.find(q[0])[0]
    lane = 2.6 if halfB < 6.0 else 6.0  # from the middle of the crossing road to its lanes
    out = halfM + 1.5  # from the middle of the highway to the lanes beside it
    big = L.big
    best = None
    others = [r["p"][:, :2] for k, r in enumerate(L.roads) if k not in (m, b)] + [t["p"][:, :2] for t in L.tubes]
    others = cKDTree(np.concatenate(others)) if others else None
    for shift in sorted(np.arange(-600.0, 601.0, 60.0), key=abs):
        s0 = meet + shift
        if s0 < ROOM + 30.0 or s0 > F.s[-1] - ROOM - 30.0:
            continue
        # the highway: nearly straight, no hump, nobody near, no other road
        x = np.linspace(s0 - ROOM, s0 + ROOM, 47)
        c = F.place(x, 0.0)
        e = np.diff(c, axis=0)
        turn = ndimage.uniform_filter1d(np.diff(np.unwrap(np.arctan2(e[:, 1], e[:, 0]))), 5) / 15.0  # 1/m, to the left
        if turn.max() * INNER > 1.0 or turn.min() * OUTER < -1.0 or np.abs(np.diff(F.height(x)) / 15.0).max() > 0.068:
            continue
        a, w = np.meshgrid(np.arange(-210.0, 216.0, 30.0), np.arange(-170.0, 131.0, 30.0))
        pad = F.place(s0 + a.ravel(), w.ravel())
        over = L.height(pad) - F.height(s0 + a.ravel())
        if np.abs(over).max() > DEEPEST or np.abs(over).mean() > MEAN:
            continue
        i, j = (np.rint(k).astype(int) for k in L.sample(pad[:, 0], pad[:, 1]))
        if min(i.min(), j.min()) < 12 or max(i.max(), j.max()) > L.n - 13:
            continue
        k = L.n // len(L.floor)
        if (L.mult[i, j] <= 0.0).any() or np.isfinite(L.floor[i // k, j // k]).any():
            continue
        if tree is not None and tree.query(pad)[0].min() < 60.0 or others is not None and min(others.query(pad)[0].min(), others.query(c)[0].min()) < 45.0:
            continue
        if any(np.hypot(*(p - c[23])) < 900.0 for p in spots):
            continue
        cost = float(np.abs(over).mean()) + abs(shift) / 150.0
        if best is not None and cost >= best[0]:
            continue
        # the crossing road: from where it leaves its old line to the highway, square, and over it
        foot = F.place(np.array([s0]), np.array([-185.0]))[0]
        ahead = F.place(np.array([s0, s0]), np.array([-185.0, -175.0]))
        square = (ahead[1] - ahead[0]) / 10.0
        way = None
        for far in np.arange(300.0, min(sb[-1] - 60.0, 1100.0 * big), 60.0):
            n = int(np.searchsorted(sb, far))
            if n < 3 or n > len(q) - 4:
                continue
            t = q[n - 1, :2] - q[n + 1, :2]
            t /= max(np.hypot(*t), 1e-9)
            d = np.hypot(*(foot - q[n, :2]))
            if d < 90.0 or F.find(q[n])[1] > -230.0:
                continue
            link = _hermite(q[n, :2], t, foot, square, max(int(d / 15.0), 6) + 1)
            link = R._resample(link, 15.0)
            if _radius(link) < 85.0:
                continue
            i, j = (np.rint(k).astype(int) for k in L.sample(link[:, 0], link[:, 1]))
            if min(i.min(), j.min()) < 5 or max(i.max(), j.max()) > L.n - 6 or (L.mult[i, j] <= 0.0).any():
                continue
            if tree is not None and tree.query(link)[0].min() < 45.0:
                continue
            y0, y1 = q[n, 2], float(F.height(s0))
            slope = np.clip((q[n - 1, 2] - q[n + 1, 2]) / max(sb[n + 1] - sb[n - 1], 1e-9), -0.08, 0.08)
            s = _along(link)
            f = s / s[-1]
            y = (2 * f ** 3 - 3 * f ** 2 + 1) * y0 + (f ** 3 - 2 * f ** 2 + f) * s[-1] * slope + (3 * f ** 2 - 2 * f ** 3) * y1
            if np.abs(np.diff(y) / np.diff(s)).max() > 0.09 or np.abs(L.height(link) - y).max() > 14.0:
                continue
            way = n, np.column_stack([link, y])
            break
        if way is None:
            continue
        best = cost, s0, way
        if cost < 2.5:
            break
    if best is None:
        return None
    _, s0, (n, link) = best
    v = np.linspace(-185.0, 22.0, 24)
    top = np.column_stack([F.place(np.full(len(v), s0), v), F.height(s0) + _hump(v)])
    line = np.concatenate([q[:n - 1:-1], link[1:], top[1:]])  # towards the highway
    crossing = {**B, "p": np.ascontiguousarray(line), "tied": (B.get("tied", (False, False))[0 if end else 1], True), "shut": (B.get("shut", (False, False))[0 if end else 1], False)}
    # The loop on the side where the ground asks for less.
    side = 1.0 if float(np.abs(L.height(F.place(s0 + np.linspace(20.0, 130.0, 8), np.full(8, 60.0))) - F.height(s0)).mean()) <= float(
        np.abs(L.height(F.place(s0 - np.linspace(20.0, 130.0, 8), np.full(8, 60.0))) - F.height(s0)).mean()) else -1.0
    rel = OVER
    down = lambda t, long, a, z: rel * (1.0 - _smooth((t - a) / max(long - a - z, 1.0)))
    r = LOOP
    lanes = []
    mirror = lambda line: line * (side, 1.0)
    loop = fillet([(lane, 22.0), (lane, out + 2 * r, r), (lane + 2 * r, out + 2 * r, r), (lane + 2 * r, out, r), (-110.0, out, 400.0), (-180.0, out - 4.5)])
    lanes.append(_lane(F, s0, mirror(loop), lambda t, long: down(t, long, 4.0, 110.0 + lane + r + 70.0 + 15.0)))
    high = out + 2 * r + 13.0
    outer = fillet([(-lane, 22.0), (-lane, high, r + 9.0), (lane + 2 * r + 20.0, high, 60.0), (lane + 2 * r + 95.0, out, 90.0), (290.0, out, 400.0), (340.0, out - 4.5)])
    lanes.append(_lane(F, s0, mirror(outer), lambda t, long: down(t, long, 4.0, 160.0)))
    beside = halfB + 1.5
    C = _Frame(crossing["p"])
    foot = C.find(F.place(np.array([s0]), np.array([-185.0]))[0])[0]
    for k in (1.0, -1.0):
        # Clear of it from where it starts to climb; until there it goes along, wherever that road bends.
        turn = fillet([(k * max(beside - 4.5, 0.5), -250.0), (k * beside, -205.0, 300.0), (k * (halfB + 3.6), -155.0, 300.0), (k * (halfB + 3.6), -out, 125.0), (k * 240.0, -out, 400.0), (k * 310.0, -out + 4.5)])
        q_ = _lane(F, s0, turn, lambda t, long: np.zeros_like(t))
        w = 1.0 - _smooth((np.abs(turn[:, :1]) - halfB - 3.6) / 45.0)
        q_[:, :2] = C.place(foot + turn[:, 1] + 185.0, -turn[:, 0]) * w + q_[:, :2] * (1.0 - w)
        lanes.append(q_)
    # Under the crossing road before the turn: its height there, wherever that road bends.
    d, y = R._nearest(np.ascontiguousarray(np.concatenate([q_[:, 0] for q_ in lanes[2:]])), np.ascontiguousarray(np.concatenate([q_[:, 1] for q_ in lanes[2:]])), crossing["p"])
    at = 0
    for q_ in lanes[2:]:
        k = slice(at, at + len(q_))
        at += len(q_)
        v_ = np.array([F.find(e)[1] for e in q_])
        w = np.where(v_ < -150.0, 1.0 - _smooth((d[k] - halfB - 2.0) / 25.0), 0.0) * _smooth((-v_ - 150.0) / 15.0)
        q_[:, 2] = q_[:, 2] * (1.0 - w) + (y[k] - UNDER) * w
    for q_ in lanes:  # and the highway's where they run into it
        d, y = R._nearest(np.ascontiguousarray(q_[:, 0]), np.ascontiguousarray(q_[:, 1]), M["p"])
        w = 1.0 - _smooth((d - halfM - 2.0) / 15.0)
        w[:len(w) // 2] = 0.0  # it starts on the bridge
        q_[:, 2] = q_[:, 2] * (1.0 - w) + (y - UNDER) * w
    a, b_, off, half = PAD
    s = np.linspace(s0 + a, s0 + b_, 8)
    pad = {"kind": R.CODE["pad"], "half": half, "p": np.ascontiguousarray(np.column_stack([F.place(s, np.full(8, off)), F.height(s)]))}
    return {"road": crossing, "lanes": [{"kind": R.CODE["ramp"], "p": q_, "tied": (True, True)} for q_ in lanes], "pad": pad, "at": F.place(np.array([s0]), np.array([0.0]))[0]}


# --- roundabouts -------------------------------------------------------------------------------------------------------

def _node(L, at, reach):
    """The roads through or to a place: [(road, first point past `reach` before it or None, the same after it)]."""
    out = []
    for k, r in enumerate(L.roads):
        p = r["p"]
        d = np.hypot(p[:, 0] - at[0], p[:, 1] - at[1])
        if d.min() > reach + 25.0:
            continue
        q = np.column_stack([np.interp(np.arange(0.0, len(p) - 0.99, 0.1), np.arange(len(p)), p[:, c]) for c in range(2)])
        d = np.hypot(q[:, 0] - at[0], q[:, 1] - at[1])
        inside = np.nonzero(d < reach)[0]
        if len(inside):
            if (np.diff(inside) > 1).any():
                return None  # it comes by twice
            out.append((k, inside[0] / 10.0, inside[-1] / 10.0, float(d.min())))
    return out


def ring(L, at, radius: float, half: float, built, kinds=(1, 2, 3, 5), spare=3) -> bool:
    """A roundabout around a place where roads meet: they end at it."""
    R = _roads()
    at = np.asarray(at, dtype=np.float64)
    roads = _node(L, at, radius)
    if not roads or any(L.roads[k]["kind"] not in kinds for k, *_ in roads):
        return False
    arms, parts = [], []
    for k, i, j, near in roads:
        p = L.roads[k]["p"]
        if near > 6.0:
            return False  # one that only passes
        s = _along(p)
        cut = lambda t: np.array([np.interp(t, np.arange(len(p)), p[:, c]) for c in range(3)])
        for back, t in ((True, i), (False, j)):
            if (back and i <= 0.05) or (not back and j >= len(p) - 1.1):
                continue
            e = cut(t)
            left = np.interp(t, np.arange(len(p)), s)
            long = left if back else s[-1] - left
            if long < 70.0:
                return False
            on = at + (e[:2] - at) * radius / max(np.hypot(*(e[:2] - at)), 1e-9)
            arms.append((k, back, t, on, float(e[2])))
    if len(arms) < 3:
        return False
    turn = np.sort([np.arctan2(*(a[3] - at)) for a in arms])
    if np.diff(np.r_[turn, turn[0] + 2.0 * np.pi]).min() * radius < 14.0:  # two of them side by side
        return False
    # Its plane, as steep as the roads there but no steeper than 3.5 %.
    m = np.array([[*(a[3] - at), 1.0] for a in arms])
    y = np.array([a[4] for a in arms])
    g, *_ = np.linalg.lstsq(np.vstack([m, np.diag([4.0, 4.0, 0.0])]), np.r_[y, 0.0, 0.0, 0.0], rcond=None)
    tilt = np.hypot(g[0], g[1])
    if tilt > 0.035:
        g[:2] *= 0.035 / tilt
        g[2] = (y - m[:, :2] @ g[:2]).mean()
    level = lambda q: g[2] + (np.asarray(q)[..., :2] - at) @ g[:2]
    if max(abs(level(a[3]) - a[4]) for a in arms) > 1.6:
        return False
    gone = []
    for v in built:
        h = v["houses"]
        d = np.array([v["x"], v["z"]]) - at + h[:, :2]
        near = np.hypot(*d.T) < radius + half + 80.0
        if not near.any():
            continue
        sn, cs = np.sin(h[:, 2]), np.cos(h[:, 2])
        a, b = np.abs(d[:, 0] * cs - d[:, 1] * sn) - 0.5 * h[:, 3], np.abs(d[:, 0] * sn + d[:, 1] * cs) - 0.5 * h[:, 4]
        hit = near & (np.hypot(np.maximum(a, 0.0), np.maximum(b, 0.0)) < radius + half + 2.5)
        if hit.any():
            gone.append((v, hit))
    if sum(int((v["houses"][hit, 8] < 6).sum()) for v, hit in gone) > spare:
        return False
    for v, hit in gone:
        v["houses"] = v["houses"][~hit]
    for k in {a[0] for a in arms} | {r[0] for r in roads}:
        r, mine = L.roads[k], [a for a in arms if a[0] == k]
        p, first = r["p"], True
        tied, shut = r.get("tied", (False, False)), r.get("shut", (False, False))
        for _, back, t, on, _y in mine:
            q = p[:int(np.floor(t)) + 1] if back else p[int(np.ceil(t)):][::-1]
            if np.hypot(*(q[-1, :2] - on)) < 4.0:
                q = q[:-1]
            q = np.concatenate([q, [[*on, level(on)]]])
            s = _along(q)
            w = 1.0 - _smooth((s[-1] - s) / min(110.0, 0.8 * s[-1]))
            old = float(q[-2, 2]) + (float(np.interp(t, np.arange(len(p)), p[:, 2])) - float(q[-2, 2]))
            q[:, 2] += (level(on) - old) * w
            q[-1, 2] = level(on)
            q = np.ascontiguousarray(q if back else q[::-1])
            part = {**r, "p": q, "tied": (tied[0], True) if back else (True, tied[1]), "shut": (shut[0], False) if back else (False, shut[1])}
            if first:
                L.roads[k], first = part, False
            else:
                parts.append(part)
        if first:  # it lay inside altogether
            L.roads[k] = None
    turn = np.r_[turn, turn[0] + 2.0 * np.pi]
    k = int(np.argmax(np.diff(turn)))
    start = 0.5 * (turn[k] + turn[k + 1])
    a = start - np.linspace(0.0, 2.0 * np.pi, max(int(np.ceil(2.0 * np.pi * radius / 4.0)), 24) + 1)  # against the clock, as the traffic goes
    q = at + radius * np.column_stack([np.sin(a), np.cos(a)])
    q[-1] = q[0]
    L.roads[:] = [r for r in L.roads if r is not None] + parts
    L.roads.append({"kind": R.CODE["ring"], "p": np.ascontiguousarray(np.column_stack([q, level(q)])), "tied": (True, True)})
    return True


def _meetings(L, kinds):
    """The places where roads of these kinds end on or cross one another: [(place, arms)]."""
    found: list = []
    ways = [(k, r) for k, r in enumerate(L.roads) if r["kind"] in kinds]
    for k, r in ways:
        for e in (0, -1):
            q = r["p"][e, :2]
            for n, o in ways:
                if n == k or np.abs(o["p"][:, :2] - q).max(1).min() > 1.0:
                    continue
                d = np.hypot(*(o["p"][:, :2] - q).T)
                at = int(np.argmin(d))
                arms = 1 if at in (0, len(d) - 1) else 2
                for f in found:
                    if np.hypot(*(f[0] - q)) < 7.0:
                        f[1][k, e] = 1
                        f[1][n, "x" if arms == 2 else (0 if at == 0 else -1)] = arms
                        break
                else:
                    found.append((q.copy(), {(k, e): 1, (n, "x" if arms == 2 else (0 if at == 0 else -1)): arms}))
    return [(q, sum(a.values()), sorted({L.roads[k]["kind"] for k, _ in a})) for q, a in found]


def build(L, built) -> None:
    R = _roads()
    wide, main, second, avenue = (R.CODE[k] for k in ("motorway", "main", "second", "avenue"))
    tree = _houses(built)
    spots, tried = [], 0
    # Interchanges: the largest roads first.
    while True:
        found = None
        for b, r in sorted(enumerate(L.roads), key=lambda t: (t[1]["kind"] != wide, t[1]["kind"] != main, t[0])):
            if r["kind"] not in (wide, main, second, 0) or r.get("asked"):
                continue
            for end in (0, -1):
                q = r["p"][end, :2]
                for m, o in enumerate(L.roads):
                    if m != b and o["kind"] == wide and not (o["p"].min(0)[:2] > q + 2.0).any() and not (o["p"].max(0)[:2] < q - 2.0).any():
                        d = np.hypot(*(o["p"][:, :2] - q).T)
                        if d.min() < 1.0 and 3 < int(np.argmin(d)) < len(d) - 4:
                            found = m, b, end
                            break
                if found:
                    break
            if found:
                break
        if not found:
            break
        m, b, end = found
        L.roads[b]["asked"] = True
        tried += 1
        made = trumpet(L, m, b, end, tree, spots)
        if made is None:
            continue
        r = made["road"]
        if r["kind"] == 0:  # what leads to an interchange is paved
            r["kind"] = second
        L.roads[b] = r
        L.roads += made["lanes"]
        L.pads.append(made["pad"])
        spots.append(made["at"])
        p = made["pad"]["p"]
        i, j = np.ogrid[:L.n, :L.n]
        for x, z, _ in p:
            a, c = L.sample(x, z)
            L.mult[(i - a) ** 2 + (j - c) ** 2 < ((made["pad"]["half"] + 40.0) / L.m) ** 2] = 0.0
    L.info["interchanges"], L.info["crossings"] = len(spots), tried
    # Roundabouts: in the cities where the most roads meet, elsewhere where paved ones do.
    rings = 0
    for v in built:
        if v["tier"] != settle.CITY:
            continue
        c = np.array([v["x"], v["z"]])
        most = int(np.clip(v["people"] // 45000 + 1, 1, 4))
        where = [(q, n, kinds) for q, n, kinds in _meetings(L, (main, avenue)) if np.hypot(*(q - c)) < 1500.0]
        size = np.quantile([np.hypot(*(q - c)) for q, *_ in where], 0.8) if where else 0.0
        placed: list = []
        for q, n, kinds in sorted(where, key=lambda t: (-(t[1] >= 4), -(main in t[2]), abs(np.hypot(*(t[0] - c)) - 0.5 * size))):
            if len(placed) >= most:
                break
            if np.hypot(*(q - c)) > 1.15 * size or any(np.hypot(*(q - p)) < 330.0 for p in placed):
                continue
            if ring(L, q, 17.5, 4.5, built):
                placed.append(q)
        rings += len(placed)
    for q, n, kinds in _meetings(L, (main, second, wide)):
        if wide in kinds and n >= 3 and not any(np.hypot(*(q - s)) < 700.0 for s in spots):  # no room for an interchange there
            rings += ring(L, q, 31.0, 4.5, built, (main, second, wide), spare=0)
        elif n >= 3 and not any(np.hypot(*(q - s)) < 700.0 for s in spots) and not any(v["tier"] == settle.CITY and np.hypot(q[0] - v["x"], q[1] - v["z"]) < 900.0 for v in built):
            rings += ring(L, q, 21.0, 4.5, built, spare=1)
    L.info["roundabouts"] = rings
