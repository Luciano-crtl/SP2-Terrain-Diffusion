"""Railways (stage C6e): they carry what the country makes to its harbours. A region's net grows from its harbour to the mines, plants and refineries and to the towns
with the most grain, timber or ore; a region without a harbour sends a line on to a neighbour (borders()). No passengers yet: the
cities are small.

A train climbs little and turns wide, so a line is looked for on smoothed ground with its own grades (roads.KINDS, "rail"; never over STEEPEST) and goes
through cuts, over viaducts and through tunnels sooner than a road does. It crosses a highway on a bridge; a smaller road at the same height, and that road is
bent to the rails' height there. Nothing crosses a street of a town. Single track; two at the yards.
"""
from __future__ import annotations

import heapq

import numpy as np
from scipy import ndimage
from scipy.interpolate import CubicSpline
from scipy.spatial import cKDTree

from .. import drainage as D
from ..fastnoise import njit
from ..noise import smoothstep, u01
from . import links, names

HARBOURS = 3  # of a region, at most
HARBOUR, LAND = 0.04, 0.12  # share of a region that is sea, for a harbour; that is land, for a railway

STEEPEST = 0.035  # a line that needs more is not built: 2 degrees (trains give up at about 3)
TIGHTEST = 170.0  # m, radius
LEAD_GATE, KEEP_GATE = 700.0, 350.0  # m of straight track inside a border; as long at the border's height
LEAD_END = 300.0  # m straight on from a yard
TURNOUT = 300.0  # m, radius with which a line leaves another
OVER = 7.4  # m the rails are over a highway
BELOW = 8.0  # m they are under a viaduct
SPAN = 45.0  # m the ground under such a bridge is level to each side of the road: the samples are 30 m apart
SAME = 2.2  # m between a road and the rails that the road is bent for
CLEAR = 55.0  # m from the nearest house
TRIES = ((4000.0, 1.0), (10000.0, 0.8))  # m to each side of the 240 m way; the smoothing of the curves
HIGHEST = 90.0  # m of a viaduct
CUTTING, TUNNEL = 22.0, 4.5  # m of a cut from which it is a tunnel (as roads.CUTTING); what a metre of that costs
BAND = 80.0  # m to each side of the heights a coarser look found that the finer one tries
PATIENCE = 45_000_000  # places a line could be at that a region's searches may look at in all: no new line after that (about a minute)
SECOND = 5.0  # m between two tracks


def borders(seed: int, u: int, v: int, mean, i0: int, j0: int, first: int, density: float) -> set:
    """The borders (axis, u, v, as drainage names them) of region (u, v) that a railway crosses. Each region without a harbour sends what it makes to one neighbour:
    one with a harbour, or the lowest. mean: the coarse elevation from square (i0, j0) on, two regions around at least: both sides of a border find the same."""
    P = links.PER_REGION
    known = {}

    def look(a, b):  # (share of land, whether it has a harbour, its mean height)
        if (a, b) not in known:
            i, j = first + a * P - i0, first + b * P - j0
            z = mean[i:i + P, j:j + P]
            sea = float((z < 0.0).mean())
            known[a, b] = 1.0 - sea, sea >= HARBOUR and sea <= 1.0 - LAND, float(np.maximum(z, 0.0).mean())
        return known[a, b]

    def way(a, b):  # where region (a, b) sends it, or None
        land, harbour, high = look(a, b)
        if harbour or land < LAND or float(u01(seed, 955, a, b)) >= density:
            return None
        around = [(not look(*n)[1], look(*n)[0] if look(*n)[1] else look(*n)[2], n) for n in ((a - 1, b), (a, b - 1), (a, b + 1), (a + 1, b)) if look(*n)[0] >= LAND]
        dry, z, n = min(around, default=(True, np.inf, None))
        return n if not dry or z < high else None

    out = set()
    if density > 0.0:
        for n in ((u - 1, v), (u, v - 1), (u, v + 1), (u + 1, v)):
            if way(u, v) == n or way(*n) == (u, v):
                out.add(("h", max(u, n[0]), v) if n[0] != u else ("v", u, max(v, n[1])))
    return out


# --- on the survey -------------------------------------------------------------------------------------------------------

@njit(cache=True, nogil=True)
def _cross(p, q):
    """Where line p crosses line q (x, z, ...): (point of p, part of the way to the next, the same of q)."""
    out = []
    n, m, B = len(p) - 1, len(q) - 1, 24
    for b in range(0, m, B):
        e = min(b + B, m)
        x0, x1, z0, z1 = np.inf, -np.inf, np.inf, -np.inf
        for k in range(b, e + 1):
            x0, x1, z0, z1 = min(x0, q[k, 0]), max(x1, q[k, 0]), min(z0, q[k, 1]), max(z1, q[k, 1])
        for i in range(n):
            ax, az, bx, bz = p[i, 0], p[i, 1], p[i + 1, 0], p[i + 1, 1]
            if max(ax, bx) < x0 or min(ax, bx) > x1 or max(az, bz) < z0 or min(az, bz) > z1:
                continue
            for k in range(b, e):
                ux, uz, vx, vz = bx - ax, bz - az, q[k + 1, 0] - q[k, 0], q[k + 1, 1] - q[k, 1]
                w = ux * vz - uz * vx
                if w == 0.0:
                    continue
                dx, dz = q[k, 0] - ax, q[k, 1] - az
                t, s = (dx * vz - dz * vx) / w, (dx * uz - dz * ux) / w
                if 0.0 <= t < 1.0 and 0.0 <= s < 1.0:
                    out.append((i, t, k, s))
    return out


MOVES = np.array([(-1, 0, 1), (0, -1, 1), (0, 1, 1), (1, 0, 1), (-1, -1, 1), (-1, 1, 1), (1, -1, 1), (1, 1, 1), (-2, -1, 2), (-2, 1, 2), (-1, -2, 2), (-1, 2, 2), (1, -2, 2),
                  (1, 2, 2), (2, -1, 2), (2, 1, 2)], dtype=np.int64)  # rows, columns, levels it may climb


@njit(cache=True, nogil=True)
def _price(d):
    """What a metre costs with the rails d m over the ground: level ground is 1."""
    if d >= 0.0:
        return 1.0 + 0.03 * d + 0.0022 * d * d
    if d > -CUTTING:
        return 1.0 - 0.03 * d + 0.005 * d * d
    return TUNNEL


@njit(cache=True, nogil=True)
def _left(ci, cj, name, g, low, mult, bury, base, rows, hz, m, s0, s1):
    """The least a line can still cost from each cell to the end s1, whatever its height: what the search looks ahead with. inf: cells farther than the start s0 needs."""
    total = len(ci)
    least = np.empty(total)
    for s in range(total):
        best = np.inf
        for k in range(rows):
            y = (base[s] + k) * hz
            d = y - g[s]
            if (y < low[s] and not (s == s1 or s == s0)) or (bury[s] and d > -CUTTING - 4.0):
                continue
            best = min(best, _price(d) if d <= -CUTTING else _price(d) * mult[s])
        least[s] = best
    dist = np.full(total, np.inf)
    done = np.zeros(total, dtype=np.bool_)
    heap = [(0.0, np.int64(s1))]
    dist[s1] = 0.0
    h, w = name.shape
    while heap:
        far0, u = heapq.heappop(heap)
        if done[u]:
            continue
        done[u] = True
        for q in range(16):
            y, x = ci[u] + MOVES[q, 0], cj[u] + MOVES[q, 1]
            if y < 0 or x < 0 or y >= h or x >= w or name[y, x] < 0:
                continue
            v = name[y, x]
            nd = far0 + np.sqrt(float(MOVES[q, 0] ** 2 + MOVES[q, 1] ** 2)) * m * 0.5 * (least[u] + least[v])
            if nd < dist[v]:
                dist[v] = nd
                heapq.heappush(heap, (nd, np.int64(v)))
    return dist


