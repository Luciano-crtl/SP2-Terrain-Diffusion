"""The streets and lots of a city (stage C6a), on top of villages.py: a net of blocks that follows the main road through it.

Long streets run beside the main road and bend with it, less the farther off they are; short ones join them. Whatever would stand on steep or wet
ground, or run into another road at a sharp angle, is left out, so the net frays where the land does not allow it. High buildings stand in the middle, rows
of lower ones around it, houses at the edge, depots where the main road leaves. A city is much smaller than its people would need.
"""
from __future__ import annotations

import numpy as np
from scipy.spatial import cKDTree

from . import villages as V, yards

AVENUE = 3  # as roads.KINDS: a paved street
LONG, SHORT = 105.0, 140.0  # m between the streets beside the main road, and between those that join them
FLAT = 0.85  # of the city's width to its length along the main road
BRIDGE = 260.0  # m of river and valley a street may cross
APART = 45.0  # m between two roads that do not meet
LEVEL = 3.0  # m the ground may fall under a depot's lot
TOWERS_FROM, TOWERS_APART = 50000, 70.0  # people; m between two towers
CORE, ROWS, DEPOTS = 0.28, 0.6, 0.68  # of the city's radius: high buildings, lower ones up to there; depots from there on


def radius(people: int) -> float:
    return 450.0 + 650.0 * float(np.clip((people - 2e4) / 18e4, 0.0, 1.0)) ** 0.5


def buildings(people: int) -> int:
    """What a city with room on every side comes to, about."""
    return int(13.0 * np.pi * FLAT * radius(people) ** 2 / (LONG * SHORT))