@njit(cache=True, nogil=True)
def _climb(ci, cj, name, g, low, mult, bury, road, high, base, rows, hz, m, s0, k0, s1, k1):
    """The cheapest way over open cells (rows ci, columns cj; name: their numbers, -1 closed) for a line with a height of its own: level base + k, hz m each, no steeper
    than 1 : m / hz. low: its least height; bury: only in a tunnel; road: 0, 1: one it crosses at its height or over it, 2: only over it, at least at `high`; under a viaduct it may go too. States (cell * rows + k) from the start to the end, or None."""
    total = len(ci) * rows
    dist = np.full(total, np.inf, dtype=np.float32)
    par = np.full(total, -1, dtype=np.int32)
    done = np.zeros(total, dtype=np.bool_)
    cap = 4096
    K, I = np.empty(cap), np.empty(cap, dtype=np.int64)
    left = _left(ci, cj, name, g, low, mult, bury, base, rows, hz, m, s0, s1)
    if not np.isfinite(left[s0]):
        return None
    start = s0 * rows + k0
    dist[start] = 0.0
    K[0], I[0], n = 0.0, start, 1
    h, w = name.shape
    end = -1
    while n > 0:
        u = I[0]
        n -= 1
        if n > 0:
            k, idx, p = K[n], I[n], 0
            while True:
                c = 2 * p + 1
                if c >= n:
                    break
                if c + 1 < n and K[c + 1] < K[c]:
                    c += 1
                if K[c] >= k:
                    break
                K[p], I[p] = K[c], I[c]
                p = c
            K[p], I[p] = k, idx
        if done[u]:
            continue
        done[u] = True
        s, k = u // rows, u % rows
        if s == s1 and abs(k - k1) <= 1:
            end = u
            break
        i, j, a = ci[s], cj[s], base[s] + k
        d = a * hz - g[s]
        here = _price(d) if d <= -CUTTING else _price(d) * mult[s]
        for q in range(16):
            y, x = i + MOVES[q, 0], j + MOVES[q, 1]
            if y < 0 or x < 0 or y >= h or x >= w or name[y, x] < 0:
                continue
            v = name[y, x]
            far = np.sqrt(float(MOVES[q, 0] ** 2 + MOVES[q, 1] ** 2)) * m
            for up in range(-MOVES[q, 2], MOVES[q, 2] + 1):
                b = a + up
                t = b - base[v]
                if t < 0 or t >= rows:
                    continue
                f = v * rows + t
                if done[f]:
                    continue
                e = b * hz - g[v]
                if b * hz < low[v] and not (v == s1 or s == s0) or bury[v] and e > -CUTTING - 4.0:
                    continue
                if road[v] > 0 and e > -CUTTING and b * hz < high[v] and (road[v] == 2 or abs(b * hz - high[v] + OVER) > hz) and (e < -1.0 or b * hz > high[v] - OVER - BELOW - hz):
                    continue
                there = _price(e) if e <= -CUTTING else _price(e) * mult[v]
                nd = dist[u] + far * 0.5 * (here + there) + 3.0 * hz * abs(up)
                if nd < dist[f]:
                    dist[f] = nd
                    par[f] = u
                    if n >= cap:
                        K = np.concatenate((K, np.empty(cap)))
                        I = np.concatenate((I, np.empty(cap, dtype=np.int64)))
                        cap *= 2
                    key = nd + left[v]
                    c = n
                    while c > 0:
                        p = (c - 1) >> 1
                        if K[p] <= key:
                            break
                        K[c], I[c] = K[p], I[p]
                        c = p
                    K[c], I[c] = key, f
                    n += 1
    if end < 0:
        return None
    way = [end]
    while par[way[-1]] >= 0:
        way.append(par[way[-1]])
    return np.array(way[::-1], dtype=np.int64)


@njit(cache=True, nogil=True)
def _stamp(out, at, reach, m):
    """The distance to the nearest of the samples `at` (flat), as far as `reach` samples."""
    h, w = out.shape
    for f in at:
        i, j = f // w, f % w
        for a in range(max(i - reach, 0), min(i + reach + 1, h)):
            for b in range(max(j - reach, 0), min(j + reach + 1, w)):
                d = np.sqrt(float((a - i) ** 2 + (b - j) ** 2)) * m
                if d < out[a, b]:
                    out[a, b] = d


def _along(p):
    return np.r_[0.0, np.cumsum(np.hypot(*np.diff(p[:, :2], axis=0).T))]


def _tangent(p, k, reach=2):
    a, b = max(k - reach, 0), min(k + reach, len(p) - 1)
    t = p[b, :2] - p[a, :2]
    return t / max(np.hypot(*t), 1e-9)


def _tightest(p) -> float:
    """The least radius of a line, measured over three of its steps."""
    k = 3
    if len(p) < 2 * k + 1:
        return 1e9
    a, b, c = p[:-2 * k], p[k:-k], p[2 * k:]
    u, v = b - a, c - b
    turn = np.abs(np.arctan2(u[:, 0] * v[:, 1] - u[:, 1] * v[:, 0], (u * v).sum(1)))
    return float((0.5 * (np.hypot(*u.T) + np.hypot(*v.T)) / np.maximum(turn, 1e-9)).min())


def _points(built, skip=()):
    """Places on the buildings: three by three on each, more on the wide ones."""
    out = []
    for v in built:
        h = v["houses"]
        if not len(h) or v["function"] in skip:
            continue
        h = h[np.isin(h[:, 8], (22, 23, 24), invert=True)]  # the fence around everything, a pit, a dam: their ground is closed anyway
        s, c = np.sin(h[:, 2]), np.cos(h[:, 2])
        for a in (-0.5, 0.0, 0.5):
            for b in (-0.5, 0.0, 0.5):
                w, d = a * h[:, 3], b * h[:, 4]
                out.append(np.column_stack([v["x"] + h[:, 0] + w * c + d * s, v["z"] + h[:, 1] - w * s + d * c]))
    return np.concatenate(out) if out else np.empty((0, 2))


def _cost(high):
    """_price() of many."""
    return np.where(high > -CUTTING, 1.0 + np.where(high > 0.0, 0.03 * high + 0.0022 * high ** 2, -0.03 * high + 0.005 * high ** 2), TUNNEL)


class _Tracks:
    def __init__(self, L, built, old=None):
        from . import roads as R
        self.R, self.L = R, L
        self.kind = R.CODE["rail"]
        self.big, self.m, self.n = L.big, L.m, L.n
        if old is None:
            self.home = built
            self.pieces: list = []  # indices in L.roads of what a line may join: the open lines, not the tracks of yards
            self.yards: list = []
            self.works: list = []
            self.crossed: list = []  # the level crossings (crossings())
            self.info = {"km": 0.0, "yards": 0, "level": 0, "over": 0, "lost": 0}
            a = L.around
            soft = ndimage.gaussian_filter(L.g, 1.3)
            self.soft = np.ascontiguousarray(np.maximum(soft[a:a + self.n, a:a + self.n], R.LOWEST))
            self.ground = L.g[a:a + self.n, a:a + self.n]
            self.rough = np.abs(self.ground - self.soft)
            wet = np.isfinite(L.floor)
            r = self.n // len(wet)
            self.brook = ndimage.distance_transform_edt(~np.repeat(np.repeat(wet, r, 0), r, 1)) * self.m if wet.any() else np.full((self.n, self.n), 1e4)  # m to rivers and lakes
        houses = _points(built, ("power",))
        self.tree = cKDTree(houses) if len(houses) else None
        self.lived = self.far_from(houses, 1000.0)
        mult = np.where(L.mult > 0.0, L.mult * (1.0 + self.rough / 8.0), 0.0)
        mult *= 1.0 + 2.0 * (1.0 - smoothstep(60.0, 300.0, self.lived))
        mult[self.lived < CLEAR] = 0.0
        towers = [v["houses"][v["houses"][:, 8] == 20, :2] + (v["x"], v["z"]) for v in built if v["function"] == "power"]
        if towers:
            mult[self.far_from(np.concatenate(towers)) < 45.0] = 0.0
        group = lambda kinds, *reach: self.far_from(np.concatenate([r["p"][:, :2] for r in L.roads if r["kind"] in kinds] or [np.empty((0, 2))]), *reach)
        C = R.CODE
        self.road = group([k for k in C.values() if k not in (C["rail"], C["pad"])], 1600.0)
        for kinds, shut, near, dear in (((C["street"], C["avenue"]), 45.0, 45.0, 1.0), ((C["ramp"], C["ring"]), 110.0, 110.0, 1.0), ((C["motorway"],), 0.0, 90.0, 6.0),
                                        ((C["local"], C["main"], C["second"]), 0.0, 75.0, 5.0)):
            d = group(kinds)
            mult[d < shut] = 0.0
            mult *= np.where(d < near, dear, 1.0 + 0.4 * (dear - 1.0) * (1.0 - smoothstep(near, 2.2 * near, d)))
        mult[self.far_from(np.concatenate([r["p"][:, :2] for r in L.tubes] or [np.empty((0, 2))])) < 90.0] = 0.0
        for r in L.pads:
            mult[self.far_from(r["p"][:, :2]) < r["half"] + 90.0] = 0.0
        # The roads it may cross: 1 at their height or on a bridge, 2 on a bridge only; and how high they are.
        self.cross, self.high = np.zeros((self.n, self.n), dtype=np.int64), np.zeros((self.n, self.n))
        pts = []
        for r in L.roads:
            kind = 2 if r["kind"] == C["motorway"] or r.get("big") else 1 if r["kind"] in (C["local"], C["main"], C["second"]) else 0
            if kind:
                p = r["p"]
                q = np.concatenate([p, 0.5 * (p[1:] + p[:-1])])
                i, j = (np.rint(t).astype(int) for t in L.sample(q[:, 0], q[:, 1]))
                ok = (i >= 0) & (j >= 0) & (i < self.n) & (j < self.n)
                pts.append(np.column_stack([i[ok], j[ok], q[ok, 2], np.full(ok.sum(), kind)]))
        if pts:
            pts = np.concatenate(pts)
            i, j = pts[:, 0].astype(int), pts[:, 1].astype(int)
            for a_, b_ in ((-1, 0), (1, 0), (0, -1), (0, 1), (0, 0)):  # and beside them: the search may jump over a thin line
                e, f = np.clip(i + a_, 0, self.n - 1), np.clip(j + b_, 0, self.n - 1)
                self.high[e, f] = pts[:, 2]
                np.maximum.at(self.cross, (e, f), pts[:, 3].astype(np.int64))
            self.cross[(self.cross == 1) & (np.abs(self.high - self.ground) > 4.0)] = 2
            mult[(self.cross == 1) & (self.lived < 130.0)] = 0.0
        self.open = np.ascontiguousarray(mult)
        self.took()
        self.tubes = np.concatenate([t["p"][:, :2] for t in L.tubes]) if L.tubes else np.empty((0, 2))

    def far_from(self, p, reach=350.0):
        """m from every sample to the nearest of some places (1e4: farther than `reach`)."""
        out = np.full((self.n, self.n), 1e4)
        i, j = (np.rint(t).astype(np.int64) for t in self.L.sample(p[:, 0], p[:, 1]))
        ok = (i >= 0) & (j >= 0) & (i < self.n) & (j < self.n)
        _stamp(out, np.unique(i[ok] * self.n + j[ok]), int(np.ceil(reach / self.m)), self.m)
        return out

    def at(self, a, p):
        """A field of the survey at places (outside: the nearest sample)."""
        i, j = self.L.sample(p[..., 0], p[..., 1])
        return a[np.clip(np.rint(i).astype(int), 0, self.n - 1), np.clip(np.rint(j).astype(int), 0, self.n - 1)]

    def inside(self, p, rim=0.0):
        i, j = self.L.sample(p[..., 0], p[..., 1])
        return (np.minimum(np.minimum(i, j), self.n - 1 - np.maximum(i, j)) * self.m) > rim

    # --- the search

    def look(self, a, b, line, near, shut, step, up, down, guide=None):
        """The way of a line over cells of `step` samples: (places, heights, what it costs), or None. a, b: its ends (place, height, the way it leaves there); line: places
        it stays within `near` m of; up, down: m over and under the ground it may be. guide: what an earlier look found: no farther than BAND m over or under that."""
        L, m = self.L, self.m * step
        n = self.n // step
        near *= self.big
        q = self.R._resample(np.concatenate([a[0][None], line, b[0][None]]), 0.7 * m)
        q = np.column_stack(L.sample(*q.T)) / step - (0.5 - 0.5 / step)
        pad = int(near / m) + 3
        lo = np.maximum(np.floor(q.min(0)).astype(int) - pad, 0)
        hi = np.minimum(np.ceil(q.max(0)).astype(int) + pad + 1, n)
        away = np.ones(hi - lo, dtype=bool)
        k = np.clip(np.rint(q).astype(int) - lo, 0, hi - lo - 1)
        away[k[:, 0], k[:, 1]] = False
        on = ndimage.distance_transform_edt(away) * m <= near
        g, mult, low, bury, road, high = (t[lo[0]:hi[0], lo[1]:hi[1]] for t in self.coarse(step))
        i, j = np.meshgrid(np.arange(lo[0], hi[0]), np.arange(lo[1], hi[1]), indexing="ij")
        x, z = L.place((i + 0.5) * step - 0.5, (j + 0.5) * step - 0.5)
        mult = np.where(on, mult, 0.0)
        for s in shut:
            mult[np.hypot(x - s[0], z - s[1]) < max(150.0, 0.8 * m)] = 0.0
        flat = []
        for e, _, out in (a, b):
            u, v = x - e[0], z - e[1]
            far = np.hypot(u, v)
            ahead = u * out[0] + v * out[1]
            wide = np.cos(np.clip(far / (2.0 * TURNOUT * self.big), 0.5, 1.3))  # no farther to the side than its curves allow
            aside = (ahead < wide * far) & (far > 0.6 * m)
            mult = np.where(aside & (far < 750.0 * self.big), mult * np.where(far < 450.0 * self.big, 0.0, 25.0), mult)
            mult = np.where((far < max(200.0, 1.2 * m)) & (ahead >= wide * far) & (mult <= 0.0), 3.0, mult)
            r, c = np.unravel_index(int(np.argmin(far)), far.shape)
            mult[r, c] = 1.0
            flat.append((r, c))
        hz = 0.02 * m
        name = np.full(mult.shape, -1, dtype=np.int32)
        r, c = np.nonzero(mult > 0.0)
        name[r, c] = np.arange(len(r))
        base = np.floor(g[r, c] / hz).astype(np.int64) - int(down / hz)
        rows = int(down / hz) + int(up / hz) + 2
        if guide is not None:
            k = np.arange(len(guide[1]))
            px, pz, y = (np.interp(np.arange(0.0, k[-1] + 0.01, 0.25), k, v) for v in (*guide[0].T, guide[1]))
            base = np.floor(y[cKDTree(np.column_stack([px, pz])).query(np.column_stack([x[r, c], z[r, c]]))[1]] / hz).astype(np.int64) - int(BAND / hz)
            rows = 2 * int(BAND / hz) + 2
        s0, s1 = (int(name[f]) for f in flat)
        k0, k1 = (int(np.clip(round(e[1] / hz) - base[s], 0, rows - 1)) for e, s in ((a, s0), (b, s1)))
        cap = np.ascontiguousarray
        L.tried = getattr(L, "tried", 0) + len(r) * rows
        way = _climb(cap(r.astype(np.int64)), cap(c.astype(np.int64)), name, cap(g[r, c]), cap(low[r, c]), cap(mult[r, c]), cap(bury[r, c]), cap(road[r, c]), cap(high[r, c]), base, rows, hz, m, s0, k0, s1, k1)
        if way is None:
            return None
        s, k = way // rows, way % rows
        p, y = np.column_stack([x[r[s], c[s]], z[r[s], c[s]]]), (base[s] + k) * hz
        return p, y, float((_cost(y - g[r[s], c[s]])[1:] * np.hypot(*np.diff(p, axis=0).T)).sum())

    def coarse(self, step):
        """The ground, the cost of a metre (0: closed), the least height of the rails (rivers) where they may only be in a tunnel and which
        roads are there, for cells of `step` samples."""
        if step not in self.held:
            n = self.n // step
            block = lambda t: t[:n * step, :n * step].reshape(n, step, n, step)
            open_ = block(self.mult > 0.0).mean((1, 3))
            mean = block(self.mult).mean((1, 3)) / np.maximum(open_, 1e-9)
            hard = block(self.L.mult <= 0.0).mean((1, 3))
            fine = open_ >= (0.4 if step > 2 else 0.75)
            under = ~fine & (hard < 0.2)
            k = self.n // len(self.L.floor)
            floor = np.repeat(np.repeat(self.L.floor, k, 0), k, 1)
            road = block(self.cross).max((1, 3))
            high = block(np.where(self.cross > 0, self.high, 0.0)).sum((1, 3)) / np.maximum(block(self.cross > 0).sum((1, 3)), 1) + OVER
            self.held[step] = (block(self.soft).mean((1, 3)), np.where(fine, np.maximum(mean, 1.0), np.where(under, 1.0, 0.0)), block(floor).max((1, 3)) + 1.0, under,
                               road, high)
        return self.held[step]

    # --- what a line starts from: {"lead": its first places from there on, "out": the way it leaves the last, "end": as roads._heights wants it}

    def gate(self, s):
        inwards = s["in"] if s["u"] == (self.L.u, self.L.v) else -s["in"]
        line = {"height": s["height"], "slope": s["slope"], "in": s["in"], "keep": KEEP_GATE * self.big}
        rise = s["height"] + (s["slope"] if inwards is s["in"] else -s["slope"]) * KEEP_GATE * self.big
        lead = s["at"] + inwards * np.array([0.0, KEEP_GATE, LEAD_GATE])[:, None] * self.big
        return {"lead": lead, "rise": [s["height"], rise, rise], "out": inwards, "height": rise, "end": (s["at"], (line, line["in"] if inwards is s["in"] else inwards), None)}

    def stop(self, stop, side):
        out = stop["along"] * side
        a = stop["at"] + out * stop["half"]
        return {"lead": np.array([a, a + out * LEAD_END * self.big]), "rise": [stop["height"]] * 2, "out": out, "height": stop["height"], "end": (a, ({"height": stop["height"], "slope": 0.0, "in": out, "keep": 50.0}, out), None)}

    def join(self, near, aim, other=None):
        """Leaves a line that is there: about at `near`, towards `aim`; other: what join() gave before, not there again."""
        best = None
        radius = TURNOUT * self.big
        for k in self.pieces:
            p = self.L.roads[k]["p"]
            s = _along(p)
            d = np.hypot(p[:, 0] - near[0], p[:, 1] - near[1])
            room = 420.0 * self.big
            ok = (d < 9000.0 * self.big) & (s > room) & (s < s[-1] - room) & self.inside(p, 900.0 * self.big)
            y = self.L.height(p)
            ok &= np.abs(p[:, 2] - y) < 7.0
            if other is not None:
                ok &= np.hypot(p[:, 0] - other["lead"][0][0], p[:, 1] - other["lead"][0][1]) > 1500.0 * self.big
            for i in np.nonzero(ok)[0][::4]:
                if abs(p[min(i + 5, len(p) - 1), 2] - p[max(i - 5, 0), 2]) > 0.022 * 10 * self.R.STEP:
                    continue
                t = _tangent(p, i)
                to = aim - p[i, :2]
                far = float(np.hypot(*to))
                to = to / max(far, 1e-9)
                for sign in (1.0, -1.0):
                    u = t * sign
                    left = np.array([-u[1], u[0]])
                    turn = float(np.arctan2(to @ left, to @ u))
                    if abs(turn) > 2.3:
                        continue
                    phi = np.clip(turn, -1.1, 1.1)
                    phi = phi if abs(phi) > 0.45 else 0.45 * (1.0 if phi >= 0.0 else -1.0)
                    f = np.linspace(0.0, abs(phi), max(int(abs(phi) * radius / 20.0), 4) + 1)
                    arc = p[i, :2] + radius * (np.sin(f)[:, None] * u + (1.0 - np.cos(f))[:, None] * left * np.sign(phi))
                    late = arc[len(arc) // 2:]
                    if (self.at(self.open, arc[1:]) <= 0.0).any() or (self.at(self.road, arc[1:]) < 45.0).any() or (self.at(self.line, late[len(late) // 2:]) < 45.0).any():
                        continue
                    lift = float(np.abs(self.at(self.soft, arc) - p[i, 2]).max())
                    if lift > 14.0:
                        continue
                    cost = 0.7 * float(d[i]) + float(np.hypot(*(aim - arc[-1]))) + 500.0 * abs(turn) + 60.0 * lift
                    if best is None or cost < best[0]:
                        e = np.cos(f[-1]) * u + np.sin(f[-1]) * left * np.sign(phi)
                        arc = np.concatenate([arc, [arc[-1] + e * max(LEAD_END * self.big - radius * abs(phi), 40.0)]])
                        best = cost, k, int(i), arc, e
        if best is None:
            return None
        _, k, i, arc, out = best
        high = float(self.L.roads[k]["p"][i, 2])
        return {"lead": arc, "rise": [high] * len(arc), "out": out, "height": high, "end": (arc[0], None, (k, i)), "joins": k}

    # --- a line

    def lay(self, a, b, line, dear=6.5) -> bool:
        """The line from start a to start b (of the kinds above) near some places. dear: what it may cost for each metre between the two, against level ground."""
        L = self.L
        if getattr(L, "tried", 0) > PATIENCE:
            return False
        line = np.asarray(line, dtype=float).reshape(-1, 2)
        for e in (a, b):  # nothing of the way beside where it starts anew
            line = line[np.hypot(*(line - e["lead"][-1]).T) > 1500.0 * self.big]
        ends = [a["end"], b["end"]]
        from_, to = ((e["lead"][-1], e["height"], e["out"]) for e in (a, b))
        straight = float(np.hypot(*(to[0] - from_[0])))
        shut: list = []
        best = None
        most = dear * straight + 3000.0
        for near, smooth in TRIES:
            rough = self.look(from_, to, line, near, shut, 4, 70.0, 320.0)
            if rough is not None and rough[2] > 1.4 * most:
                continue
            for again in range(5):
                if rough is None:
                    break
                fine = self.look(from_, to, rough[0][1:-1], 600.0 if again < 2 else 1200.0, shut, 2, 70.0, 320.0, rough if again < 3 else None)
                if fine is None:
                    break
                for narrow in range(3):
                    way, high, _ = fine
                    way = np.concatenate([a["lead"][:-1], [from_[0]], way[1:-1], [to[0]], b["lead"][-2::-1]])
                    high = np.concatenate([a["rise"][:-1], high, b["rise"][-2::-1]])
                    p = L._curves(way, self.kind, smooth)
                    # Its curves cut the corners the search turned to climb: the heights anew, close to the line as it is now.
                    if p is None or narrow == 2:
                        break
                    dense = self.R._resample(way, 20.0)
                    if max(cKDTree(dense).query(p)[0].max(), cKDTree(p).query(dense)[0].max()) < 130.0 * self.big:
                        break
                    ahead = 400.0 * self.big
                    guide = p[(np.hypot(*(p - from_[0]).T) > ahead) & (np.hypot(*(p - to[0]).T) > ahead)][::5]
                    again_ = self.look(from_, to, guide, 330.0 - 70.0 * narrow, shut, 2, 70.0, 320.0, fine)
                    if again_ is None:
                        break
                    fine = again_
                if p is None:
                    break
                L.wish = self.profile(p, way, high)
                made = self.raise_(p, ends)
                L.wish = None
                if made is None:
                    break
                if made["bad"]:
                    old = np.array(shut).reshape(-1, 2)
                    new = [q for q in made["bad"] if not len(old) or np.hypot(*(old - q).T).min() > 90.0]
                    if not new:  # as before: it is where the line has no choice
                        return False
                    shut += new
                    continue
                if best is None or made["score"] < best["score"]:
                    best = made
                break
            if best is not None and best["score"] < 0.6 * dear * straight + 1500.0:
                break
        if best is None or best["score"] > most:
            return False
        L.mult[:] = best["mult"]
        L.info["tunnels"], L.info["saved"], L.info["tubeKm"] = best["info"]
        first = len(L.roads)
        for part in best["parts"]:
            (L.tubes if part.get("tube") else L.roads).append(part)
        self.pieces += range(first, len(L.roads))
        for e in (a, b):
            if e.get("joins") is not None:
                for r in L.roads[first:]:
                    p = r["p"]
                    d = [float(np.hypot(*(p[k, :2] - e["lead"][0]))) for k in (0, -1)]
                    if min(d) < 1.0:
                        q = _turnout(p if d[0] <= d[1] else p[::-1], L.roads[e["joins"]]["p"], 230.0 * self.big)
                        r["p"] = np.ascontiguousarray(q if d[0] <= d[1] else q[::-1])
        for c in best["cross"]:
            self.meet(c)
        self.info["km"] += sum(_along(q["p"])[-1] for q in best["parts"]) / 1000.0
        self.took()
        return True

    def profile(self, p, way, high):
        """The heights the search gave, at the points of the smoothed line: those of the way's nearest place about as far along."""
        s = np.r_[0.0, np.cumsum(np.hypot(*np.diff(way, axis=0).T))]
        t = np.linspace(0.0, s[-1], int(s[-1] / 20.0) + 2)
        q = np.column_stack([np.interp(t, s, way[:, k]) for k in (0, 1)])
        y = self.R._blur(np.interp(t, s, high), 110.0 / (t[1] - t[0]), int(330.0 / (t[1] - t[0])))
        out = np.empty(len(p))
        dt = t[1] - t[0]
        k, step = 0, len(t) / len(p)
        for i in range(len(p)):  # it may leave out a loop of the way
            a, b = max(k - int(200.0 / dt), 0), min(k + int(6000.0 / dt), len(t))
            k = a + int(np.argmin(np.hypot(q[a:b, 0] - p[i, 0], q[a:b, 1] - p[i, 1]) + 0.03 * dt * np.abs(np.arange(a, b) - k - step)))
            out[i] = y[k]
        g = self.L._carved(p, 0, len(p) - 1)
        low = np.full(len(p), -np.inf)
        if self.L.waters is not None:
            water, _, known = self.L.waters.around(p[:, 0], p[:, 1])
            wet = known & np.isfinite(water) & (g < water)
            low[wet] = water[wet] + 3.0
        return np.column_stack([out, low, g])

    def took(self):
        self.line = self.far_from(np.concatenate([r["p"][:, :2] for r in self.L.roads if r["kind"] == self.kind] or [np.empty((0, 2))]))  # m to the railways
        self.mult = np.ascontiguousarray(np.where(self.line < 50.0, 0.0, self.open))  # one goes under another only
        self.held: dict = {}  # of coarse()

    def fresh(self):
        """The fields again after other roads and lots came."""
        self.__init__(self.L, self.home + [w.place() for w in self.works], self)

    def raise_(self, p, ends) -> dict | None:
        """The line's heights, tunnels and crossings: {"parts", "cross", "bad": places it can't cross a road, "score", ...}, or None: too steep or tight."""
        L = self.L
        before = L.mult.copy(), tuple(L.info.get(k, 0) for k in ("tunnels", "saved", "tubeKm"))
        L.lifts, L.ties = [], []
        try:
            for again in range(5):
                L.mult[:] = before[0]
                L.info["tunnels"], L.info["saved"], L.info["tubeKm"] = before[1]
                parts = L._tunnels(p, L._heights(p, ends, self.kind), ends, self.kind, self.kind)
                cross, bad, more = self.crossings(parts, ends)
                if not more:
                    break
            else:
                bad = bad or [np.array(t[:2]) for t in more]
        finally:
            lifts, L.lifts, L.ties = L.lifts, [], []
            mult = L.mult.copy()
            L.mult[:] = before[0]
            info = tuple(L.info.get(k, 0) for k in ("tunnels", "saved", "tubeKm"))
            L.info["tunnels"], L.info["saved"], L.info["tubeKm"] = before[1]
        q = np.concatenate([part["p"] for part in parts])
        q = q[np.r_[True, np.hypot(*np.diff(q[:, :2], axis=0).T) > 0.5]]
        s = _along(q)
        t = np.arange(0.0, s[-1], 20.0)
        y = np.interp(t, s, q[:, 2])
        slope = np.abs(y[2:] - y[:-2]) / 40.0
        line = np.column_stack([np.interp(t, s, q[:, k]) for k in (0, 1)])
        if not bad and (slope.max(initial=0.0) > STEEPEST or _tightest(line) < TIGHTEST * self.big):
            return None
        high = y - np.maximum(L.height(line), self.R.LOWEST)
        if not bad and high.max(initial=0.0) > HIGHEST:
            return None
        score = 20.0 * float(_cost(high).sum())
        return {"parts": parts, "cross": cross, "bad": bad, "score": score, "mult": mult, "info": info, "lifts": lifts, "steep": float(slope.max(initial=0.0))}

    def crossings(self, parts, ends):
        """(what to do where the parts cross roads, places they can't, whether heights have to be made again)."""
        L, R = self.L, self.R
        cross, bad, more = [], [], []
        joined = {e[2][0] for e in ends if e[2] is not None}
        level = [R.CODE[k] for k in ("local", "main", "second")]
        for part in parts:
            if part.get("tube"):
                continue
            p = part["p"]
            lo, hi = p.min(0)[:2], p.max(0)[:2]
            for n, r in enumerate(L.roads):
                o = r["p"]
                if (o.max(0)[:2] < lo).any() or (o.min(0)[:2] > hi).any():
                    continue
                for k, t, e, u in _cross(p, o):
                    x = p[k] + t * (p[k + 1] - p[k])
                    y = float(o[e, 2] + u * (o[e + 1, 2] - o[e, 2]))
                    if r["kind"] == self.kind:
                        if min(np.hypot(*(x[:2] - q[0])) for q in ends) > (60.0 if n in joined else 4.0):
                            bad.append(x[:2].copy())
                        continue
                    tr, tp = _tangent(o, e, 1), _tangent(p, k, 1)
                    sine = abs(tr[0] * tp[1] - tr[1] * tp[0])
                    half = R.KINDS[r["kind"]].half
                    d = float(x[2]) - y
                    c = {"at": x[:2].copy(), "road": tr, "half": half, "rail": tp, "part": part, "kind": r["kind"], "n": n, "height": y}
                    if d < -BELOW + 0.8 and x[2] > float(L.height(x[None, :2])[0]) - 2.5:  # under a viaduct
                        continue
                    ok = r["kind"] in level and not r.get("big") and sine > 0.55 and abs(y - float(L.height(x[None, :2])[0])) < 4.0
                    ok = ok and (self.tree is None or self.tree.query(x[:2])[0] > 90.0) and self.inside(x[:2], 500.0 * self.big)
                    ok = ok and (not len(self.tubes) or np.hypot(*(self.tubes - x[:2]).T).min() > 300.0)
                    if sine < 0.35 or r["kind"] in (R.CODE["street"], R.CODE["avenue"], R.CODE["ramp"], R.CODE["ring"]):
                        bad.append(x[:2].copy())
                    elif ok and abs(d) <= SAME:
                        cross.append({**c, "over": False})
                    elif d > OVER - 0.4:
                        cross.append({**c, "over": True})
                    elif ok and d < 0.0 or ok and d < 4.0 and not any(np.hypot(*(x[:2] - q[:2])) < 60.0 for q in L.ties):
                        L.ties.append((*x[:2], 90.0, y))
                        L.lifts.append((*x[:2], 30.0, y - 1.0))
                        more.append((*x[:2], y))
                    else:
                        L.lifts.append((*x[:2], (half + SPAN * self.big + 25.0) / max(sine, 0.5), y + OVER))
                        more.append((*x[:2], y))
        return cross, bad, more

    def meet(self, c):
        """A road crossed: under a bridge on level ground of its own, or bent to the rails' height."""
        L = self.L
        o = L.roads[c["n"]]
        if c["over"]:
            s = _along(o["p"])
            k = int(np.argmin(np.hypot(*(o["p"][:, :2] - c["at"]).T)))
            reach = 30.0 + 0.5 * SPAN * self.big
            t = np.linspace(max(s[k] - reach, 0.0), min(s[k] + reach, s[-1]), 7)
            L.pads.append({"kind": self.R.CODE["pad"], "half": c["half"] + SPAN * self.big, "p": np.ascontiguousarray(np.column_stack([np.interp(t, s, o["p"][:, q]) for q in range(3)]))})
            self.info["over"] += 1
            return
        bend(L, c["at"], c["part"]["p"], range(len(L.roads)))
        self.crossed.append(c)
        self.info["level"] += 1


def _turnout(p, main, radius):
    """p, which starts on the line of `main` at an angle, so that it leaves it along its rails: an arc of `radius`, if there is room, from farther back."""
    s = _along(main)
    k = int(np.argmin(np.hypot(*(main[:, :2] - p[0, :2]).T)))
    t = _along(p)
    n = int(np.searchsorted(t, min(200.0 * radius / 230.0, 0.5 * t[-1])))
    a = np.arange(max(s[k] - 300.0, 0.0), min(s[k] + 300.0, s[-1]) + 0.1, 0.5)
    round_ = CubicSpline(s, main[:, :2])
    line = np.column_stack([round_(a), np.interp(a, s, main[:, 2])])
    side = round_(a, 1)
    side = np.column_stack([-side[:, 1], side[:, 0]]) / np.hypot(*side.T)[:, None]
    near = cKDTree(line[:, :2]).query(p[:n + 1, :2])[1]
    off = ((p[:n + 1, :2] - line[near, :2]) * side[near]).sum(1)
    way = a[near]
    best = None
    for i in range(1, n):
        run = way[i + 1] - way[i - 1]
        turn = float(np.arctan2(abs(off[i + 1] - off[i - 1]), abs(run)))
        if abs(run) < 5.0 or abs(off[i]) < 0.4 or turn < 0.02 or (off[i + 1] - off[i - 1]) * off[i] < 0.0 or run * (way[n] - way[0]) < 0.0:
            continue
        r = abs(off[i]) / (1.0 - np.cos(turn))
        start = way[i] - r * np.sin(turn) * np.sign(run)
        if a[0] <= start <= a[-1] and (best is None or r > best[0]):
            best = r, i, turn, start, np.sign(run)
        if best is not None and best[0] > radius:
            break
    if best is None:
        return p
    r, i, turn, start, way_ = best
    f = np.linspace(0.0, 1.0, max(int(r * turn / 10.0), 4) + 1)[:-1]
    at = start + way_ * r * np.sin(f * turn)
    q = np.column_stack([np.interp(at, a, line[:, c]) for c in range(3)])
    q[:, :2] += np.column_stack([np.interp(at, a, side[:, c]) for c in (0, 1)]) * (np.sign(off[i]) * r * (1.0 - np.cos(f * turn)))[:, None]
    q[:, 2] += (p[i, 2] - line[near[i], 2]) * f * f * (3.0 - 2.0 * f)
    return np.concatenate([q, p[i:]])


def bend(L, at, rail, which) -> None:
    """Roads near a crossing get the rails' height there: 40 m to each side of them, and from there on less and less."""
    from .roads import CODE, _nearest
    for n in which:
        r = L.roads[n]
        if r["kind"] == CODE["rail"]:
            continue
        p = r["p"]
        h = np.hypot(p[:, 0] - at[0], p[:, 1] - at[1])
        k = np.nonzero(h < 260.0 * L.big)[0]
        if not len(k):
            continue
        near = rail[np.hypot(rail[:, 0] - at[0], rail[:, 1] - at[1]) < 600.0 * L.big]
        if len(near) < 2:
            continue
        d, y = _nearest(p[k, 0].copy(), p[k, 1].copy(), np.ascontiguousarray(near))
        w = (1.0 - smoothstep(40.0 * L.big, 130.0 * L.big, d)) * (1.0 - smoothstep(180.0 * L.big, 260.0 * L.big, h[k]))
        if not (w > 0.0).any():
            continue
        q = p.copy()
        q[k, 2] += (y - p[k, 2]) * w
        r["p"] = np.ascontiguousarray(q)


# --- the yards --------------------------------------------------------------------------------------------------------------

YARD = 190.0, 40.0  # m, of the level lot beside the tracks of a yard
OF_SITE = {"port": "port", "pit": "ore", "coal": "ore", "refinery": "tanks"}  # what a yard at such a place loads
OF_TOWN = {"farming": "grain", "logging": "timber", "mining": "ore", "quarrying": "ore"}


def _spot(T, at, reach, aims, half, w, d, near=(60.0, 420.0)):
    """Straight level ground for a yard: {"at": the middle of its track, "along", "height", "side": +-1, the side of its lot (1: the left, seen along the
    track), ...}, or None. aims: the ways its lines go; half: m of track to each side; w, d: its level lot."""
    L = T.L
    ci, cj = L.sample(*at)
    k = int(reach / T.m)
    i, j = np.meshgrid(np.arange(max(int(ci) - k, 0), min(int(ci) + k + 1, T.n)), np.arange(max(int(cj) - k, 0), min(int(cj) + k + 1, T.n)), indexing="ij")
    if not i.size:
        return None
    x, z = L.place(i.ravel(), j.ravel())
    c = np.column_stack([x, z])
    lived = T.at(T.lived, c)
    c = c[(np.hypot(*(c - at).T) < reach) & (T.at(T.mult, c) > 0.0) & (lived > near[0]) & (lived < near[1]) & T.inside(c, half + 1500.0 * T.big)]
    if not len(c):
        return None
    t = np.arange(-(half + 0.8 * LEAD_END * T.big), half + 0.8 * LEAD_END * T.big + 1.0, 45.0)
    inner = np.abs(t) <= half + 20.0
    best = None
    for turn in np.arange(24) * np.pi / 24:
        u = np.array([np.sin(turn), np.cos(turn)])
        left = np.array([-u[1], u[0]])
        p = c[:, None] + t[None, :, None] * u
        ok = (T.at(T.mult, p[:, inner]) > 0.0).all(1) & (T.at(T.road, p[:, inner]) > 45.0).all(1) & (T.at(T.line, p) > 200.0).all(1) & (T.at(T.brook, p[:, inner]) > 30.0).all(1)
        open_ = [((T.at(T.mult, p[:, s]) > 0.0) & (T.at(T.road, p[:, s]) > 40.0)).all(1) for s in (t < 0.0, t > 0.0)]  # at one end at least the line can go on
        ok &= open_[0] | open_[1]
        if not ok.any():
            continue
        q, p = c[ok], p[ok]
        g = T.at(T.soft, p)
        y = g[:, inner].mean(1)
        off = np.abs(g - y[:, None])
        turned = sum(1.0 - abs(float(a @ u)) for a in aims) * 1.5
        for side in (1.0, -1.0):
            f = left * side
            r = q[:, None] + np.array([a * w * u + (2.0 + b * d) * f for a in (-0.5, -0.17, 0.17, 0.5) for b in (0.0, 0.5, 1.0)])[None]
            fine = (T.at(L.mult, r) > 0.0).all(1) & (T.at(T.lived, r) > 25.0).all(1) & (T.at(T.road, r) > 25.0).all(1) & (T.at(T.brook, r) > 60.0).all(1)
            e = np.abs(T.at(T.ground, r) - y[:, None])
            front = q + (d + 20.0) * f
            score = (off[:, inner].mean(1) + 0.4 * off[:, inner].max(1) + 0.1 * off.max(1) + 0.5 * e.max(1) + turned + 0.0012 * np.hypot(*(q - at).T) + 0.003 * T.at(T.lived, front)
                     + 0.004 * np.minimum(T.at(T.road, front), 1500.0))
            score = np.where(fine & (off[:, inner].max(1) < 5.0) & (off.max(1) < 16.0) & (e.max(1) < 6.0) & (y > 3.5), score, np.inf)
            n = int(score.argmin())
            if np.isfinite(score[n]) and (best is None or score[n] < best[0]):
                best = float(score[n]), q[n].copy(), u, side, float(y[n]), [s for s, o in zip((-1.0, 1.0), open_) if o[np.nonzero(ok)[0][n]]]
    if best is None:
        return None
    _, q, u, side, y, ways = best
    return {"at": q, "along": u, "side": side, "height": round(y, 2), "half": half, "used": {}, "ways": ways}


def _tracks_of(T, stop):
    """Its two tracks: the second leaves the first and comes back to it, on the side away from the lot."""
    n = int(2 * stop["half"] / 15.0) + 1
    s = np.linspace(-stop["half"], stop["half"], n)
    T.L.roads.append({"kind": T.kind, "p": np.ascontiguousarray(np.column_stack([stop["at"] + s[:, None] * stop["along"], np.full(n, stop["height"])]))})
    h = stop["half"] - 8.0
    s = np.linspace(-h, h, int(2 * h / 8.0) + 1)
    v = SECOND * smoothstep(0.0, 75.0, h - np.abs(s))
    off = np.array([-stop["along"][1], stop["along"][0]]) * -stop["side"]
    T.L.roads.append({"kind": T.kind, "p": np.ascontiguousarray(np.column_stack([stop["at"] + s[:, None] * stop["along"] + v[:, None] * off, np.full(len(s), stop["height"] - 0.03)]))})


def _yard(T, node, aim):
    """The yard of a place with its tracks and its road, or None: {"work": sites._Work, "what", and what _spot() gives}."""
    from . import sites
    L = T.L
    v = node["place"]
    at = np.array([v["x"], v["z"]])
    w, d = YARD
    outside = v["tier"] == sites.SITE
    all_ = T.lived
    if outside:
        T.lived = T.far_from(_points([v]), 1000.0)
    try:
        stop = _spot(T, at, (3200.0 if outside else 3800.0) * T.big, [aim], 0.5 * w + 75.0, w, d, (45.0, 900.0))
    finally:
        T.lived = all_
    if stop is None:
        return None
    left = np.array([-stop["along"][1], stop["along"][0]]) * stop["side"]
    c = stop["at"] + left * (2.6 + 0.5 * d)
    key = [int(np.floor(-c[1] / (D.CELL * L.spacing))), int(np.floor(c[0] / (D.CELL * L.spacing)))]
    work = sites._Work(L, "freight", sites.TITLE["freight"].format(v["name"]), c, key, v["temp"], v["dry"])
    t = work.lot(c, left, w, d, round(stop["height"] - 0.25, 2))
    stop.update(work=work, lot=t, what=node["what"], state=(len(L.roads), L.mult.copy()))
    sites._close(L, c, left, w, d, 10.0)
    _tracks_of(T, stop)
    shut = L.mult.copy()  # its road crosses no track
    L.mult[T.line < 60.0] = 0.0
    reach = stop["half"] + LEAD_END * T.big
    L._close(stop["at"] + np.linspace(-reach, reach, int(reach / 15.0))[:, None] * stop["along"], 45.0)
    good = sites._reach(L, t, 0)
    L.mult[:] = shut
    if not good:
        _undo(T, stop)
        return None
    L._close(L.roads[stop["state"][0]]["p"], 45.0)
    T.works.append(work)
    T.yards.append(stop)
    T.fresh()
    return stop


def _undo(T, stop):
    """A yard that no line reaches goes again: nothing was built since."""
    n, mult = stop["state"]
    del T.L.roads[n:]
    T.L.mult[:] = mult
    if T.works and T.works[-1] is stop["work"]:
        T.works.pop()
        T.yards.pop()
    T.fresh()


def _fill(stop):
    """What stands in a yard: what is loaded there."""
    from . import sites, villages, yards
    v, t, what = stop["work"], stop["lot"], stop["what"]
    u = v.more.random
    sites._slabs(v, t, ground=0 if what == "port" else 1)
    thing = lambda name, a, b, turn=0.0: yards.thing(v, t, name, a, b, turn)

    if what == "ore":
        for a in (-74.0, -48.0, 48.0, 74.0):
            yards.put(v, t, yards.HEAP, 21.0, 14.0, a, 21.0)
        for a in (-13.0, 13.0):
            thing("Coal silo", a, 20.0)
    elif what == "tanks":
        for a in (-72.0, -48.0, -24.0, 48.0, 72.0):
            thing("Tank, 17 m", a, 18.0)
        thing("Workshop", 14.0, 12.0)
    elif what == "grain":
        for a in (-64.0, -53.0, -42.0, -31.0, -20.0, -9.0):
            thing("Grain silo", a, 25.0)
        yards.put(v, t, villages.WORK, 30.0, 16.0, 26.0, 18.0)
        yards.stacks(v, t, 50.0, 88.0, 4, 16.0, 2)
    elif what == "timber":
        for a in np.arange(-78.0, 40.0, 13.0):
            for b in (13.0, 25.5):
                if u() < 0.85:
                    yards.put(v, t, yards.LOGS, 11.0, 10.0, a, b)
        yards.put(v, t, villages.WORK, 30.0, 16.0, 64.0, 18.0)
    else:
        yards.stacks(v, t, -86.0, 86.0, 7, 15.0, 3)


# --- all of it -------------------------------------------------------------------------------------------------------------

LIMITS = {"gate": (1e12, 7.0), "port": (130e3, 5.0), "site": (130e3, 5.0), "town": (80e3, 4.0)}  # m of line such a place is worth at most, on the 240 m
# ground; what each metre may cost on the survey (_Tracks.lay)
TOWNS = 4.0  # yards of towns and villages in a region of land only, at density 1
FIELDS = 9000.0, 70.0  # m around a village its fields count; km2 of them that fill a train


def _terminals(L, built) -> list:
    """What wants a railway: the harbours, the borders where one goes on, the plants, the towns with the most to send away."""
    from . import sites
    big = L.big
    density = L.civil.get("railways", 1.0)
    out = []
    ports = [v for v in built if v["function"] == "port"]
    sea = L.plan["sea"]
    coast = ndimage.distance_transform_edt(~sea) * D.CELL * L.spacing if sea.any() else np.full(sea.shape, 1e6)
    r0, c0 = D.region_start(L.u), D.region_start(L.v)
    cell = lambda x, z: (int(np.clip(-z // (D.CELL * L.spacing) - r0, 0, D.N - 1)), int(np.clip(x // (D.CELL * L.spacing) - c0, 0, D.N - 1)))
    lived = [v for v in built if v["tier"] != sites.SITE]
    towns = sorted((v for v in lived if v["tier"] != "village" and coast[cell(v["x"], v["z"])] < 2500.0 * big), key=lambda v: (v["function"] not in ("fishing", "trade"), -v["people"]))
    for v in towns:  # the quays of the towns at the coast: for what doesn't reach the great harbour
        if len(ports) < HARBOURS and all(np.hypot(v["x"] - q["x"], v["z"] - q["z"]) > 20e3 * big for q in ports):
            ports.append(v)
    for v in ports:
        out.append({"rank": "port", "what": "port", "place": v, "worth": 1.0})
    for axis, a, b, k, c in L.civil.get("railGates") or ():
        s = L.stub((axis, a, b, k), c)
        s["slope"] = float(np.clip(s["slope"], -0.012, 0.012))
        s["rail"] = True
        at = (0 if a == L.u else D.N - 1, c) if axis == "h" else (c, 0 if b == L.v else D.N - 1)
        out.append({"rank": "gate", "stub": s, "cell": at, "worth": 1.0})
    for v in built:
        if v["tier"] == sites.SITE and v["function"] in OF_SITE and v["function"] != "port":
            out.append({"rank": "site", "what": OF_SITE[v["function"]], "place": v, "worth": 1.0})
    farms_ = np.array([(e["x"], e["z"], e["km2"]) for e in L.civil.get("farms") or () if not e.get("ranch")]).reshape(-1, 3)
    towns = []
    for v in lived:
        if v["function"] not in OF_TOWN or any(q["place"] is v for q in out if "place" in q):
            continue
        if v["function"] == "farming":
            s = min(float(farms_[np.hypot(farms_[:, 0] - v["x"], farms_[:, 1] - v["z"]) < FIELDS[0] * big, 2].sum()) / (FIELDS[1] * big * big), 1.6)
        else:
            s = 0.75
        s *= 0.7 + 0.6 * float(u01(L.seed, 957, int(v["square"][0]), int(v["square"][1])))
        if s > 0.35:
            towns.append((s, v))
    most = int(round(TOWNS * density * float((~sea).mean()) * (D.N * D.CELL * L.spacing / 122880.0) ** 2))
    chosen = []
    for s, v in sorted(towns, key=lambda t: (-t[0], t[1]["name"])):
        if len(chosen) >= most:
            break
        if all(np.hypot(v["x"] - q["x"], v["z"] - q["z"]) > 13e3 * big for q in chosen):
            chosen.append(v)
            out.append({"rank": "town", "what": OF_TOWN[v["function"]], "place": v, "worth": min(s, 1.0)})
    for t in out:
        if "cell" not in t:
            t["cell"] = cell(t["place"]["x"], t["place"]["z"])
    return out


def _start(T, net, node, aim):
    """The yard of a place, made when a line comes; for a border what its stub says. Returns what lay() starts from, the best end first."""
    if node["rank"] == "gate":
        return [(None, T.gate(node["stub"]))]
    if "yard" not in node:
        node["yard"] = _yard(T, node, aim)
    stop = node["yard"]
    if stop is None:
        return []
    return [(s, T.stop(stop, s)) for s in sorted((1.0, -1.0), key=lambda s: -float(aim @ stop["along"]) * s) if s in stop["ways"] and s not in stop["used"]]


def _leave(T, root):
    """A harbour that no line came to has no yard."""
    if root.get("yard") is not None and "on" not in root:
        _undo(T, root.pop("yard"))


def lay(L, built) -> list:
    """The railways of a region whose roads, towns and plants are there (L: roads.Laying): the yards as places of sites.py. The net grows from the harbour: each time
    the place that is reached most easily."""
    from . import sites, yards
    if L.civil.get("railways", 1.0) <= 0.0 or not L.roads:
        return []
    left = _terminals(L, built)
    stubs = [t["stub"] for t in left if t["rank"] == "gate"]
    roots = [t for t in left if t["rank"] == "port"] or [t for t in left if t["rank"] == "gate"][:1]
    left = [t for t in left if not any(t is q for q in roots)]
    if not roots or not left:
        return []
    N, cell = D.N, D.CELL * L.spacing
    plan = L.plan
    still = np.isfinite(plan["level"]) & (plan["kind"] > 0)
    k = L.n // N
    share = lambda a: a.reshape(N, k, N, k).mean((1, 3))
    g = np.ascontiguousarray(plan["ground"].astype(np.float64) * L.vertical)
    block = np.ascontiguousarray(plan["sea"] | still | (share(L.flooded.astype(float)) > 0.3))
    price = links.bridge_price(np.where(block, 0.0, plan["q"]), L.river_size)
    price = np.ascontiguousarray(np.where(block, 0.0, price))
    flow = np.ascontiguousarray(plan["rcv"].astype(np.int64))
    none = np.zeros((N, N), dtype=np.bool_)
    middle = lambda i: L.middle((i // N + D.region_start(L.u), i % N + D.region_start(L.v)))
    near_land = ndimage.distance_transform_edt(block, return_distances=False, return_indices=True)
    for t in left + roots:  # a harbour's own cell is sea
        t["cell"] = tuple(int(a[t["cell"]]) for a in near_land)
    T = _Tracks(L, built)
    first = len(L.roads)
    net: list = []
    root = None
    dropped = []
    while left:
        if root is None:
            if not roots:
                break
            root = roots.pop(0)
            net = [root["cell"][0] * N + root["cell"][1]]
            dist = None
        if dist is None:
            dist, par, _ = links.cheapest(g, block, price, flow, none, np.array(net, np.int64), none, 1e12, cell)
        far = lambda t: float(dist[t["cell"][0] * N + t["cell"][1]])

        def length(t):
            c = links.path_to(par, t["cell"][0] * N + t["cell"][1])
            return cell * float(np.hypot(np.diff(c // N), np.diff(c % N)).sum()) if np.isfinite(far(t)) else np.inf

        ranks = ("gate", "port", "site", "town")
        near = [t for t in left if length(t) <= LIMITS[t["rank"]][0] * L.big * t["worth"]]
        if not near:
            _leave(T, root)
            root = None
            continue
        t = min(near, key=lambda t: (min(ranks.index(t["rank"]), 2), far(t)))
        left = [q for q in left if q is not t]
        way = links.path_to(par, t["cell"][0] * N + t["cell"][1])[::-1]  # from it to the net
        places = np.array([middle(i) for i in way])
        ahead = min(int(3500.0 * L.big / cell), len(way) - 1)
        unit = lambda a: a / max(np.hypot(*a), 1e-9)
        made = False
        for side, a in _start(T, net, t, unit(places[ahead] - places[0])):
            if "on" not in root:  # the first line: from the harbour itself
                ends = _start(T, net, root, unit(places[-1 - ahead] - places[-1]))
            else:
                aim = places[-1 - ahead] if len(way) > 3 else a["lead"][-1]
                b = T.join(places[-1], aim)
                c = b and T.join(places[-1], aim, b)
                ends = [(None, e) for e in (b, c) if e]
            for other, b in ends:
                before = len(L.roads)
                if T.lay(a, b, places, LIMITS[t["rank"]][1]):
                    if side is not None:
                        t["yard"]["used"][side] = True
                    if other is not None:
                        root["yard"]["used"][other] = True
                    made = True
                    break
            if made:
                break
        if made:
            t["on"] = root["on"] = True
            T.info["yards"] += t["rank"] != "gate"
            p = np.concatenate([r["p"][:, :2] for r in L.roads[before:] if r["kind"] == T.kind])
            i, j = np.floor(-p[:, 1] / cell).astype(int) - D.region_start(L.u), np.floor(p[:, 0] / cell).astype(int) - D.region_start(L.v)
            ok = (i >= 0) & (j >= 0) & (i < N) & (j < N)
            net = np.unique(np.r_[net, i[ok] * N + j[ok]]).tolist()
            dist = None
            continue
        dropped.append(t["place"]["name"] if "place" in t else "border")
        if t.get("yard"):
            root_made = root.get("yard") is not None and "on" not in root and root["yard"]["state"][0] > t["yard"]["state"][0]
            if root_made:  # it was built after the other
                _undo(T, root.pop("yard"))
            _undo(T, t["yard"])
        if "yard" in root and root["yard"] is None:  # no room at this harbour
            root = None
            t.pop("yard", None)
            left.append(t)
            dropped.pop()
    if root is not None:
        _leave(T, root)
    if not T.pieces:
        return []
    for stop in T.yards:
        _fill(stop)
        _ends(stop)
    T.works += _crossing_works(L, T.crossed)
    for r in L.roads[first:]:  # the small roads cross where the rails lie near the ground
        if r["kind"] == T.kind:
            off = np.abs(r["p"][:, 2] - L.height(r["p"])) > 3.5
            if off.any():
                L._close(r["p"][off], 35.0)
    T.info["dropped"] = dropped
    L.info["rails"] = {k: round(float(x), 1) if isinstance(x, float) else x for k, x in T.info.items()}
    L.rail_stubs = stubs
    return [w.place() for w in T.works]


def _ends(stop):
    """Where a yard's track ends blind: a buffer stop."""
    from . import yards
    n = yards.THING + yards.NAMES.index("Buffer stop")
    for side in (1.0, -1.0):
        if side not in stop["used"]:
            out = stop["along"] * side
            stop["work"].row(n, stop["at"] + out * (stop["half"] - 1.0), -out, *yards.THINGS["Buffer stop"][:2], stop["height"] - 0.1, stop["height"] - 0.6)


def bores(deep, y, ds, big, over=()) -> list:
    """The tunnels of a line that lies `deep` m under the ground at its points, y: its heights: [(first point, last, their heights)]. over: (point, m over the rails) where a road
    passes over it: its mouth is not under one, even if the tube then lies under no more than that road's bank."""
    from .roads import COVER, LEAD
    label, count = ndimage.label(deep > COVER)
    out = []
    room = int((LEAD * big + 60.0 * big) / ds) + 1
    apart = int((2.0 * LEAD * big + 40.0) / ds) + 1
    for k in range(1, count + 1):
        w = np.nonzero(label == k)[0]
        a, b = max(int(w[0]), room), min(int(w[-1]), len(deep) - 1 - room)
        if b - a < 4 or deep[a:b + 1].max() < CUTTING:
            continue
        if out and a - out[-1][1] < apart:
            first = out[-1]
            if deep[first[1]:a + 1].min() > 4.0:  # hardly comes to light
                out[-1] = first[0], b
                continue
            need = apart - (a - first[1])
            first, a = (first[0], first[1] - need // 2), a + need - need // 2
            if b - a < 4:
                continue
            if first[1] - first[0] < 4:
                a = max(a - need + need // 2, room)
                out.pop()
            else:
                out[-1] = first
        out.append((a, b))
    lead, clear = int(LEAD * big / ds) + 1, int(40.0 * big / ds) + 1
    for k, (a, b) in enumerate(out):
        least, most = out[k - 1][1] + apart if k else room, out[k + 1][0] - apart if k + 1 < len(out) else len(deep) - 1 - room
        for c, high in sorted(over, reverse=True):
            to = max(c - clear, least)
            if a - lead - clear < c < a + clear and to < a and deep[to:a].min() > (-9.0 if high > 9.0 else 2.0):
                a = to
        for c, high in sorted(over):
            to = min(c + clear, most)
            if b - clear < c < b + lead + clear and to > b and deep[b + 1:to + 1].min() > (-9.0 if high > 9.0 else 2.0):
                b = to
        out[k] = a, b
    return [(a, b, float(y[a]), float(y[b])) for a, b in out]


def _crossing_works(L, crossed) -> list:
    """The signals of the level crossings: a work for each group within 4 km (the rows of one lie near its middle)."""
    from . import sites
    cell = D.CELL * L.spacing
    out, groups = [], []
    for c in crossed:
        for g in groups:
            if np.hypot(*(np.asarray(c["at"][:2]) - g[0]["at"][:2])) < 4000.0:
                g.append(c)
                break
        else:
            groups.append([c])
    for g in groups:
        at = np.asarray(g[0]["at"][:2])
        key = [int(np.floor(-at[1] / cell)), int(np.floor(at[0] / cell))]
        w = sites._Work(L, "rail", sites.TITLE["rail"].format(names.name(L.seed, key[0] // links.SQUARE, key[1] // links.SQUARE)), at, key)
        signals(g, w)
        out.append(w)
    return out


def signals(crossed, w) -> None:
    """The lights and barriers of the level crossings: on the right of the road, before the track."""
    from . import yards
    n, (a, b, _) = yards.THING + yards.NAMES.index("Level crossing signal"), yards.THINGS["Level crossing signal"]
    for c in crossed:
        t = c["road"]
        sine = max(abs(t[0] * c["rail"][1] - t[1] * c["rail"][0]), 0.4)
        k = int(np.argmin(np.hypot(*(c["part"]["p"][:, :2] - c["at"]).T)))
        y = float(c["part"]["p"][k, 2])
        for sign in (1.0, -1.0):
            go = t * sign
            right = np.array([go[1], -go[0]])
            w.row(n, c["at"] - go * (4.6 / sine) + right * (c["half"] + 1.5), -go, a, b, y - 0.1, y - 1.5)


def under_branches(L, first: int) -> None:
    """The small roads laid since (from L.roads[first] on) at the rails' height where they cross."""
    from .roads import CODE
    tracks = [r for r in L.roads if r["kind"] == CODE["rail"]]
    count = 0
    for r in tracks:
        lo, hi = r["p"].min(0)[:2], r["p"].max(0)[:2]
        for n in range(first, len(L.roads)):
            o = L.roads[n]["p"]
            if L.roads[n]["kind"] == CODE["rail"] or (o.max(0)[:2] < lo).any() or (o.min(0)[:2] > hi).any():
                continue
            for k, t, e, u in _cross(r["p"], o):
                x = r["p"][k] + t * (r["p"][k + 1] - r["p"][k])
                bend(L, x[:2], r["p"], range(len(L.roads)))
                count += 1
    if count:
        L.info["rails"]["farmCrossings"] = count