class City(V._Village):
    def __init__(self, L, place, site, nearest, tried):
        super().__init__(L, place, site, nearest, tried)
        self.apart = 500.0
        self.radius = radius(place["people"])
        self.want = buildings(place["people"])
        main = [k for k in self.kept if L.roads[k]["kind"] == 1]
        self.bases = main or None
        self.phase = self._u(0.0, 6.28)
        self.grid: dict = {}  # the lots, by squares of 40 m

    # --- streets

    def _others(self, line, but=()):
        """m from places to the edge of the nearest road that is not one of these."""
        roads = [k for k in self.kept if k not in but]
        out = np.full(len(line), np.inf)
        for k in range(0, len(line), 20):  # distance() looks 400 m around the first
            out[k:k + 20] = self.distance(line[k:k + 20], roads)
        return out

    def _onto(self, line, end, but=()):
        """The line, led onto the road just beyond its end (0 or -1), and what it meets there: (road, point) or None."""
        p, back = line[end], line[2 if end == 0 else -3]
        best = None
        for k in self.kept:
            if k in but:
                continue
            q = self.L.roads[k]["p"]
            d = np.hypot(q[:, 0] - p[0], q[:, 1] - p[1])
            at = int(np.argmin(d))
            if d[at] < 60.0 and (best is None or d[at] < best[0]) and 0 < at < len(q) - 1:
                best = float(d[at]), k, at
        if best is None:
            return line, None
        _, k, at = best
        q = self.L.roads[k]["p"]
        t, w = q[at + 1, :2] - q[at - 1, :2], q[at, :2] - back
        if abs(t[0] * w[1] - t[1] * w[0]) < 0.6 * np.hypot(*t) * np.hypot(*w) or not self.site.good(0.5 * (p + q[at, :2])).all():
            return line, None
        to = q[at, :2].copy()
        return (np.concatenate([[to], line[1:]]) if end == 0 else np.concatenate([line[:-1], [to]])), (k, at)

    def _pave(self, line, start, end):
        """The road along a line, in the parts of it that stay near the ground. Their indices."""
        from .roads import STEP, _resample
        L = self.L
        length = V._along(line)[-1]
        if length < 60.0:
            return []
        p = _resample(line, min(STEP, length / 4.0))
        L.grade = 0.12
        y = L._heights(p, [(p[0], None, start), (p[-1], None, end)], AVENUE)
        g = L.height(p)
        ok = (np.abs(y - g) < 4.0) & (np.abs(np.gradient(y, V._along(p))) < 0.14)
        out = []
        for a, b in _runs(ok):
            if b - a < 4 or (a, b) != (0, len(p)) and (b - a) * STEP < 160.0:
                continue
            L.roads.append({"kind": AVENUE, "p": np.ascontiguousarray(np.column_stack([p[a:b], y[a:b]]))})
            out.append(len(L.roads) - 1)
            self.kept.append(out[-1])
            self.own.append(out[-1])
        return out

    def lanes(self):
        from .roads import _blur, _resample
        L, site, R = self.L, self.site, self.radius
        base, s0 = self.streets[0][:2]
        q = L.roads[base]["p"]
        s = V._along(q)
        # The main road from one side of the city to the other, straight on where it ends inside.
        reach, step = 1.3 * R, 10.0
        t = np.arange(-int(reach / step), int(reach / step) + 1) * step
        m = s0 + t
        line = np.column_stack([np.interp(m, s, q[:, 0]), np.interp(m, s, q[:, 1])])
        ends = []  # where the main road ends, and the way on from there
        for past, k, back in ((m < 0.0, 0, min(6, len(q) - 1)), (m > s[-1], -1, max(-7, -len(q)))):
            if past.any():
                w = (q[k, :2] - q[back, :2]) / max(np.hypot(*(q[k, :2] - q[back, :2])), 1e-9)
                line[past] = q[k, :2] + np.maximum(-m[past], m[past] - s[-1])[:, None] * w
                ends.append((past, k))
        far = int(FLAT * R / LONG)
        lines = {0: [base]}  # the roads of each long street
        ideal = {}
        wide = lambda v: (1.0 + 0.12 * np.sin(5.0 * t / R + 2.0 * v / LONG + self.phase)) * R
        for k in sorted(range(-far, far + 1), key=lambda k: (abs(k), k)):
            v = k * LONG
            c = _blur(line, (60.0 + 0.8 * abs(v)) / step, len(line) - 1) if k else line
            tan = np.gradient(c, axis=0)
            tan /= np.maximum(np.hypot(*tan.T), 1e-9)[:, None]
            c = c + v * np.column_stack([tan[:, 1], -tan[:, 0]])
            ideal[k] = c
            inside = (t / wide(v)) ** 2 + (v / (FLAT * wide(v))) ** 2 < 1.0
            if k == 0:
                for past, e in ends:
                    on = past & inside
                    if not on.any() or self._others(line[on], (base,)).min() < APART:
                        continue
                    part = line[on][::-1] if e == 0 else line[on]
                    stop = np.nonzero(~site.good(part))[0]
                    part = part[:stop[0]] if len(stop) else part
                    if len(part) > 8:
                        lines[0] += self._pave(np.concatenate([[q[e, :2]], part[1:]]), (base, 0 if e == 0 else len(q) - 1), None)
                continue
            lines[k] = []
            ok = inside & site.good(c) & (self._others(c) > 25.0)
            if k % 3 == 0:  # some have bridges
                for a, b in _runs(~ok & inside):
                    if 0 < a and b < len(ok) and (b - a) * step < BRIDGE and (site.at(site.brook, c[a:b]) & (self._others(c[a:b]) > 25.0)).all():
                        ok[a:b] = True
            for a, b in _runs(ok):
                if b - a < 16:
                    continue
                part, start = self._onto(c[a:b], 0)
                part, end = self._onto(part, -1)
                lines[k] += self._pave(part, start, end)
        joins = {k: set() for k in self.kept}
        short: list = []  # the streets across
        for j in range(-int(R / SHORT), int(R / SHORT) + 1):
            at = int(np.argmin(np.abs(t - j * SHORT)))
            for k in range(-far, far):
                if abs(j) + abs(k + 0.5) > 3 and self.rng.random() < 0.1:
                    continue
                meet = []
                for i in (k, k + 1):
                    want, best = ideal[i][at], None
                    for r in lines.get(i, []):
                        p = L.roads[r]["p"]
                        d = np.hypot(p[:, 0] - want[0], p[:, 1] - want[1])
                        n = int(np.argmin(d))
                        if d[n] < 30.0 and (best is None or d[n] < best[0]):
                            best = float(d[n]), r, n
                    meet.append(best)
                if None in meet:
                    continue
                (_, ra, na), (_, rb, nb) = meet
                a, b = L.roads[ra]["p"][na, :2], L.roads[rb]["p"][nb, :2]
                d = float(np.hypot(*(b - a)))
                part = a + (b - a) * np.linspace(0.0, 1.0, max(int(d / 10.0), 4) + 1)[:, None]
                if not 60.0 < d < 220.0 or not site.good(part).all() or self._others(part, (ra, rb, *short)).min() < APART * 0.7:
                    continue
                made = self._pave(part, (ra, na), (rb, nb))
                short += made
                for r in made:
                    joins.setdefault(r, set()).update((ra, rb))
                    joins.setdefault(ra, set()).add(r)
                    joins.setdefault(rb, set()).add(r)
        # Only what hangs together with the roads that were there.
        end = lambda r: [L.roads[r]["p"][e, :2] for e in (0, -1)]
        net = {k for k in self.kept if k not in self.own}
        new = {k for k in self.own if any(np.hypot(*(L.roads[o]["p"][:, :2] - e).T).min() < 1.0 for e in end(k) for o in net)}
        while new:
            net |= new
            new = {r for k in new for r in joins.get(k, ())} - net
        gone = sorted(k for k in self.own if k not in net)
        down = {k: k - sum(g < k for g in gone) for k in self.kept if k in net}
        for k in reversed(gone):
            del L.roads[k]
        self.own, self.kept = [down[k] for k in self.own if k in net], [down[k] for k in self.kept if k in net]
        self.streets = [[base, s0, 0.0, 1e9]] + [[k, 0.0, 0.0, 1e9] for k in self.own]
        # Other roads that come in are streets too.
        self.streets += [[k, 0.0, 0.0, 1e9] for k in self.kept if k != base and k not in self.own
                         and np.hypot(*(L.roads[k]["p"][:, :2] - self.at).T).min() < 0.8 * R]
        trees = {}
        for k in self.kept:
            p = L.roads[k]["p"][:, :2]
            near = np.hypot(*(p - self.at).T) < 2.0 * R
            if near.any():
                trees.setdefault(V.HALF[L.roads[k]["kind"]], []).append(_resample(p[max(np.argmax(near) - 1, 0):len(p) - np.argmax(near[::-1]) + 1], 3.0)
                                                                        if near.sum() > 1 else p[near])
        self.trees = [(half, cKDTree(np.concatenate(a))) for half, a in trees.items()]

    # --- lots

    def _free(self, lot, margin) -> bool:
        c = V._corners(*lot["at"], *lot["in"], lot["w"], lot["d"])
        o = V._outline(c)
        if not self.site.good(o).all() or min(float(tree.query(o)[0].min()) - half for half, tree in self.trees) < margin:
            return False
        a, b = (int(np.floor(k / 40.0)) for k in lot["at"])
        for i in range(a - 2, a + 3):
            for j in range(b - 2, b + 3):
                for other in self.grid.get((i, j), ()):
                    if not V._apart(c, other["corners"]):
                        return False
        lot["corners"] = c
        return True

    def _take(self, lot):
        self.lots.append(lot)
        self.grid.setdefault(tuple(int(np.floor(k / 40.0)) for k in lot["at"]), []).append(lot)

    def _lot(self, k, q, s, m, side, w, d, offset=1.5):
        """The lot w wide and d deep around m along a street."""
        a, b = np.clip([m - 6.0, m + 6.0], 0.0, s[-1])
        pa, pb, mid = (np.array([np.interp(c, s, q[:, 0]), np.interp(c, s, q[:, 1])]) for c in (a, b, m))
        tan = (pb - pa) / max(np.hypot(*(pb - pa)), 1e-9)
        right = np.array([tan[1], -tan[0]]) * side
        half = V.HALF[self.L.roads[k]["kind"]]
        return {"road": k, "along": float(m), "at": mid + right * (half + offset + 0.5 * d), "in": -right, "w": w, "d": d, "half": half, "houses": []}

    def fill(self):
        R, people = self.radius, self.p["people"]
        lines = []
        for k, *_ in self.streets:
            q = self.L.roads[k]["p"]
            s = V._along(q)
            near = np.nonzero(np.hypot(*(q[:, :2] - self.at).T) < 1.25 * R)[0]
            if len(near):
                lines.append((k, q, s, float(s[near[0]]), float(s[near[-1]])))
        spots = sorted((float(np.hypot(np.interp(m, s, q[:, 0]) - self.at[0], np.interp(m, s, q[:, 1]) - self.at[1])), n, m, side)
                       for n, (k, q, s, a, b) in enumerate(lines) for m in np.arange(a + 25.0, b - 24.0, 25.0) for side in (1, -1))

        def special(want, w, d, build, level=None):
            for r, n, m, side in sorted(spots, key=lambda t: (abs(t[0] - want), t[1:])):
                k, q, s = lines[n][:3]
                lot = self._lot(k, q, s, m, side, w, d)
                if self._free(lot, 1.2) and (level is None or np.ptp(self.L.height(V._outline(lot["corners"]))) < level):
                    if build:
                        self._put(lot, *build)
                    self._take(lot)
                    return lot
            return None
        for k in range(3 + int(people / 4e4)):
            special(R * (0.08 + 0.8 * k / (3 + people / 4e4)), 36.0, 44.0, (V.HALL, 18.0, 26.0, 8.0, 2 + (k == 0)))
        # Depots on the roads out, those towards the airfield first; then in the outer streets, near those.
        air = [np.array([f["x"], f["z"]]) for f in self.L.fields if list(f["town"]) == list(self.p["square"])]
        old = {k for k in self.kept if k not in self.own}
        out = [(np.array([np.interp(m, lines[n][2], lines[n][1][:, 0]), np.interp(m, lines[n][2], lines[n][1][:, 1])]), lines[n][0] in old, r, n, m, side)
               for r, n, m, side in spots if r > DEPOTS * R]
        first = air[0] if air else next((p for p, road, *_ in out if road), out[-1][0] if out else self.at)
        first = (first - self.at) / max(np.hypot(*(first - self.at)), 1.0)
        ways = sorted((not road, -float((p - self.at) @ first) / R if air or not road else 0.0, r, n, m, side) for p, road, r, n, m, side in out)

        def outside(w, d):
            for *_, n, m, side in ways:
                k, q, s = lines[n][:3]
                lot = self._lot(k, q, s, m, side, w, d)
                if self._free(lot, 1.2) and np.ptp(self.L.height(V._outline(lot["corners"]))) < LEVEL:
                    self._take(lot)
                    return lot
            return None
        yards.city(self, lambda share, w, d, level: special(share * R, w, d, None, level), outside)
        left = 5 + int(people / 1.5e4)
        for wide, deep in ((52.0, 58.0), (38.0, 42.0)):
            for *_, n, m, side in ways:
                if not left:
                    break
                k, q, s = lines[n][:3]
                lot = self._lot(k, q, s, m, side, wide, deep)
                if self._free(lot, 1.2) and np.ptp(self.L.height(lot["corners"])) < LEVEL:
                    self._put(lot, V.DEPOT, self._u(0.66, 0.88) * wide, self._u(0.35, 0.52) * deep, 0.27 * deep, 1)
                    yards.cover(self, lot, yards.PAVED)
                    for a in (-0.42, 0.42):
                        if self.more.random() < 0.6:
                            yards.put(self, lot, yards.CRATES, 5.0, 3.4, a * wide, 2.0)
                    self._take(lot)
                    left -= 1
        high = 6.0 + 8.0 * min(people / 2e5, 1.0) ** 0.5
        n = 0
        for k, q, s, a, b in lines:
            for side in (1, -1):
                m = a
                while m < b:
                    r = float(np.hypot(np.interp(m, s, q[:, 0]) - self.at[0], np.interp(m, s, q[:, 1]) - self.at[1])) / R + self._u(-0.05, 0.05)
                    if r < CORE:
                        w, deep = self._u(24.0, 38.0), self._u(17.0, 24.0)
                        lot = (w, 3.0 + deep + 9.0)
                        house = (V.BLOCK, w - 3.0, deep, 3.0, int(round(4.0 + (high - 4.0) * (1.0 - max(r, 0.0) / CORE) ** 0.7 * self._u(0.4, 1.0))))
                    elif r < ROWS:
                        w, deep = self._u(16.0, 27.0), self._u(11.0, 14.0)
                        lot = (w, 3.0 + deep + 9.0)
                        house = (V.BLOCK, w - 1.5, deep, 3.0, 2 + int(self._u(0.0, 3.99) * (1.0 - 0.6 * (r - CORE) / (ROWS - CORE))))
                    else:
                        w, deep = self._u(13.0, 19.0), self._u(8.0, 11.0)
                        lot = (w, 5.0 + deep + 9.0)
                        house = (V.HOUSE, min(self._u(8.5, 12.5), w - 3.0), deep, 5.0, 1 + int(self.rng.random() < 0.5))
                    t = self._lot(k, q, s, m + 0.5 * w, side, *lot)
                    if m + 0.5 * w < b and self._free(t, 1.2):
                        self._put(t, *house)
                        self._take(t)
                        n += 1
                        m += w
                    else:
                        m += 6.0
        self._towers(people)
        self.count = n

    def _towers(self, people):
        """Some of the widest buildings in the middle of a larger city become towers (HouseMesh.Tiers draws those in steps): few, never two side by side."""
        if people < TOWERS_FROM:
            return
        size = min(people / 2.5e5, 1.0) ** 0.5
        want, most = min(int(round(people / 1.6e4)), 14), 14.0 + 12.0 * size
        spots = [(h["w"] * h["d"] * self.more.uniform(0.6, 1.0), h) for t in self.lots for h in t.get("houses", ())
                 if h["kind"] == V.BLOCK and h["w"] >= 25.0 and h["d"] >= 18.0 and np.hypot(*(np.asarray(h["at"]) - self.at)) < 0.8 * CORE * self.radius]
        done = []
        for _, h in sorted(spots, key=lambda k: -k[0]):
            if len(done) >= want:
                break
            at = np.asarray(h["at"], dtype=float)
            if any(np.hypot(*(at - o)) < TOWERS_APART for o in done):
                continue
            out = np.hypot(*(at - self.at)) / (CORE * self.radius)
            floors = int(round(15.0 + (most - 15.0) * (1.0 - 0.6 * out) * self.more.uniform(0.45, 1.0)))
            if 3.2 * floors + 10.0 < self._sky(at):
                h["floors"] = floors
                done.append(at)

    def _sky(self, at) -> float:
        """m a building there may rise and leave the ways in and out of the airfields open (the plugin's Clearance.cs, for the largest kind)."""
        ground, room = float(self.L.height(at[None])[0]), 1e9
        for f in self.L.fields:
            h = np.radians(f["heading"])
            along = np.array([np.sin(h), np.cos(h)])
            d = at - np.array([f["x"], f["z"]])
            u, v = float(d @ along), abs(float(d[0] * along[1] - d[1] * along[0]))
            half = 0.5 * f["length"]
            out = max(abs(u) - half - 60.0, 0.0)
            if out > 5000.0:
                continue
            room = min(room, f["height"] + f["grade"] * float(np.clip(u, -half, half)) + out / 34.0 + max(v - 76.0 - 0.15 * out, 0.0) / 7.0 - ground)
        return room

    def prune(self):
        """Streets end behind their last house or junction."""
        roads = self.L.roads
        for k in self.own:
            q = roads[k]["p"]
            s = V._along(q)
            used = [(t["along"] - 0.5 * t["w"] - 6.0, t["along"] + 0.5 * t["w"] + 6.0) for t in self.lots if t["road"] == k]
            for o in self.kept:
                if o != k:
                    for e in (roads[o]["p"][0], roads[o]["p"][-1]):
                        d = np.hypot(q[:, 0] - e[0], q[:, 1] - e[1])
                        if d.min() < 1.0:
                            used.append((s[int(np.argmin(d))],) * 2)
                    for end in (0, -1):
                        if np.hypot(roads[o]["p"][:, 0] - q[end, 0], roads[o]["p"][:, 1] - q[end, 1]).min() < 1.0:
                            used.append((s[end],) * 2)
            a = max(int(np.searchsorted(s, min(u[0] for u in used), "right")) - 1, 0)
            b = min(int(np.searchsorted(s, max(u[1] for u in used))), len(q) - 1)
            if b - a >= 3 and (a, b) != (0, len(q) - 1):
                roads[k]["p"] = np.ascontiguousarray(q[a:b + 1])


def _runs(ok):
    """The stretches of True: (first, one past the last)."""
    e = np.flatnonzero(np.diff(np.r_[0, np.asarray(ok, dtype=np.int8), 0]))
    return list(zip(e[::2].tolist(), e[1::2].tolist()))
